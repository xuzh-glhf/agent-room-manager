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
            session.MyRecords = db.Query(@"SELECT d.id,substr(d.title,1,100) AS title,substr(d.body,1,480) AS body,
                length(d.body)>480 AS truncated,m.version,m.group_name,m.status
                FROM decisions d JOIN room_decision_meta m ON m.decision_id=d.id
                WHERE d.agent=? AND ((m.personal_key=? AND m.status='personal') OR (m.personal_key='' AND m.status='proposed'))
                ORDER BY (m.task_id=? AND m.task_id>0) DESC,m.changed_at DESC LIMIT 6",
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

        void RequestCards(Discussion session, Map request)
        {
            var wanted = request.Rows("lookup").ToArray();
            if (wanted.Length < 1 || wanted.Length > 3 || session.Lookups.Count + wanted.Length > 6)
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

        const string BoardGuidance =
            "任务板和决策板供你持续维护。todos、decisions 每项可填 visibility=personal（仅本人会话和用户查看）或 shared（默认），可填 group_name 主题分组，最多40字。" +
            "个人卡适合自己的后续步骤、经验和交接提醒。个人内容只放在标记里，正文和问题公开，不能引用他人的个人卡。" +
            "缺少已知编号的卡片或只收到节选时，可单独提交 {\"lookup\":[{\"type\":\"task或decision\",\"id\":编号}]} 续接补读。每次至多3张，勿枚举。"+
            "优先维护已有卡，个人任务可用 updates 标 done。my_records 是你的个人决策和未采纳提案，用 revisions=[{\"id\":编号,\"body\":\"新内容\"}] 修订，或用 archive=true 归档。" +
            "共享工作先对齐范围。一个人主责，协作者用 contributions=[{\"id\":编号,\"note\":\"本人负责的部分、进展或阻碍\"}] 追加记录，勿改同伴主责状态。" +
            "版本冲突时按新分工协调，勿重复覆盖。看板记录不触发派发，公共动作须在已有任务权限内。";
    }
}
