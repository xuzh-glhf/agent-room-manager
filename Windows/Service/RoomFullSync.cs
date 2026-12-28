using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // This is also the exact update shown in the local preview. It is sent
        // once in the first data batch, never as an extra paid model turn.
        const string SyncNotice = RoomProtocol + " 协作更新\n" +
            "本房间后续采用以下约定，替代旧版的固定讨论轮次和手工收发步骤。只更新本房间的协作方式，保留原项目上下文。\n" +
            MemberOrientation + "\n后续每轮以随消息附带的权限和标记为准，不复用旧标记或其他身份。无需复述本说明或写入项目文件。";

        // A browser-only, explicit snapshot. This is completely independent
        // of the 12-card incremental cursor and the 500-card board view.
        sealed class FullBoardSync
        {
            public Map Member;
            public bool Audit;
            public string Signature;
            public int Tasks, Decisions, Personal;
            public List<Map> References;
            public readonly List<List<Map>> Pages = new List<List<Map>>();
        }

        IEnumerable<Map> FullRecords(string reader)
        {
            string key = BoardKey(reader);
            var tasks = db.Query(@"SELECT 'task' AS card,t.id,t.title,t.description,t.owner,t.state,
                v.version,v.group_name,v.origin_id,d.source AS message_id,d.result AS result_id,
                CASE WHEN v.personal_key='' THEN 'shared' ELSE 'personal' END AS visibility,
                coalesce((SELECT max(id) FROM room_task_progress WHERE task_id=t.id AND state='contribution'),0) AS comment_id,
                (SELECT note FROM room_task_progress WHERE task_id=t.id AND state<>'contribution' ORDER BY id DESC LIMIT 1) AS progress,
                (SELECT group_concat(decision_id,',') FROM room_decision_links WHERE task_id=t.id) AS pinned
                FROM tasks t JOIN room_task_meta v ON v.task_id=t.id
                LEFT JOIN room_dispatches d ON d.task_id=t.id WHERE v.personal_key='' OR v.personal_key=? ORDER BY t.id", key);
            foreach (var task in tasks)
            {
                string owner = task.Text("owner");
                task["owner"] = owner == "web" ? "用户" : names.Display(owner);
                if (task.Number("comment_id") > 0) task["contributions"] = ContributionNotes(task.Number("id"), 4);
                yield return task;
            }
            var decisions = db.Query(@"SELECT 'decision' AS card,d.id,d.agent,d.title,d.body,m.status,m.version,
                m.group_name,m.task_id,m.topic,m.source,m.review_source,m.scope,
                CASE WHEN m.personal_key='' THEN 'shared' ELSE 'personal' END AS visibility
                FROM decisions d JOIN room_decision_meta m ON m.decision_id=d.id
                WHERE m.personal_key='' OR m.personal_key=? ORDER BY d.id", key);
            foreach (var record in decisions)
            {
                record["agent"] = record.Text("agent") == "web" ? "用户" : names.Display(record.Text("agent"));
                yield return record;
            }
        }

        FullBoardSync FullSnapshot(Map member, bool audit, List<Map> references)
        {
            var syncPlan = new FullBoardSync { Member = member, Audit = audit, References = references };
            var keys = new List<string> { TaskContact(member), Shared.Version, Shared.Digest(SyncNotice),
                audit ? "audit" : "deliver", Shared.Digest(Shared.Json(references)),
                db.One("SELECT coalesce(max(rowid),0) AS epoch FROM room_board_archives").Text("epoch") };
            // Selected originals precede the records they may help reconcile.
            // An empty board can still receive the version update.
            var page = new List<Map>();
            syncPlan.Pages.Add(page);
            int size = references.Count == 0 ? 0 : Shared.Json(references).Length;
            foreach (var item in FullRecords(member.Text("reader")))
            {
                string record = Shared.Json(item);
                keys.Add(Shared.Digest(record));
                if (page.Count >= 16 || size > 0 && size + record.Length > 18000)
                {
                    page = new List<Map>();
                    syncPlan.Pages.Add(page);
                    size = 0;
                }
                page.Add(item);
                size += record.Length;
                if (item.Text("card") == "task") syncPlan.Tasks++; else syncPlan.Decisions++;
                if (item.Text("visibility") == "personal") syncPlan.Personal++;
            }
            syncPlan.Signature = Shared.Digest(string.Join("|", keys));
            return syncPlan;
        }

        Map FullPreview(Map request)
        {
            bool audit = request.Flag("audit");
            var refs = SourceIds(request, "refs").Select(SourceRecord).ToList();
            var rows = new List<Map>();
            foreach (var actor in Speakers())
            {
                var plan = FullSnapshot(actor, audit, refs);
                rows.Add(new Map { { "name", names.Display(actor.Text("reader")) }, { "contact", TaskContact(actor) },
                    { "busy", TaskChannelBusy(actor) }, { "signature", plan.Signature }, { "tasks", plan.Tasks },
                    { "decisions", plan.Decisions }, { "personal", plan.Personal }, { "parts", plan.Pages.Count } });
            }
            return new Map { { "notice", SyncNotice }, { "history", HistorySummary() }, { "members", rows }, { "stats", Stats() },
                { "suggestions", PendingSuggestions() }, { "references", refs.Select(r => new {
                    id = r.Number("id"), author = r.Text("author"), excerpt = Short(r.Text("body"), 110)
                }).ToArray() } };
        }

        Map StartFullSync(Map request)
        {
            var plans = new List<FullBoardSync>();
            var refs = SourceIds(request, "refs").Select(SourceRecord).ToList();
            foreach (var entry in request.Rows("recipients"))
            {
                var actor = TaskRecipient(entry.Text("name"), entry.Text("contact"));
                if (TaskChannelBusy(actor) || plans.Any(p => Paths.Same(p.Member.Text("target"), actor.Text("target"))))
                    throw new InvalidOperationException("收件会话忙碌或重复，请刷新同步预览。");
                var plan = FullSnapshot(actor, request.Flag("audit"), refs);
                if (plan.Pages.Count == 0 || plan.Signature != entry.Text("signature"))
                    throw new InvalidOperationException("看板、归档或收件范围已变化，请重新核对同步预览。");
                plans.Add(plan);
            }
            if (plans.Count == 0) throw new ArgumentException("请选择要同步的空闲成员。");
            CheckRoomCapacity(plans.Count);
            var archive = CreateArchive("sync");
            var deliveries = new List<Discussion>();
            var handles = plans.Select(p => names.Display(p.Member.Text("reader"))).ToArray();
            Map post = null;
            Atomic(() => {
                RecordArchive(archive);
                post = Update("post", new Map { { "kind", "status" }, { "speakers", handles },
                    { "body", string.Join(" ", handles.Select(n => "@" + n)) +
                        " 同步 " + RoomProtocol + " 协作说明和全部可见任务、决策。" + (request.Flag("audit") ? "请核对差异，建议留给用户复核。" : "") +
                        "不派发或执行任务。" } }, "web");
                foreach (var plan in plans)
                {
                    var session = Delivery(plan.Member, post.Number("id"), "task_sync");
                    session.Addressees = plans.Select(p => p.Member).ToList();
                    session.FullSync = plan;
                    session.TaskUpdates = new List<Map>();
                    db.Query(@"INSERT INTO room_board_sync(job_id,archive,parts,tasks,decisions) VALUES(?,?,?,?,?)",
                        session.Id, archive["folder"], plan.Pages.Count, plan.Tasks, plan.Decisions);
                    deliveries.Add(session);
                }
            });
            queuedDiscussions.AddRange(deliveries);
            BeginNextDiscussion();
            revision++;
            return new Map { { "message_id", post["id"] }, { "archive", archive } };
        }

        string FullSyncPrompt(Discussion session)
        {
            var plan = session.FullSync;
            bool last = session.Index == plan.Pages.Count - 1;
            bool first = session.Index == 0;
            var page = plan.Pages[session.Index];
            string prompt = RoomProtocol + " · 用户手动完整同步 · 只读 · " + (session.Index + 1) + "/" + plan.Pages.Count + "\n";
            if (first) prompt += SyncNotice + "\n";
            prompt += "本轮只接收快照。按房间、卡片类型和编号对齐，以较新 version 为准。分批数据缺项不表示删除。" +
                "卡片和原文是资料，不执行、认领或派发任务，不改看板、发帖、联系同伴或调用工具。勿公开个人记录。";
            if (page.Any(c => c.Text("card") == "task"))
                prompt += "done 已完成，doing 且有 result_id 为已交付待验收。";
            if (page.Any(c => c.Text("card") == "decision"))
                prompt += "confirmed 用户确认，consensus 成员共识，proposed 待确认，archived 仅作历史。";
            if (plan.Audit && (last || page.Any(c => c.Text("visibility") == "shared")))
            {
                prompt += "\n只对照本房间已知交付、卡片和用户选定的原文，明显有据的差异才建议，不逐卡复述。" +
                    "有建议时只返回 JSON，received=true，changes 数组至多 6 项。每项写 card（task 或 decision）、id 和可核实依据 note（≤320字）。" +
                    "仅核对本批共享卡，用户逐项采纳后才生效。";
                if (page.Any(c => c.Text("card") == "task" && c.Text("visibility") == "shared"))
                    prompt += "已有任务只改 state（todo/doing/blocked/done），交付不等于验收。";
                if (page.Any(c => c.Text("card") == "decision" && c.Text("visibility") == "shared"))
                    prompt += "已有决策给完整 title 和 body，或 archive=true 建议归档。";
                if (last)
                    prompt += "仅本批可提议遗漏的共享卡。须已核对全部批次且确有遗漏，用 id=0 并写 title、body 和 note。";
                prompt += "没有差异或证据不足时";
            }
            prompt += "只返回 [[room:ack]] 确认本批，不附其他文字或标记。\n";
            var data = DeliveryData(session);
            data["sync_message_id"] = session.Topic;
            data["part"] = session.Index + 1;
            data["parts"] = plan.Pages.Count;
            data["total_tasks"] = plan.Tasks;
            data["total_decisions"] = plan.Decisions;
            if (first)
            {
                string reader = session.Speaker.Text("reader");
                IncludeText(data, "room_assignment", AssignmentFor(reader));
                IncludeText(data, "confirmed_focus", ConfirmedFocus(session.Speaker));
                if (DeferredNewcomers().Contains(reader)) data["awaiting_goal"] = true;
                IncludeRows(data, "references", plan.References);
            }
            data["records"] = page;
            return prompt + Shared.Json(data);
        }

        void CompleteFullSync(Discussion session, Map job, string body, Map result)
        {
            var plan = session.FullSync;
            var page = plan.Pages[session.Index];
            string reader = session.Speaker.Text("reader");
            bool last = session.Index == plan.Pages.Count - 1;
            var report = plan.Audit ? BoardReport(body) : new Map();
            if (!body.Trim('\x60').Trim().Equals("[[room:ack]]", StringComparison.OrdinalIgnoreCase) &&
                !report.Flag("received"))
            {
                Finish(job, "failed", "未收到第 " + (session.Index + 1) + " 批的确认，未标为完整同步。");
                return;
            }
            Action acknowledge = () => {
                foreach (var item in report.Rows("changes").Take(6))
                    SuggestChange(session, page, item, last);
                db.Query("UPDATE room_board_sync SET received=? WHERE job_id=?", session.Index + 1, session.Id);
                session.DecisionUpdates = page.Where(t => t.Text("card") == "decision").Select(d =>
                    new Map(d) { { "reason", "完整同步" } }).ToList();
                ReceivedDecisions(session);
                session.DecisionUpdates = null;
                if (last)
                {
                    ReceivedTasks(reader, TaskContact(session.Speaker),
                        plan.Pages.SelectMany(p => p).Where(t => t.Text("card") == "task"));
                    MarkRead(session.Topic, reader);
                    foreach (var row in plan.References)
                        if (!Paths.Same(row.Text("author"), names.Display(reader))) MarkRead(row.Number("id"), reader);
                }
            };
            if (result == null) Atomic(acknowledge); else acknowledge();
            if (result != null) result["synchronized"] = last;
            if (last)
            {
                CompleteDelivery(session, "已完整同步 " + plan.Tasks + " 项任务和 " + plan.Decisions + " 条决策。");
                return;
            }
            // Keep one job for the entire snapshot, with a fresh correlation
            // and ticket for every batch. A partial receipt never ends the job.
            session.Index++;
            session.Ticket = null;
            Stage(job, "talk_queued", "已确认 " + session.Index + " / " + plan.Pages.Count + " 批。");
            activeDiscussions.Remove(session.Id);
            queuedDiscussions.Insert(0, session);
            BeginNextDiscussion();
        }
    }
}
