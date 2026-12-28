using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // One coordinator turn per invitation batch. Incumbents report in
        // parallel, then newcomers get their concise handoff. Only the actual
        // validated channels present at the review can take a turn.
        sealed class AlignmentBrief
        {
            public List<Map> Members;
            public HashSet<string> Newcomers;
            public Map Facts;
            public long WaitUntil;
            public readonly List<Map> Updates = new List<Map>();
        }

        // A later invitation (even in the same batch) must not wake an
        // agent the user asked to leave unassigned. Its next real user
        // delivery, not another greeting, ends that initial waiting period.
        HashSet<string> DeferredNewcomers()
        {
            return new HashSet<string>(db.Query(@"SELECT i.reader FROM room_introductions i
                JOIN room_jobs j ON j.id=i.job_id WHERE j.defer_assignment=1 AND NOT EXISTS(
                    SELECT 1 FROM room_receipts r JOIN messages m ON m.id=r.message_id
                    JOIN room_jobs d ON d.source=m.id AND d.category='discussion' AND d.mode='direct' AND d.note=i.reader
                    WHERE r.reader=i.reader AND r.message_id>COALESCE(i.message_id,j.source) AND m.agent='web')")
                .Select(row => row.Text("reader")), StringComparer.OrdinalIgnoreCase);
        }

        void QueueAlignment(Map completed)
        {
            if (closed || link == null || !link.HasAdmin || !Preferences().Flag("onboarding")) return;
            int source = completed.Number("source");
            if (source > 0 && db.One(@"SELECT id FROM room_jobs WHERE category='invite' AND source=? AND ended=0 LIMIT 1",
                source) != null) return;
            // Form invitations have no source message and belong to separate
            // user actions. Chat invites with the same source are a single batch.
            var group = db.Query(@"SELECT i.reader,i.message_id,i.job_id FROM room_introductions i
                JOIN room_jobs j ON j.id=i.job_id JOIN room_channels c ON c.reader=i.reader
                WHERE j.source=? AND (j.source>0 OR j.id=?) AND j.stage='joined'
                AND i.alignment_id IS NULL AND i.message_id IS NOT NULL ORDER BY i.message_id",
                source, completed.Number("id"));
            if (group.Count == 0) return;
            var review = Enqueue("alignment", group.Last().Number("message_id"), "codex", "onboarding", "", "", "", 0);
            foreach (var member in group)
                db.Query("UPDATE room_introductions SET alignment_id=? WHERE job_id=? AND alignment_id IS NULL",
                    review["id"], member["job_id"]);
        }

        string ConfirmedFocus(Map actor)
        {
            var row = db.One("SELECT focus FROM room_responsibilities WHERE reader=? AND fingerprint=?",
                actor["reader"], actor["fingerprint"]);
            return row == null ? "" : row.Text("focus");
        }

        Map AlignmentFacts()
        {
            var tasks = TaskSummaries(db.Query(TaskSummary +
                "WHERE v.personal_key='' AND t.state<>'done' ORDER BY t.updated_at DESC,t.id DESC LIMIT 8"));
            var decisions = db.Query(@"SELECT d.id,substr(d.title,1,100) AS title,substr(d.body,1,200) AS excerpt,m.status,m.version
                FROM decisions d JOIN room_decision_meta m ON m.decision_id=d.id
                WHERE m.personal_key='' AND m.status IN ('confirmed','consensus') ORDER BY m.changed_at DESC,d.id DESC LIMIT 5");
            // Do not relay targeted instructions, private invitation notes,
            // nested quotes, files, logs or entire conversation transcripts.
            var recent = new List<Map>();
            foreach (var item in db.Query(@"SELECT id,agent,body FROM messages
                WHERE reply_to IS NULL AND kind IN ('msg','proposal','question','status','task')
                AND body<>'' AND agent NOT IN ('RoomAdmin','AntigravityRoomAdmin')
                ORDER BY id DESC LIMIT 32"))
            {
                if (MemberId.Mention.Matches(item.Text("body")).Cast<Match>()
                    .Any(m => !MemberId.Broadcast(m.Groups[1].Value))) continue;
                recent.Add(new Map { { "id", item["id"] }, { "author", item.Text("agent") == "web" ? "用户" : names.Display(item.Text("agent")) },
                    { "excerpt", Short(item.Text("body"), 180) } });
                if (recent.Count == 4) break;
            }
            recent.Reverse();
            return new Map { { "tasks", tasks }, { "decisions", decisions }, { "recent_public", recent } };
        }

        string PrepareAlignment(Map job, Map data)
        {
            int id = job.Number("id");
            var waiting = DeferredNewcomers();
            var members = Speakers().Where(m => !waiting.Contains(m.Text("reader"))).ToList();
            var newIds = new HashSet<string>(db.Query("SELECT reader FROM room_introductions WHERE alignment_id=?", id)
                .Select(r => r.Text("reader")), StringComparer.OrdinalIgnoreCase);
            if (!members.Any(m => newIds.Contains(m.Text("reader"))))
                throw new InvalidOperationException("受邀成员已不在当前房间，未发起对齐。");
            var facts = AlignmentFacts();
            var roster = new List<Map>();
            foreach (var actor in members)
            {
                string reader = actor.Text("reader");
                var intro = db.One("SELECT i.context,i.responsibility,i.message_id,i.job_id,m.body FROM room_introductions i LEFT JOIN messages m ON m.id=i.message_id WHERE i.reader=?", reader);
                roster.Add(new Map {
                    { "name", names.Display(reader) }, { "newcomer", newIds.Contains(reader) },
                    { "confirmed_focus", ConfirmedFocus(actor) },
                    { "initial_context", intro == null ? "" : intro.Text("context") },
                    { "introduction", intro == null ? "" : intro.Text("responsibility") },
                    { "greeting", intro != null && newIds.Contains(reader) ? intro.Text("body") : "" },
                    { "greeting_id", intro != null && newIds.Contains(reader) ? intro.Number("message_id") : 0 },
                    { "assigned", AssignmentFor(reader).Length > 0 }
                });
            }
            facts["members"] = roster;
            data["brief"] = facts;
            // Keep private channel IDs server-side. The MCP payload contains
            // only the team-facing facts, not this dispatch snapshot.
            job["brief"] = new AlignmentBrief { Members = members, Newcomers = newIds, Facts = facts };
            return "问候已发布。请用 local 和 260 字内的 reply 发起一次交接。只依据 brief 概括目标、在办任务、阻塞与相关结论。" +
                "保留用户分工和现有负责人，请成员补充进展并各自明确下一步。" +
                "共识仅供参考，缺信息就说明。无需 @、actions 或转交，不代接任务。";
        }


        // A verified delivery of the brief carries each actual greeting,
        // never its parent (which can be an admin-only instruction).
        void ReadGreetings(AlignmentBrief brief, string reader)
        {
            foreach (var person in brief.Facts.Rows("members"))
                if (person.Number("greeting_id") > 0 && !Paths.Same(names.Login(person.Text("name")), reader))
                    MarkRead(person.Number("greeting_id"), reader);
        }

        bool CurrentMember(Map actor)
        {
            string reader = actor.Text("reader");
            Map channel = Channel(reader, actor.Text("target"));
            if (channel == null || channel.Text("fingerprint") != actor.Text("fingerprint")) return false;
            var invite = db.One("SELECT job_id FROM room_introductions WHERE reader=?", reader);
            return actor.Number("membership") == (invite == null ? 0 : invite.Number("job_id"));
        }

        void StartAlignment(Map job, string reply)
        {
            var brief = (AlignmentBrief)job["brief"];
            var members = brief.Members.Where(CurrentMember)
                .OrderBy(m => brief.Newcomers.Contains(m.Text("reader"))).ToList();
            if (!members.Any(m => brief.Newcomers.Contains(m.Text("reader"))))
            {
                Finish(job, "cancelled", "受邀成员已离开或更换对话，已取消对齐。");
                return;
            }
            reply = Regex.Replace(reply, @"^(?:\s*[@＠](?:所有人|所有智能体|全员|all\b|agents\b)[，,:：\s]*)+", "",
                RegexOptions.IgnoreCase).Trim();
            if (reply.Length == 0) throw new InvalidOperationException("RoomAdmin 未返回状态摘要。");
            var added = new List<Discussion>();
            const int wait = 30000;
            Atomic(() => {
                string addresses = members.Count == Speakers().Count ? "@所有智能体" :
                    string.Join(" ", members.Select(m => "@" + names.Display(m.Text("reader"))));
                // The last greeting releases the batch. The handoff belongs to the whole room.
                var kickoff = Update("post", new Map { { "kind", "msg" },
                    { "body", addresses + " " + Short(reply, 600) } }, CodexLink.Admin);
                int topic = kickoff.Number("id");
                long now = Shared.Now;
                brief.WaitUntil = now + wait;
                foreach (var member in members)
                {
                    string reader = member.Text("reader");
                    bool joining = brief.Newcomers.Contains(reader);
                    string mode = joining ? "align_join" : "align_share";
                    db.Query(@"INSERT INTO room_jobs(category,source,client,mode,profile,target,note,manage,stage,detail,created_at,updated_at)
                        VALUES('discussion',?,?,?,?, '',?,0,'talk_queued',?,?,?)",
                        topic, member["client"], mode, names.Display(reader), reader,
                        joining ? "等待交接，随后确认下一步分工。" : "等待补充当前进展。", now, now);
                    added.Add(new Discussion { Id = (int)db.LastId, Mode = mode, Topic = topic,
                        Members = new List<Map> { member }, Brief = brief });
                }
                Finish(job, "done", "已发起状态对齐，等待成员确认分工。");
            });
            queuedDiscussions.AddRange(added);
            BeginNextDiscussion();
            // The last report normally releases the newcomers. Bound the wait
            // even if a participant is busy or its listener has disconnected.
            if (added.Any(s => s.Mode == "align_join" && queuedDiscussions.Contains(s)) &&
                added.Any(s => s.Mode == "align_share"))
                Task.Delay(wait).ContinueWith(_ => {
                    lock (sync)
                    {
                        if (closed || !queuedDiscussions.Any(s => s.Brief == brief)) return;
                        brief.WaitUntil = 0;
                        BeginNextDiscussion();
                    }
                });
        }

        bool WaitingForUpdates(Discussion session)
        {
            return session.Mode == "align_join" && Shared.Now < session.Brief.WaitUntil &&
                db.One(@"SELECT id FROM room_jobs WHERE category='discussion' AND source=?
                    AND mode='align_share' AND ended=0 LIMIT 1", session.Topic) != null;
        }

        string AlignmentPrompt(Discussion session)
        {
            string reader = session.Speaker.Text("reader");
            bool joining = session.Mode == "align_join";
            var kickoff = db.One("SELECT id,body FROM messages WHERE id=?", session.Topic);
            var data = DeliveryData(session);
            IncludeText(data, "room_assignment", AssignmentFor(reader));
            IncludeText(data, "confirmed_focus", ConfirmedFocus(session.Speaker));
            data["room_admin"] = kickoff;
            data["brief"] = session.Brief.Facts;
            if (joining) IncludeRows(data, "updates", session.Brief.Updates);
            return RoomProtocol + " · 入房对齐。" + WorkPrinciple +
                (joining ? "你刚加入。结合已收到的 updates 说清接手重点或缺少的依据，无需再问候。" :
                    "向新人补充已核实的进展、依赖或阻塞。") +
                "优先用户分工和原负责人。只承诺本人下一步。没有目标时先澄清，不虚构。brief 是摘要，confirmed 已确认，consensus 供参考。" +
                "仅交接，不执行任务、改看板或调用工具。两项均公开，勿含提及、链接、路径或私密内容。" +
                "只返回 JSON {\"update\":\"交接要点，120字内\",\"responsibility\":\"本人下一步的动宾短语，60字内\"}。\n" + Shared.Json(data);
        }

        void PublishAlignment(Discussion session, string body, Map result)
        {
            string reader = session.Speaker.Text("reader");
            var job = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0", session.Id);
            if (job == null) return;
            if (!CurrentMember(session.Speaker))
            {
                Finish(job, "cancelled", "成员对话已变更，未写入分工。");
                return;
            }
            Map reply;
            try { reply = StructuredReply(body); }
            catch (InvalidOperationException) { reply = new Map(); }
            string update = Introduction.PublicLine(reply, "update", 240);
            string focus = Introduction.Duty(reply);
            if (update == "" || focus == "")
            {
                MemberActivity(reader, "idle");
                Finish(job, "failed", "没有收到有效的进展和职责确认，原有分工保持不变。");
                return;
            }
            Map item = null;
            Action publish = () => {
                item = Update("post", new Map { { "kind", "msg" }, { "reply_to", session.Topic },
                    { "body", update + "\n\n接下来我负责" + focus + "。" } }, reader, false, true);
                db.Query(@"INSERT OR REPLACE INTO room_responsibilities(reader,fingerprint,topic,message_id,focus)
                    SELECT ?,?,?,?,? WHERE NOT EXISTS(SELECT 1 FROM room_responsibilities WHERE reader=? AND topic>?)",
                    reader, session.Speaker["fingerprint"], session.Topic, item["id"], focus, reader, session.Topic);
                db.Query("UPDATE agents SET last_seen=? WHERE name=?", Shared.Now, reader);
            };
            // MCP discussion.reply already owns the outer transaction.
            if (result == null) Atomic(publish);
            else publish();
            if (session.Mode == "align_share")
                session.Brief.Updates.Add(new Map { { "id", item["id"] }, { "name", names.Display(reader) },
                    { "update", update }, { "responsibility", focus } });
            if (result != null) result["item"] = item;
            MemberActivity(reader, "idle");
            CompleteDelivery(session, "已完成状态对齐并确认分工。");
            revision++;
        }
    }
}
