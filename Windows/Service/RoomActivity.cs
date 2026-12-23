using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Only acknowledgements are durable. A stale process or a restarted
        // worker cannot leave someone "thinking" in the room indefinitely.
        sealed class Signal
        {
            public string State;
            public long Until;
            public string Stage;
            public string Client, Target, Generation;
            public long Deadline, ObservedUntil;
            public bool WasActive;
        }

        readonly Dictionary<string, Signal> memberSignals = new Dictionary<string, Signal>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<int, Signal> jobSignals = new Dictionary<int, Signal>();
        readonly HashSet<int> delayed = new HashSet<int>();
        const int ReminderDelay = 45000;

        void InitializeActivity()
        {
            if (!db.Query("PRAGMA table_info(messages)").Any(c => c.Text("name") == "reply_to"))
                db.Query("ALTER TABLE messages ADD COLUMN reply_to INTEGER");
            db.Query("CREATE INDEX IF NOT EXISTS messages_parent ON messages(reply_to)");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_receipts (
                message_id INTEGER NOT NULL, reader TEXT COLLATE NOCASE NOT NULL, read_at INTEGER NOT NULL,
                PRIMARY KEY(message_id,reader))");
            db.Query("CREATE INDEX IF NOT EXISTS room_receipts_by_reader ON room_receipts(reader,message_id)");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_channels (
                reader TEXT COLLATE NOCASE PRIMARY KEY, client TEXT NOT NULL, fingerprint TEXT NOT NULL, target TEXT NOT NULL)");
            // The old cursor may have skipped messages via --mentions or --since.
            // Only known MCP inbox calls can be reconstructed without guessing.
            if (db.One("SELECT name FROM sqlite_master WHERE type='table' AND name='room_mcp_events'") != null)
                db.Query(@"INSERT OR IGNORE INTO room_receipts
                    SELECT j.source, CASE e.client WHEN 'codex' THEN 'RoomAdmin' ELSE 'AntigravityRoomAdmin' END, e.created_at
                    FROM room_mcp_events e JOIN room_jobs j ON j.id=e.job_id
                    WHERE j.source>0 AND e.tool='room_admin_inbox'");
        }

        void MarkRead(int id, string name)
        {
            db.Query("INSERT OR IGNORE INTO room_receipts(message_id,reader,read_at) VALUES(?,?,?)", id, name, Shared.Now);
            if (db.One("SELECT changes() AS n").Number("n") != 0) revision++;
        }

        // Preview only the direct parent. Never expand ancestors recursively or
        // place the entire history into a reply sent to a model.
        void ReplyPreviews(List<Map> messages)
        {
            var ids = messages.Select(m => m.Number("reply_to")).Where(i => i > 0).Distinct().ToArray();
            if (ids.Length == 0) return;
            string sql = @"SELECT id,agent,substr(body,1,160) AS body,
                (SELECT filename FROM room_attachments WHERE message_id=m.id ORDER BY rowid LIMIT 1) AS filename
                FROM messages m WHERE id IN (" + string.Join(",", Enumerable.Repeat("?", ids.Length)) + ")";
            var parents = db.Query(sql, ids.Cast<object>().ToArray()).ToDictionary(row => row.Number("id"));
            foreach (var parent in parents.Values)
            {
                parent["agent"] = names.Display(parent.Text("agent"));
                parent["body"] = names.DisplayMentions(parent.Text("body"));
            }
            foreach (var message in messages)
            {
                Map parent;
                if (parents.TryGetValue(message.Number("reply_to"), out parent)) message["reply"] = parent;
            }
        }

        List<Map> DirectParent(int id)
        {
            return db.Query(@"SELECT id,agent,body FROM messages
                WHERE id=(SELECT reply_to FROM messages WHERE id=?)", id);
        }

        // Include any visible search hits and older messages in the same board
        // refresh. No N+1 queries and no cursor-based inference.
        void AddReceipts(List<Map> messages, Map request, Map result)
        {
            var ids = new HashSet<int>(messages.Select(m => m.Number("id")));
            object value;
            if (request.TryGetValue("visible", out value) && value is IList)
            {
                var list = (IList)value;
                if (list.Count > 200) throw new ArgumentException("一次最多可查询 200 条已读记录。");
                foreach (object item in list)
                {
                    if (!(item is int) || (int)item < 1) throw new ArgumentException("无效消息编号。");
                    ids.Add((int)item);
                }
            }
            var readers = new Map();
            if (ids.Count > 0)
            {
                var query = "SELECT message_id,reader FROM room_receipts WHERE message_id IN (" +
                    string.Join(",", Enumerable.Repeat("?", ids.Count)) + ") ORDER BY read_at,reader";
                foreach (var row in db.Query(query, ids.Cast<object>().ToArray()))
                {
                    string key = row.Text("message_id");
                    if (!readers.ContainsKey(key)) readers[key] = new List<string>();
                    ((List<string>)readers[key]).Add(names.Display(row.Text("reader")));
                }
            }
            result["read_by"] = readers;
        }

        static bool ValidActivity(string activity)
        {
            return activity == "thinking" || activity == "approval" || activity == "input" || activity == "idle";
        }

        string MemberActivity(string agent, string activity, Map request = null)
        {
            if (!ValidActivity(activity)) throw new ArgumentException("成员状态可选 thinking、approval、input、idle。");
            string previous = MemberState(agent);
            if (activity == "idle") memberSignals.Remove(agent);
            else
            {
                var signal = new Signal { State = activity, Deadline = Shared.Now + 900000,
                    Until = Shared.Now + (activity == "thinking" ? 120000 : 900000) };
                Guid target;
                if (activity == "thinking" && link != null && request != null &&
                    Guid.TryParseExact(request.Text("source_thread"), "D", out target) && target != Guid.Empty)
                {
                    var channel = Channel(agent, target.ToString());
                    if (channel != null)
                    {
                        signal.Client = channel.Text("client");
                        signal.Target = target.ToString();
                        signal.Generation = Guid.NewGuid().ToString("N");
                    }
                }
                memberSignals[agent] = signal;
                if (signal.Client == "codex")
                {
                    var pinned = link;
                    ThreadPool.QueueUserWorkItem(_ => ObserveMember(agent, signal, pinned));
                }
            }
            if (previous != activity) revision++;
            return activity;
        }

        // Observe only a confirmed, currently processing member. No list of
        // unrelated user conversations is needed. Outdated replies are ignored.
        void ObserveMember(string agent, Signal signal, CodexLink pinned)
        {
            try
            {
                using (var rpc = new CodexConnection(pinned))
                {
                    while (true)
                    {
                        lock (sync)
                        {
                            Signal current;
                            if (closed || pinned != link || !memberSignals.TryGetValue(agent, out current) ||
                                current != signal || Shared.Now >= signal.Until) return;
                        }
                        string state = rpc.Activity(signal.Target);
                        if (state == null) return;
                        lock (sync) ApplyMemberObservation(agent, signal, state);
                        Thread.Sleep(5000);
                    }
                }
            }
            catch (Exception) { } // A member can always use explicit presence.
        }

        void ApplyMemberObservation(string agent, Signal signal, string state)
        {
            Signal current;
            if (closed || !memberSignals.TryGetValue(agent, out current) || current != signal ||
                signal.Until <= Shared.Now || !ValidActivity(state)) return;
            if (state == "idle")
            {
                if (signal.WasActive) MemberActivity(agent, "idle");
                return;
            }
            if (signal.State != state) revision++;
            signal.State = state;
            signal.WasActive = true;
            signal.ObservedUntil = Shared.Now + 20000;
            signal.Until = Math.Min(signal.Deadline, Shared.Now + (state == "thinking" ? 120000 : 900000));
        }

        string MemberState(string name)
        {
            Signal signal;
            return memberSignals.TryGetValue(name, out signal) ? signal.State : "idle";
        }

        void ResetSignal(int id)
        {
            jobSignals.Remove(id);
            delayed.Remove(id);
        }

        void JobActivity(int id, string stage, string activity)
        {
            if (!ValidActivity(activity)) return;
            Signal old;
            if (!jobSignals.TryGetValue(id, out old) || old.Stage != stage || old.State != activity) revision++;
            jobSignals[id] = new Signal { State = activity, Stage = stage, Until = Shared.Now + 20000 };
        }

        void ExpireActivity()
        {
            long now = Shared.Now;
            foreach (var key in memberSignals.Where(p => p.Value.Until < now ||
                (p.Value.ObservedUntil > 0 && p.Value.ObservedUntil < now)).Select(p => p.Key).ToList())
                if (memberSignals.Remove(key)) revision++;
            foreach (var key in jobSignals.Where(p => p.Value.Until < now).Select(p => p.Key).ToList())
                if (jobSignals.Remove(key)) revision++;
            foreach (var row in db.Query("SELECT id FROM room_jobs WHERE ended=0 AND updated_at <= ?", now - ReminderDelay))
                if (delayed.Add(row.Number("id"))) revision++;
        }

        List<Map> Activity()
        {
            var rows = new List<Map>();
            foreach (var pair in memberSignals)
                rows.Add(new Map { { "name", names.Display(pair.Key) }, { "state", pair.Value.State },
                    { "client", pair.Value.Client == "antigravity" ? "Antigravity" : pair.Value.Client == "codex" ? "Codex" : "" } });
            foreach (var job in db.Query("SELECT id,source,stage,profile,client,review,category FROM room_jobs WHERE ended=0 ORDER BY id"))
            {
                int id = job.Number("id");
                string stage = job.Text("stage");
                if (stage == "queued") continue;
                bool discussion = job.Text("category") == "discussion";
                bool target = discussion || stage == "accepting" || stage == "inviting";
                bool ag = discussion ? job.Text("client") == "antigravity" :
                    stage != "inviting" && stage != "reviewing" && stage != "review_read";
                string actor = target ? job.Text("profile") : ag ? "AntigravityRoomAdmin" : CodexLink.Admin;
                Signal signal;
                bool observed = jobSignals.TryGetValue(id, out signal) && signal.Stage == stage;
                bool read = stage == "review_read" || stage == "ag_read" || stage == "talk_read";
                string state = observed ? signal.State : read ? "thinking" : "waiting";
                if (ag && !online) state = "offline";
                else if (stage == "approved" && job.Text("review") == "auto" && !supportsAuto) state = "upgrade";
                else if (delayed.Contains(id) && (!observed || state == "idle")) state = "delayed";
                if (state == "idle") state = "waiting";
                rows.Add(new Map { { "name", actor }, { "state", state }, { "job", id }, { "source", job["source"] },
                    { "client", ag ? "Antigravity" : "Codex" }, { "stage", stage } });
            }
            return rows;
        }
    }
}
