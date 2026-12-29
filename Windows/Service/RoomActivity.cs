using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Receipts are durable milestones. Presence and client signals expire.
        sealed class Signal
        {
            public string State;
            public long Until;
            public string Stage;
            public string Reader;
            public int[] Messages;
            public string Client, Target, Generation, WorkspaceKey;
            public long Deadline, ObservedUntil;
            public bool WasActive;
        }

        readonly Dictionary<string, Signal> memberSignals = new Dictionary<string, Signal>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<int, Signal> jobSignals = new Dictionary<int, Signal>();
        readonly HashSet<int> delayed = new HashSet<int>();
        const int ReminderDelay = 12000;

        void InitializeActivity()
        {
            if (!db.Query("PRAGMA table_info(messages)").Any(c => c.Text("name") == "reply_to"))
                db.Query("ALTER TABLE messages ADD COLUMN reply_to INTEGER");
            db.Query("CREATE INDEX IF NOT EXISTS messages_parent ON messages(reply_to)");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_receipts (
                message_id INTEGER NOT NULL, reader TEXT COLLATE NOCASE NOT NULL, read_at INTEGER NOT NULL,
                PRIMARY KEY(message_id,reader))");
            db.Query("CREATE INDEX IF NOT EXISTS room_receipts_by_reader ON room_receipts(reader,message_id)");
            // The local user's attention list is independent of member
            // receipts. Reading a banner must never acknowledge an agent job.
            db.Query("CREATE TABLE IF NOT EXISTS room_web_mentions(message_id INTEGER PRIMARY KEY)");
            // An accepted outbound submission is not a read. Keep it out of
            // room_receipts, which also drives the per-member read position.
            db.Query(@"CREATE TABLE IF NOT EXISTS room_message_delivery (
                message_id INTEGER NOT NULL, reader TEXT COLLATE NOCASE NOT NULL, sent_at INTEGER, skipped_at INTEGER,
                PRIMARY KEY(message_id,reader))");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_channels (
                reader TEXT COLLATE NOCASE PRIMARY KEY, client TEXT NOT NULL, fingerprint TEXT NOT NULL, target TEXT NOT NULL)");
            // The old cursor may have skipped messages via --mentions or --since.
            // An automatic Codex inbox call alone does not prove delivery.
            if (db.One("SELECT name FROM sqlite_master WHERE type='table' AND name='room_mcp_events'") != null)
                db.Query(@"INSERT OR IGNORE INTO room_receipts(message_id,reader,read_at)
                    SELECT j.source, CASE e.client WHEN 'codex' THEN 'RoomAdmin' ELSE 'AntigravityRoomAdmin' END, e.created_at
                    FROM room_mcp_events e JOIN room_jobs j ON j.id=e.job_id
                    WHERE j.source>0 AND j.category IN ('mention','members') AND
                    ((e.client='antigravity' AND e.tool='room_admin_inbox') OR
                    (e.client='codex' AND e.tool='room_admin_route'))");
            var existing = new HashSet<string>(db.Query("PRAGMA table_info(room_receipts)").Select(r => r.Text("name")));
            if (!existing.Contains("context_at"))
                db.Query("ALTER TABLE room_receipts ADD COLUMN context_at INTEGER");
            if (!existing.Contains("response_id"))
                Atomic(() => {
                    db.Query("ALTER TABLE room_receipts ADD COLUMN processing_at INTEGER");
                    db.Query("ALTER TABLE room_receipts ADD COLUMN answered_at INTEGER");
                    db.Query("ALTER TABLE room_receipts ADD COLUMN response_id INTEGER");
                    // Restore only replies actually posted by the reader. A status
                    // notice (e.g. a delivery error) is not a participant's answer.
                    db.Query(@"INSERT OR IGNORE INTO room_receipts(message_id,reader,read_at)
                        SELECT m.reply_to,m.agent,min(m.created_at) FROM messages m JOIN messages p ON m.reply_to=p.id
                        WHERE m.agent<>'web' AND m.agent<>p.agent AND m.kind NOT IN ('status','greeting') GROUP BY m.reply_to,m.agent");
                    db.Query(@"UPDATE room_receipts SET response_id=(SELECT m.id FROM messages m
                        WHERE m.reply_to=room_receipts.message_id AND m.agent=room_receipts.reader AND m.kind NOT IN ('status','greeting')
                        ORDER BY m.id LIMIT 1)");
                    db.Query(@"UPDATE room_receipts SET answered_at=(SELECT m.created_at FROM messages m
                        WHERE m.id=room_receipts.response_id) WHERE response_id IS NOT NULL");
                });
        }

        void MarkSent(int id, string name)
        {
            db.Query("INSERT OR IGNORE INTO room_message_delivery(message_id,reader,sent_at) VALUES(?,?,?)", id, name, Shared.Now);
            if (db.One("SELECT changes() AS n").Number("n") != 0) revision++;
        }

        void MarkSent(Discussion session)
        {
            if (session.Sent) return;
            MarkSent(session.ReplyTo, session.Speaker.Text("reader"));
            if (session.RetryOf > 0)
            {
                db.Query("UPDATE room_delivery_routes SET sent_at=? WHERE job_id=? AND sent_at IS NULL", Shared.Now, session.Id);
                revision++;
            }
            session.Sent = true;
        }

        int[] SeenMentions()
        {
            // The banner is built from the most recent board page, including
            // on incremental polls. A direct reply is also proof of viewing.
            return db.Query(@"SELECT m.id FROM (SELECT id FROM messages ORDER BY id DESC LIMIT 80) m
                WHERE EXISTS(SELECT 1 FROM room_web_mentions w WHERE w.message_id=m.id)
                   OR EXISTS(SELECT 1 FROM messages r WHERE r.reply_to=m.id AND r.agent='web')")
                .Select(row => row.Number("id")).ToArray();
        }

        void ReadMentions(Map request)
        {
            object raw;
            var ids = request.TryGetValue("ids", out raw) ? raw as IList : null;
            if (ids == null || ids.Count == 0 || ids.Count > 80 ||
                ids.Cast<object>().Any(i => !(i is int) || (int)i < 1))
                throw new ArgumentException("请指定 1–80 条消息。");
            // Validate and write the whole batch in one statement. No shared
            // high-water mark: viewing a later mention must not clear another.
            string parameters = string.Join(",", Enumerable.Repeat("?", ids.Count));
            db.Query(@"INSERT OR IGNORE INTO room_web_mentions(message_id)
                SELECT id FROM messages WHERE agent<>'web' AND id IN (" + parameters + ")",
                ids.Cast<object>().ToArray());
            if (db.One("SELECT changes() AS n").Number("n") != 0) revision++;
        }

        void MarkRead(int id, string name, bool context = false)
        {
            long now = Shared.Now;
            db.Query("INSERT OR IGNORE INTO room_receipts(message_id,reader,read_at,context_at) VALUES(?,?,?,?)",
                id, name, now, context ? (object)now : null);
            if (db.One("SELECT changes() AS n").Number("n") != 0) revision++;
            else if (context)
            {
                db.Query("UPDATE room_receipts SET context_at=? WHERE message_id=? AND reader=? AND context_at IS NULL",
                    now, id, name);
                if (db.One("SELECT changes() AS n").Number("n") != 0) revision++;
            }
        }

        void MarkProcessing(int id, string name)
        {
            // Progress is accepted only for a receipt already correlated to the
            // native input. An unrelated active turn must not advance a message.
            db.Query(@"UPDATE room_receipts SET processing_at=? WHERE message_id=? AND reader=?
                AND processing_at IS NULL AND answered_at IS NULL", Shared.Now, id, name);
            if (db.One("SELECT changes() AS n").Number("n") != 0) revision++;
        }

        void MarkSkipped(int id, string name)
        {
            MarkRead(id, name);
            db.Query("INSERT OR IGNORE INTO room_message_delivery(message_id,reader) VALUES(?,?)", id, name);
            db.Query(@"UPDATE room_message_delivery SET skipped_at=? WHERE message_id=? AND reader=?
                AND skipped_at IS NULL", Shared.Now, id, name);
            if (db.One("SELECT changes() AS n").Number("n") != 0) revision++;
        }

        void MarkAnswered(int id, string name, int response)
        {
            // Only a posted reply can complete a chat receipt. Old versions
            // also filled answered_at on a pass, so date the first real reply.
            MarkRead(id, name);
            db.Query(@"UPDATE room_receipts SET answered_at=?,response_id=?
                WHERE message_id=? AND reader=? AND response_id IS NULL", Shared.Now, response, id, name);
            if (db.One("SELECT changes() AS n").Number("n") != 0) revision++;
        }

        // Preview only the direct parent. Never expand ancestors recursively or
        // place the entire history into a reply sent to a model.
        void ReplyPreviews(List<Map> messages)
        {
            // Older rooms linked a batch handoff to the last greeting. Mask
            // only that generated link on the board, leaving the archive and
            // all genuine replies (including the members' updates) untouched.
            var legacy = messages.Where(m => m.Text("agent") == CodexLink.Admin && m.Number("reply_to") > 0).ToList();
            if (legacy.Count > 0)
            {
                var alignment = new HashSet<int>(db.Query(@"SELECT DISTINCT j.source FROM room_jobs j
                    JOIN messages m ON m.id=j.source JOIN messages p ON p.id=m.reply_to
                    WHERE p.kind='greeting' AND j.category='discussion' AND j.mode IN ('align_share','align_join')
                    AND j.source IN (" + string.Join(",", Enumerable.Repeat("?", legacy.Count)) + ")",
                    legacy.Select(m => m["id"]).ToArray()).Select(r => r.Number("source")));
                foreach (var message in legacy)
                    if (alignment.Contains(message.Number("id"))) message["reply_to"] = null;
            }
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

        // Null means a public message. An empty set means there is nobody
        // whose acknowledgement should appear (e.g. an admin answering a user).
        HashSet<string> ReceiptTargets(Map row, List<string> read)
        {
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string author = row.Text("agent");
            if (row.Text("kind") == "greeting")
            {
                // Mentioning everyone does not imply that every agent has read
                // this greeting or owes its author a separate answer.
                foreach (string reader in read)
                    if (!Paths.Same(reader, names.Display(author))) targets.Add(reader);
                return targets;
            }
            if (row.Text("roster").Length > 0)
            {
                foreach (string login in row.Text("roster").Split(',')) targets.Add(names.Display(login));
                return targets;
            }
            if (author == CodexLink.Admin || author == "AntigravityRoomAdmin") return targets;
            var mentions = MemberId.Mention.Matches(row.Text("body")).Cast<Match>()
                .Select(m => m.Groups[1].Value).ToList();
            if (author == "web" && (mentions.Any(m => Paths.Same(m, CodexLink.Admin)) ||
                mentions.Count == 0 && (row.Text("reply_author") == CodexLink.Admin || row.Text("reply_author") == "AntigravityRoomAdmin")))
            {
                // A member named in a management instruction is not an addressee.
                targets.Add(CodexLink.Admin);
                if (row.Number("delegated") != 0 || read.Contains("AntigravityRoomAdmin"))
                    targets.Add("AntigravityRoomAdmin");
                return targets;
            }
            if (mentions.Any(MemberId.Broadcast)) return null;
            string parent = row.Text("reply_author");
            if (mentions.Count == 0 && parent == "") return null;
            if (parent.Length > 0 && mentions.Count == 0) mentions.Add(parent);
            foreach (string name in mentions)
            {
                string login = names.Login(name);
                if (!Paths.Same(login, author) && !Paths.Same(login, "web") &&
                    !Paths.Same(login, CodexLink.Admin) && !Paths.Same(login, "AntigravityRoomAdmin"))
                    targets.Add(names.Display(login));
            }
            return targets;
        }

        // Thinking is a short-lived overlay on a real read. The processing
        // timestamp and the presence of a reply never keep the spinner alive.
        static string ReceiptState(Map item)
        {
            if (item.Flag("read"))
                return item.Text("activity") == "thinking" && !item.Flag("replied") &&
                    !item.Flag("skipped") && !item.Flag("synchronized") ? "thinking" : "read";
            // Every row here is already committed. A busy or unreachable client
            // affects pickup, never the sender's successful append to history.
            return "sent";
        }

        bool NativeQueued(int id)
        {
            Discussion session;
            return activeDiscussions.TryGetValue(id, out session) && session.NativeQueued;
        }

        void ReceiptStage(Map item, Map job)
        {
            string stage = job.Text("stage");
            item["stage"] = stage;
            if (job.Number("can_retry") == 1) item["retry_job"] = job["id"];
            if (job.Number("retry_of") > 0)
            {
                item["retry_of"] = job["retry_of"];
                item["attempt_id"] = job["id"];
                if (job.Text("attempt_sent_at") == "") item.Remove("delivered_at");
                else item["delivered_at"] = job["attempt_sent_at"];
            }
            if (stage == "talk_wait" && NativeQueued(job.Number("id"))) item["native_queued"] = true;
            if (stage == "failed" || stage == "cancelled") item["stopped_at"] = job["updated_at"];
            if (job.Text("mode") == "task_sync" && stage == "done") item["synchronized"] = true;
            if (stage == "failed" || stage == "cancelled" || stage == "peer_wait" || stage == "talk_queued" ||
                stage == "talk_wait" || stage == "talk_ready" || stage == "talk_busy" || stage == "review_dispatch")
                item["detail"] = Short(job.Text("detail"), 220);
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
            var recipients = new Map();
            var receiptProgress = new Map();
            if (ids.Count > 0)
            {
                string parameters = "(" + string.Join(",", Enumerable.Repeat("?", ids.Count)) + ")";
                object[] values = ids.Cast<object>().ToArray();
                long now = Shared.Now;
                var live = memberSignals.Values.Concat(jobSignals.Values)
                    .Where(s => s.Messages != null && s.Until > now && (s.ObservedUntil == 0 || s.ObservedUntil > now))
                    .SelectMany(s => s.Messages.Select(id => new { id, s.Reader, s.State })).ToLookup(s => s.id);
                var progress = db.Query(@"SELECT r.message_id,r.reader,r.read_at,r.context_at,r.processing_at,
                    CASE WHEN r.response_id IS NULL THEN r.answered_at END AS completed_at,m.id AS response_id,m.created_at AS answered_at
                    FROM room_receipts r LEFT JOIN messages m ON m.id=r.response_id
                        AND m.reply_to=r.message_id AND m.agent=r.reader AND m.kind NOT IN ('status','greeting')
                    WHERE r.message_id IN " + parameters + " ORDER BY r.read_at,r.reader", values)
                    .ToLookup(r => r.Number("message_id"));
                var deliveries = db.Query(@"SELECT message_id,reader,sent_at,skipped_at FROM room_message_delivery
                    WHERE message_id IN " + parameters, values).ToLookup(r => r.Number("message_id"));
                var exchanges = db.Query(@"SELECT id,peer_message,profile,stage,detail,updated_at FROM room_jobs
                    WHERE stage<>'done' AND NOT EXISTS (SELECT 1 FROM room_delivery_routes WHERE retry_of=room_jobs.id)
                    AND peer_message IN " + parameters + " ORDER BY id", values)
                    .ToLookup(r => r.Number("peer_message"));
                var jobs = db.Query(@"SELECT id,source,category,mode,profile,stage,detail,note,updated_at,
                    (SELECT sent_at FROM room_delivery_routes WHERE job_id=room_jobs.id) AS attempt_sent_at" + RetryColumns + @"
                    FROM room_jobs WHERE category IN ('discussion','mention','members')
                    AND NOT EXISTS (SELECT 1 FROM room_delivery_routes WHERE retry_of=room_jobs.id)
                    AND source IN " + parameters + " ORDER BY id", values)
                    .ToLookup(r => r.Number("source"));
                foreach (var row in db.Query(@"SELECT m.id,m.agent,m.kind,m.body,m.created_at,p.agent AS reply_author,
                    (SELECT group_concat(note, ',') FROM room_jobs j WHERE j.source=m.id AND j.category='discussion'
                        AND j.mode NOT IN ('light','deep') AND NOT EXISTS
                        (SELECT 1 FROM room_delivery_routes r WHERE r.retry_of=j.id)) AS roster,
                    EXISTS(SELECT 1 FROM room_jobs j WHERE j.source=m.id AND j.category='mention'
                        AND j.ended=0 AND j.stage IN ('forwarded','ag_wait','ag_read')) AS delegated
                    FROM messages m LEFT JOIN messages p ON p.id=m.reply_to WHERE m.id IN " + parameters, values))
                {
                    string key = row.Text("id");
                    var rows = new Dictionary<string, Map>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in progress[row.Number("id")])
                    {
                        var name = names.Display(item.Text("reader"));
                        item["reader"] = name;
                        item.Remove("message_id");
                        rows[name] = item;
                    }
                    var read = rows.Keys.ToList();
                    foreach (var signal in live[row.Number("id")])
                    {
                        Map item;
                        if (rows.TryGetValue(names.Display(signal.Reader), out item)) item["activity"] = signal.State;
                    }
                    foreach (var delivery in deliveries[row.Number("id")])
                    {
                        var name = names.Display(delivery.Text("reader"));
                        Map item;
                        if (!rows.TryGetValue(name, out item)) rows[name] = item = new Map { { "reader", name } };
                        if (delivery.Text("sent_at") != "") item["delivered_at"] = delivery["sent_at"];
                        if (delivery.Text("skipped_at") != "" && item.Number("response_id") == 0)
                            item["skipped"] = true;
                        if (name == "AntigravityRoomAdmin") row["delegated"] = 1;
                    }
                    var targets = ReceiptTargets(row, read);
                    foreach (var exchange in exchanges[row.Number("id")])
                    {
                        string name = exchange.Text("profile");
                        if (targets != null) targets.Add(name);
                        Map item;
                        if (!rows.TryGetValue(name, out item)) rows[name] = item = new Map { { "reader", name } };
                        ReceiptStage(item, exchange);
                    }
                    if (targets != null)
                    {
                        // A later handoff can introduce an actual reader who was
                        // not on the first roster. Keep admin-only receipts scoped.
                        if (row.Text("agent") != CodexLink.Admin && row.Text("agent") != "AntigravityRoomAdmin" &&
                            !targets.Contains(CodexLink.Admin))
                            foreach (var receipt in rows.Values)
                                if (receipt.Text("context_at") != "") targets.Add(receipt.Text("reader"));
                        // A quoted participant may join the exchange later.
                        // Only include them after actually receiving the topic.
                        foreach (var job in jobs[row.Number("id")])
                            if (job.Text("category") == "discussion" && (job.Text("mode") == "light" || job.Text("mode") == "deep"))
                                foreach (var member in job.Text("note").Split(','))
                                    if (read.Contains(names.Display(member))) targets.Add(names.Display(member));
                        if (row.Text("kind") != "greeting" && row.Text("agent") != "web" && row.Text("agent") != CodexLink.Admin &&
                            row.Text("agent") != "AntigravityRoomAdmin")
                            foreach (var receipt in rows.Values)
                                if (receipt.Number("response_id") > 0 || receipt.Text("delivered_at") != "" ||
                                    receipt.Flag("skipped") || receipt.Text("completed_at") != "") targets.Add(receipt.Text("reader"));
                        recipients[key] = targets.ToArray();
                        read.RemoveAll(r => !targets.Contains(r));
                        foreach (string name in targets)
                            if (!rows.ContainsKey(name)) rows[name] = new Map { { "reader", name } };
                    }
                    // Include terminal states even after the job has left the
                    // recent-requests panel. Never expose the target thread ID.
                    foreach (var job in jobs[row.Number("id")])
                    {
                        bool talk = job.Text("category") == "discussion";
                        if (talk && (job.Text("mode") == "light" || job.Text("mode") == "deep")) continue;
                        string stage = job.Text("stage");
                        string[] addresses = talk ? job.Text("note").Split(',') : new[] {
                            stage == "ag_read" || stage == "ag_wait" || stage == "forwarded" ||
                            row.Number("delegated") != 0 || read.Contains("AntigravityRoomAdmin") ? "AntigravityRoomAdmin" : CodexLink.Admin };
                        foreach (string address in addresses)
                        {
                            Map item;
                            if (!rows.TryGetValue(names.Display(address), out item)) continue;
                            if (job.Text("mode") == "discussion" && !Paths.Same(item.Text("reader"), job.Text("profile")) &&
                                stage != "failed" && stage != "cancelled" && stage != "talk_queued") continue;
                            ReceiptStage(item, job);
                        }
                    }
                    readers[key] = read;
                    var visible = rows.Values.Where(r => targets == null || targets.Contains(r.Text("reader"))).ToList();
                    foreach (var item in visible)
                    {
                        // Before 1.14.3 an explicit pass was stored as completion
                        // without a response. Sync and admin actions are distinct.
                        if (item.Text("completed_at") != "" && item.Number("response_id") == 0 && !item.Flag("synchronized")
                            && item.Text("reader") != CodexLink.Admin && item.Text("reader") != "AntigravityRoomAdmin")
                            item["skipped"] = true;
                        item.Remove("completed_at");
                        item["sent_at"] = row["created_at"];
                        // Receipt of a validated reply is separate from pickup.
                        // A pass, a status update and a sync ACK are not answers.
                        item["replied"] = item.Number("response_id") > 0 && item.Text("answered_at") != "";
                        item["read"] = item.Text("read_at") != "" || item.Flag("skipped") ||
                            item.Flag("synchronized") || item.Flag("replied");
                        item["state"] = ReceiptState(item);
                    }
                    receiptProgress[key] = visible;
                }
            }
            result["read_by"] = readers;
            result["receipt_to"] = recipients;
            result["receipt_progress"] = receiptProgress;
        }

        static bool ValidActivity(string activity)
        {
            return activity == "thinking" || activity == "approval" || activity == "input" || activity == "idle";
        }

        string MemberActivity(string agent, string activity, Map request = null, int[] messages = null)
        {
            if (!ValidActivity(activity)) throw new ArgumentException("成员状态可选 thinking、approval、input、idle。");
            string previous = MemberState(agent);
            if (activity == "idle") memberSignals.Remove(agent);
            else
            {
                Signal prior;
                var signal = new Signal { State = activity, Deadline = Shared.Now + 900000, Reader = agent,
                    Messages = messages ?? (memberSignals.TryGetValue(agent, out prior) && prior.Until > Shared.Now ? prior.Messages : null),
                    Until = Shared.Now + (activity == "thinking" ? 120000 : 900000) };
                Guid target;
                if (activity == "thinking" && link != null && request != null &&
                    Guid.TryParseExact(request.Text("source_thread"), "D", out target) && target != Guid.Empty)
                {
                    var channel = Channel(agent, target.ToString());
                    if (channel != null)
                    {
                        signal.Client = channel.Text("client");
                        signal.WorkspaceKey = channel.Text("workspace");
                        signal.Target = target.ToString();
                        signal.Generation = Guid.NewGuid().ToString("N");
                    }
                }
                memberSignals[agent] = signal;
                if (signal.Client == "codex" && !CodexWorkspace.IsControl(signal.WorkspaceKey))
                {
                    var pinned = link;
                    ThreadPool.QueueUserWorkItem(_ => ObserveMember(agent, signal, pinned));
                }
            }
            if (previous != activity || messages != null) revision++;
            return activity;
        }

        // Observe only a confirmed, currently processing member. No list of
        // unrelated user conversations is needed. Outdated replies are ignored.
        void ObserveMember(string agent, Signal signal, CodexLink pinned)
        {
            try
            {
                using (var rpc = new CodexConnection(pinned, Workspace(pinned, signal.WorkspaceKey)))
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
            Signal signal;
            if (!jobSignals.TryGetValue(id, out signal) || signal.Stage != stage || signal.State != activity)
            {
                revision++;
                signal = new Signal { State = activity, Stage = stage };
                if (activity != "idle")
                {
                    Discussion session;
                    if (stage == "talk_read" && activeDiscussions.TryGetValue(id, out session))
                    {
                        signal.Reader = session.Speaker.Text("reader");
                        signal.Messages = new[] { session.ReplyTo };
                    }
                    else if (stage == "review_read" || stage == "ag_read")
                    {
                        var job = db.One("SELECT source,category FROM room_jobs WHERE id=?", id);
                        if (job != null && (job.Text("category") == "members" || job.Text("category") == "mention"))
                        {
                            signal.Reader = stage == "review_read" ? CodexLink.Admin : "AntigravityRoomAdmin";
                            signal.Messages = new[] { job.Number("source") };
                        }
                    }
                    if (signal.Messages != null) MarkProcessing(signal.Messages[0], signal.Reader);
                }
            }
            signal.Until = Shared.Now + 20000;
            jobSignals[id] = signal;
        }

        void ExpireActivity()
        {
            long now = Shared.Now;
            foreach (var key in memberSignals.Where(p => p.Value.Until < now ||
                (p.Value.ObservedUntil > 0 && p.Value.ObservedUntil < now)).Select(p => p.Key).ToList())
                if (memberSignals.Remove(key)) revision++;
            foreach (var key in jobSignals.Where(p => p.Value.Until < now).Select(p => p.Key).ToList())
                if (jobSignals.Remove(key)) revision++;
            foreach (var row in db.Query("SELECT id FROM room_jobs WHERE ended=0 AND stage NOT IN ('talk_queued','talk_busy','peer_wait','queued','talk_read','review_read','ag_read','await_user') AND updated_at <= ?", now - ReminderDelay))
                if (!NativeQueued(row.Number("id")) && delayed.Add(row.Number("id"))) revision++;
        }

        List<Map> Activity()
        {
            var rows = new List<Map>();
            foreach (var pair in memberSignals)
                rows.Add(new Map { { "name", names.Display(pair.Key) }, { "state", pair.Value.State },
                    { "client", pair.Value.Client == "antigravity" ? "Antigravity" : pair.Value.Client == "codex" ? "Codex" : "" } });
            foreach (var job in db.Query("SELECT id,source,stage,profile,client,review,category,workspace,mode,detail FROM room_jobs WHERE ended=0 ORDER BY id"))
            {
                int id = job.Number("id");
                string stage = job.Text("stage");
                if (stage == "queued" || stage == "peer_wait" || stage == "talk_queued" || stage == "talk_busy" || stage == "codex_ready" || stage == "await_user") continue;
                bool discussion = job.Text("category") == "discussion";
                bool target = discussion || stage == "accepting" || stage == "inviting";
                bool ag = discussion ? job.Text("client") == "antigravity" :
                    stage != "inviting" && stage != "reviewing" && stage != "review_dispatch" && stage != "review_read";
                string actor = target ? job.Text("profile") : ag ? "AntigravityRoomAdmin" : CodexLink.Admin;
                Signal signal;
                bool observed = jobSignals.TryGetValue(id, out signal) && signal.Stage == stage;
                string state = observed ? signal.State : "waiting";
                bool desktop = !ag && (CodexWorkspace.IsControl(job.Text("workspace")) ||
                    job.Text("category") == "directory" || (job.Text("category") == "members" && job.Text("mode") == "lookup"));
                if (ag && !online) state = "offline";
                else if (stage == "approved" && job.Text("review") == "auto" && !supportsAuto) state = "upgrade";
                else if (!desktop && delayed.Contains(id) && !NativeQueued(id) && (!observed || state == "idle")) state = "delayed";
                if (state == "idle") state = "waiting";
                var activity = new Map { { "name", actor }, { "state", state }, { "job", id }, { "source", job["source"] },
                    { "client", ag ? "Antigravity" : "Codex" }, { "stage", stage } };
                Discussion session;
                if (stage == "talk_read" && activeDiscussions.TryGetValue(id, out session) &&
                    (session.ProjectGrant != null || session.Reception != null))
                {
                    if (!session.UsingParent) activity["project_branch"] = true;
                    if (session.Receiving) activity["receiving"] = true;
                    if (session.PendingCommand != null)
                    {
                        activity["state"] = "approval";
                        activity["review_key"] = session.PendingCommand.Key;
                    }
                }
                if (desktop && state == "waiting") activity["detail"] = job.Text("detail");
                rows.Add(activity);
            }
            return rows;
        }
    }
}
