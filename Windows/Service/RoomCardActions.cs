using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Automatic conversations share a project, not an MCP identity.
        // Capture the exact set and versions shown to this one speaker. Never
        // look up an arbitrary ID from a reply as a substitute for that set.
        void PrepareCardActions(Discussion session)
        {
            string reader = session.Speaker.Text("reader");
            session.CardActionsAllowed = true;
            LoadPersonalRecords(session);
            var rows = db.Query(@"SELECT t.id,substr(t.title,1,80) AS title,t.state,t.owner,v.version,v.group_name,
                    CASE WHEN v.personal_key='' THEN 'shared' ELSE 'personal' END AS visibility,
                    CASE WHEN j.ended=0 OR d.result IS NOT NULL THEN 1 ELSE 0 END AS locked
                FROM tasks t JOIN room_task_meta v ON v.task_id=t.id
                LEFT JOIN room_dispatches d ON d.task_id=t.id LEFT JOIN room_jobs j ON j.id=d.job_id
                WHERE t.state<>'done' AND (v.personal_key='' OR v.personal_key=?3) ORDER BY
                    (t.id=?4) DESC,coalesce(v.origin_id=?1,0) DESC,coalesce(t.owner=?2,0) DESC,t.updated_at DESC,t.id DESC LIMIT 25",
                session.Topic, reader, BoardKey(reader), session.ContextTask);
            session.MoreOpenTasks = rows.Count > 24;
            session.OpenTasks = rows.Take(24).ToList();
            foreach (var item in session.OpenTasks)
            {
                string owner = item.Text("owner");
                bool editable = session.CardActionsAllowed && item.Number("locked") == 0;
                item["claimable"] = editable && owner.Length == 0 && item.Text("visibility") == "shared";
                if (item.Number("id") == session.ContextTask || Paths.Same(owner, reader))
                    item["contributions"] = ContributionNotes(item.Number("id"), 3);
                item["can_update"] = editable && Paths.Same(owner, reader);
                item["owner"] = names.Display(owner);
                item.Remove("locked");
            }
        }

        void InitializeCardActions()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_task_feedback (
                id INTEGER PRIMARY KEY,message_id INTEGER NOT NULL,channel TEXT NOT NULL,task_id INTEGER,
                action TEXT NOT NULL,outcome TEXT NOT NULL,detail TEXT NOT NULL,version INTEGER)");
            if (!db.Query("PRAGMA table_info(room_task_feedback)").Any(c => c.Text("name") == "decision_id"))
                db.Query("ALTER TABLE room_task_feedback ADD COLUMN decision_id INTEGER");
            db.Query("CREATE INDEX IF NOT EXISTS room_feedback_message ON room_task_feedback(message_id,id)");
            db.Query("CREATE INDEX IF NOT EXISTS room_feedback_channel ON room_task_feedback(channel,message_id)");
        }

        const string CardFeedback = "SELECT message_id,task_id,decision_id,action,outcome,detail,version FROM room_task_feedback ";

        // Only advance after the client acknowledges the prompt. A daemon
        // restart may replay one set of receipts, never the operations.
        readonly Dictionary<string, int> feedbackSeen = new Dictionary<string, int>();

        List<Map> PreviousCardActions(Discussion session)
        {
            string channel = TaskContact(session.Speaker);
            int seen;
            feedbackSeen.TryGetValue(channel, out seen);
            var rows = db.Query(CardFeedback + @"WHERE channel=?1 AND message_id=(
                SELECT max(message_id) FROM room_task_feedback WHERE channel=?1 AND message_id>?2) ORDER BY id LIMIT 26",
                channel, seen);
            session.FeedbackMessage = rows.Count == 0 ? 0 : rows[0].Number("message_id");
            return rows;
        }

        void AttachCardFeedback(List<Map> messages)
        {
            if (messages.Count == 0) return;
            var receipts = db.Query(CardFeedback + "WHERE message_id IN (" +
                string.Join(",", messages.Select(m => "?")) + ") ORDER BY id",
                messages.Select(m => m["id"]).ToArray()).ToLookup(row => row.Number("message_id"));
            foreach (var message in messages)
            {
                var rows = receipts[message.Number("id")].ToList();
                // Some earlier clients showed a stale handoff marker as
                // ordinary prose. Only adjust board presentation for confirmed
                // native replies. Never import or replay archived operations.
                string body = message.Text("body");
                if (rows.Count == 0 && message.Text("agent") != "web" && body.Contains("\"transfer\""))
                {
                    int start = ReportStart(body);
                    if (start >= 0 && body.Substring(start).Contains("\"transfer\"") &&
                        db.One(@"SELECT 1 FROM room_jobs WHERE category='discussion' AND answer_id=? AND note=?
                            AND NOT EXISTS (SELECT 1 FROM room_file_steps WHERE message=answer_id) LIMIT 1",
                            message["id"], message["agent"]) != null)
                    {
                        string visible = body.Substring(0, start).TrimEnd();
                        message["body"] = visible.Length == 0 || visible == "[[room:pass]]" ? "旧版文件交接未登记。" : visible;
                        rows.Add(new Map { { "message_id", message["id"] }, { "action", "transfer" },
                            { "outcome", "rejected" }, { "detail", "旧版交接未登记。双方按用户授权约定后可直接使用 SFTP，无需申请编号。" } });
                    }
                }
                if (rows.Count > 0) message["task_feedback"] = rows;
            }
        }

        void CardReceipt(Discussion session, int message, int id, string action, string outcome, string detail)
        {
            db.Query(@"INSERT INTO room_task_feedback(message_id,channel,task_id,action,outcome,detail,version)
                VALUES(?,?,nullif(?,0),?,?,?,nullif(?,0))", message, TaskContact(session.Speaker),
                id, action, outcome, detail, outcome == "rejected" || id <= 0 ? 0 : CardVersion(id));
        }

        // A conflict on one card is a per-item result, not a reason to lose
        // the member's public reply or changes to other independent cards.
        void ApplyCardAction(Discussion session, int message, Map input, bool claim, Dictionary<int, int> claimed)
        {
            string reader = session.Speaker.Text("reader");
            string action = claim ? "claim" : "update";
            int id = input.Number("id");
            var shown = session.OpenTasks.FirstOrDefault(t => t.Number("id") == id);
            Action<string> reject = reason => CardReceipt(session, message, Math.Max(0, id), action, "rejected", reason);
            if (!session.CardActionsAllowed || shown == null) { reject("不在本轮可操作的任务中"); return; }
            if (input.Keys.Any(k => k != "id" && k != "version" && k != "note" && (claim || k != "state")))
            { reject("仅可操作本人任务，请勿指定其他成员或改写卡片"); return; }
            string note = BoardText(input, "note", 320);
            if (input.ContainsKey("note") && note.Length == 0)
            { reject("说明不能为空或超过 320 字"); return; }
            var card = db.One(TaskColumns + "WHERE t.id=?", id);
            if (card == null || card.Text("state") == "done") { reject("任务已关闭或不存在"); return; }
            string owner = card.Text("owner");
            if (claim && Paths.Same(owner, reader))
            {
                CardReceipt(session, message, id, action, "unchanged", "已由本人认领");
                return;
            }
            if (owner.Length != 0 && !Paths.Same(owner, reader)) { reject("已有负责人 " + names.Display(owner) + "，当前版本 v" + card.Number("version")); return; }
            if (card.Number("dispatch_active") != 0 || card.Number("result_id") > 0)
            { reject("已有派发在执行或等待验收"); return; }
            int expected;
            if (!claimed.TryGetValue(id, out expected)) expected = shown.Number("version");
            if ((input.ContainsKey("version") && input.Number("version") != shown.Number("version")) ||
                card.Number("version") != expected)
            { reject("任务已更新至 v" + card.Number("version") + "，状态 " + card.Text("state") + "，请按编号补读"); return; }
            if (claim)
            {
                if (!shown.Flag("claimable") || owner.Length > 0) { reject("本轮不可认领"); return; }
                // Reserving a card during planning neither dispatches it nor
                // changes a pending plan or a blocker into running work.
                db.Query("UPDATE tasks SET owner=?,updated_at=? WHERE id=?", reader, Shared.Now, id);
                ProgressEntry(id, 0, reader, "claimed", note.Length > 0 ? note : "已认领，未启动工作", message);
                claimed[id] = CardVersion(id);
                CardReceipt(session, message, id, action, "applied", "已认领");
                return;
            }
            if ((!shown.Flag("can_update") && !claimed.ContainsKey(id)) || !Paths.Same(owner, reader))
            { reject("仅可更新本人已认领的任务"); return; }
            string state = input.Text("state");
            if (state == "done" && shown.Text("visibility") == "personal")
            {
                db.Query("UPDATE tasks SET state='done',updated_at=? WHERE id=?", Shared.Now, id);
                ProgressEntry(id, 0, reader, "done", note != "" ? note : "已完成个人任务", message);
                CardReceipt(session, message, id, action, "applied", "已完成个人任务");
                return;
            }
            if (note == "" || (state != "doing" && state != "blocked"))
            { reject("更新需要 doing 或 blocked 和简短进度说明"); return; }
            WriteProgress(id, 0, reader, state, note, message);
            CardReceipt(session, message, id, action, "applied", state == "blocked" ? "已记录阻碍" : "已更新进度");
        }

        void CardActionList(Discussion session, int message, Map report, bool claim, Dictionary<int, int> claimed)
        {
            string field = claim ? "claims" : "updates", action = claim ? "claim" : "update";
            if (!report.ContainsKey(field)) return;
            var rows = report[field] as IList;
            if (rows == null || rows.Count > 12)
            {
                CardReceipt(session, message, 0, action, "rejected", "请按列表提交，每类最多 12 项");
                return;
            }
            var seen = new HashSet<int>();
            foreach (object raw in rows)
            {
                var input = raw as IDictionary<string, object>;
                var item = input != null ? new Map(input) : new Map { { "id", raw } };
                if (!seen.Add(item.Number("id"))) continue;
                ApplyCardAction(session, message, item, claim, claimed);
            }
        }

        void RecordTaskReport(Discussion session, Map report, int message, bool interim = false)
        {
            CollaborateOnCards(session, report, message);
            var claimed = new Dictionary<int, int>();
            CardActionList(session, message, report, true, claimed);
            CardActionList(session, message, report, false, claimed);
            if (session.Peer) return;
            var progress = report.Child("progress");
            int id = progress.Number("id");
            if (session.TaskId == 0 && id > 0 &&
                (!session.Direct || session.FollowUp == null || session.FollowUp.Number("id") != id))
            {
                // Older agents may put an existing card number on progress.
                // This can only update an owned card; it cannot claim via text.
                if (!report.Rows("updates").Any(m => m.Number("id") == id))
                    ApplyCardAction(session, message, progress, false, claimed);
                return;
            }
            if (session.TaskId == 0 && id == 0 && (report.ContainsKey("claims") || report.ContainsKey("updates")))
            {
                if (progress.Count > 0)
                    CardReceipt(session, message, 0, "update", "rejected", "请按编号更新原卡，未另建任务");
                return;
            }
            if (!interim) ReportWork(session, report, message);
            else if (progress.Count > 0 && progress.Text("state") != "submitted")
                ReportWork(session, report, 0);
        }
    }
}
