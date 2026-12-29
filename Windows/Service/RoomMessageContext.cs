using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Only exact, explicitly selected room IDs cross a conversation boundary.
        // Never traverse reply chains or parse numbers out of prose/code.
        const int ReferenceLimit = 3, ReferenceChars = 32000, MaxReadsPerDelivery = 6;

        readonly Dictionary<string, Queue<long>> memberLookups = new Dictionary<string, Queue<long>>(StringComparer.OrdinalIgnoreCase);

        void LimitMemberLookup(string reader, int id)
        {
            // A room_message fetch for a missing original is a narrow tool.
            // Rate-limit it independently of RPC sessions and cursor updates.
            Queue<long> recent;
            if (!memberLookups.TryGetValue(reader, out recent))
                memberLookups[reader] = recent = new Queue<long>();
            long now = Shared.Now;
            while (recent.Count != 0 && recent.Peek() < now - 60000) recent.Dequeue();
            if (recent.Count >= 6) throw new InvalidOperationException("按编号补读过于频繁，每位成员每分钟最多 6 次。");
            recent.Enqueue(now);
            SourceIds(new Map { { "refs", new[] { id } } }, "refs");
        }

        static void LimitHistory(List<Map> rows, bool newest)
        {
            // Keep whole messages. A cursor advances only over delivered rows.
            int characters = ReferenceChars;
            if (newest) rows.Reverse();
            int keep = 0;
            foreach (var item in rows)
            {
                characters -= item.Text("body").Length;
                if (characters < 0 && keep > 0) break;
                keep++;
            }
            if (keep < rows.Count) rows.RemoveRange(keep, rows.Count - keep);
            if (newest) rows.Reverse();
        }

        int[] SourceIds(Map request, string key)
        {
            if (!request.ContainsKey(key)) return new int[0];
            var array = request[key] as IList;
            if (array == null || array.Count < 1 || array.Count > ReferenceLimit)
                throw new ArgumentException("每次可引用 1–3 个具体消息编号。");
            var ids = new HashSet<int>();
            foreach (var value in array)
                if (!(value is int) || (int)value < 1 || !ids.Add((int)value))
                    throw new ArgumentException("请使用互不重复的正整数消息编号。");
            int length = 0;
            foreach (int id in ids)
            {
                var record = db.One(@"SELECT m.body FROM messages m WHERE m.id=? AND m.agent NOT IN (?,?)
                    AND NOT EXISTS(SELECT 1 FROM room_jobs j WHERE j.source=m.id
                        AND j.category IN ('mention','members','invite','directory','alignment'))",
                    id, CodexLink.Admin, "AntigravityRoomAdmin");
                if (record == null) throw new ArgumentException("消息 #" + id + " 不在本房间可供协作引用的消息中。");
                length += record.Text("body").Length;
            }
            if (length > ReferenceChars) throw new ArgumentException("引用原文合计超过 32000 字，请只选必要的消息。");
            return ids.ToArray();
        }

        Map SourceRecord(int id)
        {
            var row = db.One("SELECT id,agent,kind,body FROM messages WHERE id=?", id);
            if (row == null) throw new InvalidOperationException("引用原文已不可用。");
            row["author"] = row.Text("agent") == "web" ? "用户" : names.Display(row.Text("agent"));
            row.Remove("agent");
            // File content, filesystem paths and parent messages are not inherited.
            row["attachments"] = db.Query("SELECT filename FROM room_attachments WHERE message_id=? ORDER BY rowid", id);
            return row;
        }

        Map CollaborationData(Discussion session)
        {
            var items = new List<Map>();
            var questions = new HashSet<int>();
            int remaining = ReferenceChars;
            // Explicit reads reserve the budget before unsolicited, potentially
            // long peer replies. Those can be fetched later by answer ID.
            foreach (var response in session.Received.OrderByDescending(r => r.Flag("requested")))
            {
                var item = new Map(response);
                int question = item.Number("question");
                if (question > 0 && questions.Add(question)) item["question_text"] = SourceRecord(question).Text("body");
                int answer = item.Number("answer");
                if (answer > 0)
                {
                    var row = SourceRecord(answer);
                    if (row.Text("body").Length <= remaining)
                    {
                        item["original"] = row;
                        remaining -= row.Text("body").Length;
                    }
                    else { item["fetch_required"] = true; response["fetch_required"] = true; }
                }
                items.Add(item);
            }
            var result = new Map { { "enabled", CanDiscuss(session) } };
            session.ContactRoutes.Clear();
            if (result.Flag("enabled"))
            {
                IncludeRows(result, "peers", PeerDirectory(session.Scope, session.Speaker.Text("reader")));
                var routes = WorkbenchList(session.Speaker, false);
                foreach (var route in routes) session.ContactRoutes.Add(route.Text("route"));
                IncludeRows(result, "workbenches", routes);
            }
            if (session.Index == 0)
                IncludeRows(result, "references", session.References.Select(SourceRecord).ToList());
            else if (session.References.Length > 0)
                result["previous_refs"] = session.References;
            if (session.Index > 0 && (session.InterleavedTopics.Count >= ResumeAfterMessages ||
                session.ProjectGrant != null && session.RecentPeerRefs.Length > 0))
            {
                // Only this work's anchor IDs. Do not expose intervening
                // messages, parent tasks of a peer, or synthetic read events.
                result["resume_refs"] = new[] { session.Topic, session.Parent }
                    .Concat(session.RecentPeerRefs).Where(id => id > 0).Distinct().ToArray();
            }
            IncludeRows(result, "inbox", items);
            if (session.ProjectGrant != null && session.Index > 0 && session.Fetched.Count > 0)
            {
                // A temporary branch starts empty. Keep only originals this
                // member explicitly asked for in this job. New replies win.
                var previous = new List<Map>();
                var present = new HashSet<int>(items.Where(r => r.ContainsKey("original")).Select(r => r.Number("answer")));
                remaining = Math.Min(8000, remaining);
                session.DroppedReads.Clear();
                foreach (int id in session.Fetched.AsEnumerable().Reverse().Distinct().Where(id => !present.Contains(id)))
                {
                    var row = SourceRecord(id);
                    int size = row.Text("body").Length;
                    if (size > remaining) { session.DroppedReads.Add(id); continue; }
                    previous.Add(row);
                    remaining -= size;
                }
                IncludeRows(result, "previous_reads", previous);
                if (session.DroppedReads.Count > 0) result["omitted_reads"] = session.DroppedReads.ToArray();
            }
            if (session.Fetched.Count > 0) result["reads_left"] = MaxReadsPerDelivery - session.Fetched.Count;
            if (session.Lookups.Count > 0) result["cards_left"] = MaxCardReads - session.Lookups.Count;
            return result;
        }

        void RequestSources(Discussion session, Map request)
        {
            int[] ids = SourceIds(request, "fetch");
            var queued = session.Incoming.Where(item => item.Flag("requested")).Select(item => item.Number("answer")).ToArray();
            if (ids.Length == 0 || ids.Any(id => id == session.Topic || id == session.Parent || queued.Contains(id) ||
                session.Index == 0 && session.References.Contains(id) ||
                session.Fetched.Contains(id) && (!session.DroppedReads.Contains(id) || session.Fetched.Count(n => n == id) > 1)) ||
                session.Fetched.Count + ids.Length > MaxReadsPerDelivery)
                throw new ArgumentException("请只补取确实缺失的消息，每项工作最多补读 6 条，不要重复取件。");
            if (queued.Length > 0 && queued.Concat(ids).Sum(id => SourceRecord(id).Text("body").Length) > ReferenceChars)
                throw new ArgumentException("本批原文合计超过 32000 字，先接收已申请的原文再按需补读。");
            foreach (int id in ids)
            {
                session.Fetched.Add(id);
                session.Incoming.Add(new Map { { "answer", id }, { "requested", true } });
            }
            session.Yielding = true;
        }

        void AcknowledgeContext(Discussion session, string actor)
        {
            var sent = session.Received.Where(i => !i.Flag("fetch_required")).Select(i => i.Number("answer"));
            if (session.Index == 0)
            {
                sent = sent.Concat(session.References);
                // Originals are present on the first page. Later acknowledgements
                // certify the sync, not the time these messages entered context.
                if (session.FullSync != null)
                    sent = sent.Concat(session.FullSync.References.Select(row => row.Number("id")));
            }
            foreach (int id in sent.Where(i => i > 0).Distinct())
            {
                var row = db.One("SELECT agent FROM messages WHERE id=?", id);
                if (row != null && !Paths.Same(row.Text("agent"), actor)) MarkRead(id, actor, context: true);
            }
        }
    }
}
