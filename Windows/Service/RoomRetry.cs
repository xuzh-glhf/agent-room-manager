using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // A retry addresses an existing message and one original recipient.
        // Do not re-parse mentions, replay the broadcast or run admin operations.
        const string RetryColumns = @",
            (SELECT job_id FROM room_delivery_routes WHERE retry_of=room_jobs.id) AS retry_id,
            (SELECT retry_of FROM room_delivery_routes WHERE job_id=room_jobs.id) AS retry_of,
            CASE WHEN stage='failed' AND ended=1 AND category='discussion'
                AND mode IN ('direct','ask','discuss') AND answer_id IS NULL
                AND EXISTS(SELECT 1 FROM room_channels c LEFT JOIN room_introductions i ON c.reader=i.reader
                    WHERE c.reader=room_jobs.note AND c.client=room_jobs.client
                    AND coalesce(i.job_id,0)<room_jobs.id AND (coalesce(room_jobs.workspace,'')='' OR c.workspace=room_jobs.workspace))
                AND NOT EXISTS(SELECT 1 FROM room_jobs j WHERE j.source=room_jobs.source
                    AND j.category='discussion' AND j.note=room_jobs.note AND j.id>room_jobs.id)
                AND NOT EXISTS(SELECT 1 FROM room_receipts r WHERE r.message_id=room_jobs.source
                    AND r.reader=room_jobs.note AND (r.response_id IS NOT NULL OR r.answered_at IS NOT NULL))
                AND NOT EXISTS(SELECT 1 FROM room_message_delivery d WHERE d.message_id=room_jobs.source
                    AND d.reader=room_jobs.note AND d.skipped_at IS NOT NULL)
                AND NOT EXISTS(SELECT 1 FROM room_task_history h WHERE h.job_id=room_jobs.id)
                AND NOT EXISTS(SELECT 1 FROM room_dispatches d LEFT JOIN tasks t ON t.id=d.task_id
                    WHERE d.job_id=room_jobs.id AND (d.result IS NOT NULL OR t.id IS NULL
                        OR t.state<>'blocked' OR t.owner<>d.reader OR d.reader<>room_jobs.note))
                THEN 1 ELSE 0 END AS can_retry";

        void RememberDelivery(Discussion session)
        {
            db.Query(@"INSERT INTO room_delivery_routes(job_id,retry_of,contact,origin,optional,card)
                VALUES(?,nullif(?,0),?,?,?,?)", session.Id, session.RetryOf, TaskContact(session.Speaker),
                session.Origin == null ? "" : TaskContact(session.Origin), session.Optional ? 1 : 0, session.FromCard ? 1 : 0);
        }

        Map RetryDelivery(Map request, bool send)
        {
            int id = request.Number("id");
            var job = db.One("SELECT *" + RetryColumns + " FROM room_jobs WHERE id=?", id);
            if (job != null && job.Number("retry_id") > 0)
                throw new InvalidOperationException("已生成重试请求 #" + job.Number("retry_id") + "，未重复发送。");
            if (job == null || job.Number("can_retry") != 1)
                throw new InvalidOperationException("该请求已处理，或原收件人、任务状态已变化。请刷新后核对。");

            int topic = job.Number("source");
            string reader = job.Text("note"), mode = job.Text("mode");
            var message = db.One(@"SELECT m.*,p.agent AS parent_author FROM messages m
                LEFT JOIN messages p ON p.id=m.reply_to WHERE m.id=?", topic);
            var route = db.One("SELECT * FROM room_delivery_routes WHERE job_id=?", id);
            var people = Speakers();
            var actor = people.FirstOrDefault(p => p.Text("reader") == reader);
            // Pre-2.0.4 rooms have no saved contact. Require the same membership
            // (older than the job), reader, client, workspace and model handle.
            if (message == null || actor == null || names.Display(reader) != job.Text("profile") ||
                (route != null && route.Text("contact") != TaskContact(actor)))
                throw new InvalidOperationException("原消息或收件会话已变化，不能再次发送。");

            var refs = db.Query("SELECT source FROM room_peer_sources WHERE message_id=? ORDER BY rowid", topic)
                .Select(r => r.Number("source")).ToArray();
            if (refs.Length > 0) SourceIds(new Map { { "refs", refs } }, "refs");
            int parent = message.Number("reply_to");
            Map origin = null, exchange = null;
            bool peer = mode != "direct";
            if (peer)
            {
                exchange = db.One("SELECT * FROM room_exchanges WHERE question=?", topic);
                origin = people.FirstOrDefault(p => p.Text("reader") == message.Text("agent"));
                if (!Preferences().Flag("discussion") || exchange == null || origin == null ||
                    origin.Number("membership") >= id || (route != null && route.Text("origin") != TaskContact(origin)))
                    throw new InvalidOperationException("讨论已关闭或原提问会话已变化，不能再次发送。");
                CheckRoomCapacity(1);
            }
            else if (message.Text("agent") != "web" || (parent > 0 && message.Text("parent_author") == ""))
                throw new InvalidOperationException("用户指令或引用已不可用。");

            var card = db.One(TaskColumns + "WHERE d.job_id=?", id);
            if (message.Text("kind") == "task" && card == null)
                throw new InvalidOperationException("原任务已变更，请从任务板重新派发。");
            int task = card == null ? 0 : card.Number("id");
            var paths = EffectiveWorkPaths(actor);
            var receipt = db.One("SELECT read_at,processing_at FROM room_receipts WHERE reader=? AND message_id=?", reader, topic);
            var delivery = db.One("SELECT sent_at FROM room_message_delivery WHERE reader=? AND message_id=?", reader, topic);
            var preview = new Map {
                { "id", id }, { "source", topic }, { "profile", job["profile"] }, { "mode", mode },
                { "message", SourceRecord(topic) }, { "refs", refs }, { "reply_to", peer ? 0 : parent },
                { "task_id", task }, { "detail", job["detail"] }, { "remote", CodexWorkspace.IsRemote(actor.Text("workspace")) },
                { "read", receipt != null }, { "delivered", delivery != null && delivery.Text("sent_at") != "" }
            };
            string key = Shared.Digest(Shared.Json(new {
                room = BoardIdentity, preview, contact = TaskContact(actor), binding = WorkBinding(actor, paths),
                origin = peer ? TaskContact(origin) : "", aliases = AliasVersion(AliasTargets()),
                version = task == 0 ? 0 : card.Number("version"), receipt, delivery, changed = job["updated_at"]
            }));
            preview["key"] = key;
            if (!send) return preview;
            if (!request.Flag("confirm") || request.Text("key") != key)
                throw new InvalidOperationException("请重新核对原消息、收件人和最新回执后确认。");

            Discussion next = null;
            Atomic(() => {
                next = Delivery(actor, topic, mode);
                next.RetryOf = id;
                next.Addressees = next.Members;
                next.WorkDirectories = new Dictionary<string, string[]> { { TaskContact(actor), paths } };
                next.References = refs;
                next.Optional = route != null ? route.Number("optional") != 0 :
                    mode == "discuss" || (mode == "direct" && message.Text("kind") == "msg" &&
                    !MemberId.Mention.IsMatch(message.Text("body")) && (parent == 0 || message.Text("parent_author") == "web"));
                // No old write grant, peer fan-out, waiting parent or ticket.
                // A peer question must never inherit its parent's user request.
                if (peer)
                {
                    next.Origin = origin;
                    next.Depth = 1;
                    next.Review = exchange.Text("purpose") == "review";
                    next.RelatedTask = exchange.Number("task_id");
                }
                else next.Parent = parent;
                if (task > 0)
                {
                    RetireDispatch(task);
                    db.Query("UPDATE tasks SET state='todo',updated_at=? WHERE id=?", Shared.Now, task);
                    next.FromCard = route == null || route.Number("card") != 0;
                    next.TaskId = BindTask(next, message, task);
                    ProgressEntry(task, next.Id, "web", "queued", "手动重试请求 #" + id + "，等待成员接收", topic);
                }
                RememberDelivery(next);
                SaveInbox(next);
            });
            queuedDiscussions.Add(next);
            revision++;
            BeginNextDiscussion();
            return new Map { { "request", db.One("SELECT " + PublicJob + " FROM room_jobs WHERE id=?", next.Id) } };
        }
    }
}
