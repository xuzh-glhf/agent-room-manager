using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // The message and the job are committed together. Save only routing
        // metadata for a first input, never prompts, credentials or grants.
        // A native client must transition to talk_wait BEFORE seeing an input.
        void SaveInbox(Discussion session)
        {
            var data = new {
                room = BoardIdentity, contact = TaskContact(session.Speaker),
                recipients = session.Addressees.Select(a => new {
                    key = TaskContact(a), binding = WorkBinding(a, session.WorkDirectories[TaskContact(a)])
                }).ToArray(),
                peers = session.Scope == null ? "" : string.Join(",", session.Scope.Contacts.Select(TaskContact)),
                origin = session.Origin == null ? "" : TaskContact(session.Origin),
                optional = session.Optional, card = session.FromCard, task = session.TaskId,
                userProject = session.ProjectGrant != null, verifiedGroup = session.UserBindings != null
            };
            db.Query("UPDATE room_jobs SET inbox=? WHERE id=? AND stage='talk_queued'", Shared.Json(data), session.Id);
        }

        // Siblings share the original collaboration budget. Account for any
        // peer exchanges another recipient already started before the restart.
        PeerScope RestoreScope(int topic, List<Map> contacts)
        {
            var scope = new PeerScope(contacts);
            foreach (var row in db.Query(@"WITH RECURSIVE topics(id) AS (
                    SELECT ? UNION SELECT e.question FROM topics t JOIN room_jobs j ON j.source=t.id
                    JOIN room_exchanges e ON e.job_id=j.id)
                SELECT e.signature,count(j.id) AS used FROM topics t JOIN room_exchanges e ON e.question=t.id
                JOIN room_jobs j ON j.source=t.id AND j.mode IN ('ask','discuss')
                WHERE NOT EXISTS(SELECT 1 FROM room_delivery_routes WHERE retry_of=j.id) GROUP BY e.signature", topic))
            {
                scope.Requests.Add(row.Text("signature"));
                scope.Remaining -= row.Number("used");
            }
            return scope;
        }

        Discussion RestoreInput(Map job, Dictionary<string, Map> people, Dictionary<int, PeerScope> scopes)
        {
            int topic = job.Number("source");
            var data = Map.Parse(job.Text("inbox"));
            Map actor;
            if (data.Text("room") != BoardIdentity || !people.TryGetValue(data.Text("contact"), out actor) ||
                actor.Text("reader") != job.Text("note") || actor.Text("client") != job.Text("client")) return null;
            var message = db.One("SELECT agent,reply_to FROM messages WHERE id=?", topic);
            if (message == null) return null;
            var route = db.One("SELECT retry_of FROM room_delivery_routes WHERE job_id=?", job["id"]);
            var session = new Discussion {
                RetryOf = route == null ? 0 : route.Number("retry_of"),
                Id = job.Number("id"), Topic = topic, Mode = job.Text("mode"), Members = new List<Map> { actor },
                Addressees = new List<Map>(), WorkDirectories = new Dictionary<string, string[]>(),
                Optional = data.Flag("optional"), FromCard = data.Flag("card"), TaskId = data.Number("task"),
                References = db.Query("SELECT source FROM room_peer_sources WHERE message_id=? ORDER BY rowid", topic)
                    .Select(r => r.Number("source")).ToArray()
            };
            foreach (var recipient in data.Rows("recipients"))
            {
                Map person;
                if (!people.TryGetValue(recipient.Text("key"), out person)) continue;
                var paths = EffectiveWorkPaths(person);
                if (WorkBinding(person, paths) != recipient.Text("binding")) continue;
                session.Addressees.Add(person);
                session.WorkDirectories.Add(TaskContact(person), paths);
            }
            if (!session.Addressees.Contains(actor)) return null;
            if (session.Peer)
            {
                var ask = db.One("SELECT * FROM room_exchanges WHERE question=? AND (job_id IS NULL OR ?>0)", topic, session.RetryOf);
                if (ask == null || !people.TryGetValue(data.Text("origin"), out session.Origin) ||
                    session.Origin.Text("reader") != message.Text("agent")) return null;
                session.Depth = 1;
                session.Review = ask.Text("purpose") == "review";
                session.RelatedTask = ask.Number("task_id");
            }
            else
            {
                if (session.Mode != "direct" || message.Text("agent") != "web") return null;
                if (data.Flag("verifiedGroup") && session.RetryOf == 0)
                    session.UserBindings = data.Rows("recipients").ToDictionary(row => row.Text("key"), row => row.Text("binding"));
                if (data.Flag("userProject"))
                {
                    // The binding above covers the generation. Never upgrade
                    // old inputs or resurrect a revoked/re-enabled grant.
                    AttachProjectAccess(session);
                    if (session.ProjectGrant == null) return null;
                }
                session.Parent = message.Number("reply_to");
                if (session.TaskId > 0 && db.One(@"SELECT 1 FROM room_dispatches d JOIN tasks t ON t.id=d.task_id
                    WHERE d.job_id=? AND d.task_id=? AND d.result IS NULL AND d.reader=? AND t.owner=d.reader
                    AND t.state='todo'", session.Id, session.TaskId, actor["reader"]) == null) return null;
            }
            if (data.Text("peers") != "" && !scopes.TryGetValue(topic, out session.Scope))
            {
                var peers = data.Text("peers").Split(',').Where(people.ContainsKey).Select(key => people[key]).ToList();
                scopes[topic] = session.Scope = RestoreScope(topic, peers);
            }
            return session;
        }

        void RestoreInbox()
        {
            // A timeout, crash after handing off, read turn or continuation
            // can never become an automatic retry, even without a reply.
            db.Query(@"UPDATE room_jobs SET inbox=NULL WHERE inbox IS NOT NULL AND
                (ended<>0 OR category<>'discussion' OR stage NOT IN ('talk_queued','talk_ready','talk_busy')
                 OR ticket IS NOT NULL OR answer_id IS NOT NULL OR peer_message IS NOT NULL)");
            var pending = db.Query("SELECT * FROM room_jobs WHERE ended=0 AND inbox IS NOT NULL ORDER BY id");
            if (pending.Count == 0) return;
            var people = Speakers().ToDictionary(TaskContact);
            var scopes = new Dictionary<int, PeerScope>();
            foreach (var job in pending)
            {
                Discussion session = null;
                try { session = RestoreInput(job, people, scopes); }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.IO.IOException) { }
                catch (UnauthorizedAccessException) { }
                if (session == null)
                {
                    db.Query("UPDATE room_jobs SET inbox=NULL WHERE id=?", job["id"]);
                    continue;
                }
                Stage(job, "talk_queued", "已从缓存恢复，等待目标会话空闲。");
                queuedDiscussions.Add(session);
            }
        }

        public void StartInbox()
        {
            lock (sync) if (!closed && queuedDiscussions.Count > 0) BeginNextDiscussion();
        }
    }
}
