using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        List<Map> ContributionNotes(int task, int limit)
        {
            var notes = db.Query(@"SELECT reader,substr(note,1,200) AS note,message_id FROM room_task_progress
                WHERE task_id=? AND state='contribution' ORDER BY id DESC LIMIT ?", task, limit);
            foreach (var note in notes) note["reader"] = names.Display(note.Text("reader"));
            return notes;
        }

        void MemoryReceipt(Discussion session, int message, int id, string op, string outcome, string detail)
        {
            db.Query(@"INSERT INTO room_task_feedback(message_id,channel,decision_id,action,outcome,detail,version)
                VALUES(?,?,nullif(?,0),?,?,?,(SELECT version FROM room_decision_meta WHERE decision_id=?))",
                message, TaskContact(session.Speaker), id, op, outcome, detail, outcome == "applied" ? id : 0);
        }

        void LoadPersonalRecords(Discussion session)
        {
            string reader = session.Speaker.Text("reader");
            session.MyRecords = db.Query(@"SELECT d.id,substr(d.title,1,100) AS title,m.version,m.group_name,m.status,
                CASE WHEN m.task_id=?3 AND m.task_id>0 THEN substr(d.body,1,480) END AS body,
                CASE WHEN m.task_id=?3 AND m.task_id>0 THEN length(d.body)>480 ELSE 1 END AS truncated
                FROM decisions d JOIN room_decision_meta m ON m.decision_id=d.id
                WHERE d.agent=?1 AND ((m.personal_key=?2 AND m.status='personal') OR (m.personal_key='' AND m.status='proposed'))
                ORDER BY (m.task_id=?3 AND m.task_id>0) DESC,m.changed_at DESC LIMIT 6",
                reader, BoardKey(reader), session.ContextTask);
        }

        void CollaborateOnCards(Discussion session, Map report, int message)
        {
            string reader = session.Speaker.Text("reader");
            foreach (var input in report.Rows("contributions").Take(6))
            {
                int id = input.Number("id");
                var shown = session.OpenTasks.FirstOrDefault(t => t.Number("id") == id && t.Text("visibility") == "shared");
                if (shown == null || input.ContainsKey("version") && input.Number("version") != shown.Number("version") ||
                    BoardText(input, "note", 320) == "")
                {
                    CardReceipt(session, message, id, "contribute", "rejected", "请核对共享任务和补充内容");
                    continue;
                }
                try
                {
                    Contribute(new Map { { "id", id }, { "version", shown["version"] }, { "note", input["note"] } }, reader, message);
                    CardReceipt(session, message, id, "contribute", "applied", "已追加协作记录");
                }
                catch (InvalidOperationException error)
                { CardReceipt(session, message, id, "contribute", "rejected", error.Message); }
            }
            foreach (var edit in report.Rows("revisions").Take(4))
            {
                int id = edit.Number("id");
                var shown = session.MyRecords.FirstOrDefault(d => d.Number("id") == id);
                if (shown == null || edit.ContainsKey("version") && edit.Number("version") != shown.Number("version") ||
                    !edit.Flag("archive") && (shown.Number("truncated") != 0 || BoardText(edit, "body", 800) == "") ||
                    edit.ContainsKey("title") && BoardText(edit, "title", 160) == "")
                {
                    MemoryReceipt(session, message, id, "revise", "rejected", "请核对本人记录的版本和完整原文");
                    continue;
                }
                try
                {
                    edit["version"] = shown["version"];
                    ReviseDecision(edit, reader, message);
                    MemoryReceipt(session, message, id, "revise", "applied", edit.Flag("archive") ? "已归档记录" : "已修订记录");
                }
                catch (InvalidOperationException error)
                { MemoryReceipt(session, message, id, "revise", "rejected", error.Message); }
            }
        }

        const int MaxCardReads = 6;
        void RequestCards(Discussion session, Map request)
        {
            var wanted = request.Rows("lookup").ToArray();
            if (wanted.Length < 1 || wanted.Length > 3 || session.Lookups.Count + wanted.Length > MaxCardReads)
                throw new ArgumentException("一次补读 1–3 张卡，每项工作最多 6 张。");
            var keys = new HashSet<string>();
            foreach (var item in wanted)
            {
                string kind = item.Text("type");
                int id = item.Number("id");
                string key = kind + "/" + id;
                if ((kind != "task" && kind != "decision") || id <= 0 || session.Lookups.Contains(key) || !keys.Add(key))
                    throw new ArgumentException("请指定确实缺失的任务或决策，不重复补读。");
            }
            foreach (var key in keys) session.Lookups.Add(key);
            foreach (var item in wanted)
                session.Incoming.Add(new Map { { "card", item.Text("type") }, { "id", item.Number("id") } });
            session.Yielding = true;
        }

        // Snapshot requested records when the continuation is actually
        // delivered. A missing or inaccessible ID never expands its scope.
        void ReadRequestedCards(Discussion session)
        {
            string reader = session.Speaker.Text("reader"), access = BoardKey(reader);
            foreach (var item in session.Received.Where(i => i.ContainsKey("card")))
            {
                int id = item.Number("id");
                if (item.Text("card") == "task")
                {
                    var task = db.One(TaskColumns + @"WHERE t.id=? AND (v.personal_key='' OR v.personal_key=?)", id, access);
                    if (task == null) { item["state"] = "unavailable"; continue; }
                    bool free = task.Text("state") != "done" && task.Number("dispatch_active") == 0 && task.Number("result_id") == 0;
                    task["claimable"] = free && task.Text("owner") == "" && task.Text("visibility") == "shared";
                    task["can_update"] = free && Paths.Same(task.Text("owner"), reader);
                    task["owner"] = names.Display(task.Text("owner"));
                    task["contributions"] = ContributionNotes(id, 4);
                    task["last_progress"] = db.One(@"SELECT state,note,message_id FROM room_task_progress
                        WHERE task_id=? AND state<>'contribution' ORDER BY id DESC LIMIT 1", id);
                    session.OpenTasks.RemoveAll(t => t.Number("id") == id);
                    session.OpenTasks.Insert(0, task);
                }
                else
                {
                    var decision = db.One(DecisionColumns + @"WHERE d.id=? AND (m.personal_key='' OR m.personal_key=?)", id, access);
                    if (decision == null) { item["state"] = "unavailable"; continue; }
                    if (Paths.Same(decision.Text("agent"), reader) &&
                        (decision.Text("status") == "personal" || decision.Text("status") == "proposed"))
                    {
                        session.MyRecords.RemoveAll(d => d.Number("id") == id);
                        session.MyRecords.Insert(0, decision);
                    }
                    else item["record"] = decision;
                    if (decision.Text("status") == "proposed" || decision.Text("status") == "consensus")
                    {
                        session.Candidates.RemoveAll(d => d.Number("id") == id);
                        session.Candidates.Add(decision);
                    }
                }
                item["state"] = "available";
            }
        }

        static string BoardGuidance(Discussion session)
        {
            string text = "按需更新原卡。新增待办用 todos 数组(title,desc)，长期结论用 decisions 数组(title,body 含条件和依据，≤600字)。" +
                "可加 group_name。默认共享，个人卡用 visibility=personal，勿公开。";
            if (session.DecisionUpdates.Count > 0 || session.Candidates.Count > 0)
                text += "confirmed 为用户确认，consensus 为成员共识供参考，proposed 待核对。";
            if (session.Candidates.Count > 0)
                text += "核对全文后可对 candidates 表态，用 votes 数组(id,position 取 support 或 oppose)。";
            if (session.OpenTasks.Any(t => t.Flag("claimable")))
                text += "已明确分工才用 claims 数组认领 claimable 的任务编号，认领不启动任务。";
            if (session.OpenTasks.Any(t => t.Flag("can_update")))
                text += "本人 can_update 的卡用 updates 数组（id,state,note），state 取 doing 或 blocked，个人卡还可用 done。";
            if (session.OpenTasks.Any(t => t.Text("visibility") == "shared" && !Paths.Same(t.Text("owner"), session.Speaker.Text("reader"))))
                text += "共享任务的协作者用 contributions 数组（id,note）追加进展，勿改负责人状态。";
            if (session.MyRecords.Count > 0)
                text += "my_records 为本人记录，补读全文后用 revisions 数组（id,body 或 archive=true）修订或归档。";
            return text;
        }
    }
}
