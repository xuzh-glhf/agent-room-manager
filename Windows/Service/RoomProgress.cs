using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        void InitializeProgress()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_task_progress (
                id INTEGER PRIMARY KEY,task_id INTEGER NOT NULL,job_id INTEGER,reader TEXT NOT NULL,
                state TEXT NOT NULL,note TEXT NOT NULL,message_id INTEGER,created_at INTEGER NOT NULL)");
            db.Query("CREATE INDEX IF NOT EXISTS room_card_progress ON room_task_progress(task_id,id)");
            db.Query("CREATE INDEX IF NOT EXISTS room_progress_source ON room_task_progress(message_id)");
        }

        void TaskDetails(List<Map> tasks)
        {
            const string visible = @"(SELECT id FROM tasks ORDER BY (state='done'),updated_at DESC,id DESC LIMIT 200)";
            var updates = db.Query(@"SELECT p.* FROM room_task_progress p WHERE p.task_id IN " + visible + @"
                AND p.id IN (SELECT id FROM room_task_progress WHERE task_id=p.task_id ORDER BY id DESC LIMIT 12)
                ORDER BY p.id DESC").ToLookup(r => r.Number("task_id"));
            var deliveries = db.Query(@"SELECT e.task_id,e.decision_id AS id,e.version,e.status,e.reader,e.seen_at,
                e.title,e.reason,e.job_id,e.topic,m.version AS current_version,m.status AS current_status
                FROM room_decision_delivery e JOIN room_decision_meta m ON m.decision_id=e.decision_id
                JOIN room_dispatches d ON e.job_id=d.job_id AND e.task_id=d.task_id
                WHERE e.task_id IN " + visible + " ORDER BY e.rowid").ToLookup(r => r.Number("task_id"));
            var linked = db.Query(@"SELECT l.task_id,d.id,d.title,m.version,m.status FROM room_decision_links l
                JOIN decisions d ON d.id=l.decision_id JOIN room_decision_meta m ON m.decision_id=d.id
                WHERE l.task_id IN " + visible).ToLookup(r => r.Number("task_id"));
            foreach (var card in tasks)
            {
                int id = card.Number("id");
                var log = updates[id].ToList();
                var sent = deliveries[id].ToList();
                foreach (var row in log.Concat(sent)) row["reader"] = names.Display(row.Text("reader"));
                card["progress"] = log;
                card["decision_receipts"] = sent;
                card["decisions"] = linked[id].ToList();
                Signal signal;
                if (card.Number("dispatch_active") > 0 && jobSignals.TryGetValue(card.Number("dispatch_id"), out signal)
                    && signal.Until > Shared.Now) card["activity"] = signal.State;
            }
        }

        void ProgressEntry(int id, int job, string reader, string state, string note, int message = 0)
        {
            db.Query(@"INSERT INTO room_task_progress(task_id,job_id,reader,state,note,message_id,created_at)
                VALUES(?,nullif(?,0),?,?,?,nullif(?,0),?)", id, job, reader, state, note, message, Shared.Now);
        }

        void InterruptedProgress(int job, string reason)
        {
            db.Query(@"INSERT INTO room_task_progress(task_id,job_id,reader,state,note,created_at)
                SELECT d.task_id,d.job_id,'RoomAdmin','blocked',?2,?3 FROM room_dispatches d
                JOIN room_jobs j ON j.id=d.job_id JOIN tasks t ON t.id=d.task_id
                WHERE (?1=0 AND j.ended=0 OR d.job_id=?1) AND d.result IS NULL AND t.state IN ('todo','doing')",
                job, Short(reason, 220), Shared.Now);
        }

        // A regular chat reply can continue only the answering member's
        // explicitly referenced, inactive card. Summaries never select a card.
        Map FollowUpTask(Discussion session, string text)
        {
            var refs = Regex.Matches(text, @"(?:任务|卡片|task)\s*[#＃第]?\s*([1-9][0-9]{0,8})(?!\d)",
                RegexOptions.IgnoreCase).Cast<Match>().Select(m => int.Parse(m.Groups[1].Value)).Distinct().ToArray();
            if (refs.Length > 1 || refs.Length == 0 && session.Parent == 0) return null;
            var choices = db.Query(TaskColumns + @" WHERE t.owner=?1 AND t.state<>'done' AND (j.id IS NULL OR j.ended=1)
                AND ((?2>0 AND t.id=?2) OR (?2=0 AND ?3>0 AND (d.source=?3 OR d.result=?3 OR EXISTS(
                SELECT 1 FROM room_task_progress p WHERE p.task_id=t.id AND p.message_id=?3)))) LIMIT 2",
                session.Speaker["reader"], refs.FirstOrDefault(), session.Parent);
            if (choices.Count != 1) return null;
            var card = choices[0];
            return new Map { { "id", card["id"] }, { "title", card["title"] }, { "version", card["version"] },
                { "state", card["state"] } };
        }

        void RetireDispatch(int id)
        {
            db.Query(@"INSERT INTO room_task_history(task_id,job_id,source,reader,result)
                SELECT task_id,job_id,source,reader,result FROM room_dispatches WHERE task_id=?", id);
            db.Query("DELETE FROM room_dispatches WHERE task_id=?", id);
        }

        bool BindReportedWork(Discussion session, Map progress)
        {
            int id = progress.Number("id");
            string reader = session.Speaker.Text("reader");
            if (id > 0)
            {
                if (session.FollowUp == null || id != session.FollowUp.Number("id")) return false;
                var card = db.One(TaskColumns + "WHERE t.id=?", id);
                if (card == null || card.Number("dispatch_active") != 0 || card.Text("state") == "done" ||
                    !Paths.Same(card.Text("owner"), reader) || card.Number("version") != session.FollowUp.Number("version"))
                    return false;
                if (card.Number("dispatch_id") != 0)
                {
                    RetireDispatch(id);
                    db.Query("UPDATE room_task_meta SET origin_id=coalesce(origin_id,?) WHERE task_id=?", card["message_id"], id);
                }
            }
            else
            {
                string title = BoardText(progress, "title", 120);
                if (title == "" || progress.ContainsKey("id") || session.FollowUp != null) return false;
                long now = Shared.Now;
                db.Query(@"INSERT INTO tasks(title,description,creator,owner,state,created_at,updated_at)
                    VALUES(?,'',?,?,'doing',?,?)", title, reader, reader, now, now);
                id = (int)db.LastId;
                if (session.Parent > 0)
                    db.Query("UPDATE room_task_meta SET origin_id=? WHERE task_id=?", session.Parent, id);
            }
            session.TaskId = BindTask(session, new Map(), id);
            db.Query("UPDATE room_decision_delivery SET task_id=? WHERE job_id=? AND reader=? AND task_id IS NULL",
                id, session.Id, reader);
            session.TaskVersion = CardVersion(id);
            return true;
        }

        int CardVersion(int id)
        {
            var row = db.One("SELECT version FROM room_task_meta WHERE task_id=?", id);
            return row == null ? 0 : row.Number("version");
        }

        void StartCard(Discussion session)
        {
            if (session.TaskId == 0 || session.TaskVersion != CardVersion(session.TaskId)) return;
            string reader = session.Speaker.Text("reader");
            var task = db.One(@"SELECT t.state FROM tasks t JOIN room_dispatches d ON t.id=d.task_id
                WHERE t.id=? AND d.job_id=? AND t.owner=? AND t.owner=d.reader", session.TaskId, session.Id, reader);
            if (task == null || task.Text("state") != "todo") return;
            db.Query("UPDATE tasks SET state='doing',updated_at=? WHERE id=?", Shared.Now, session.TaskId);
            ProgressEntry(session.TaskId, session.Id, reader, "doing", "已接收任务", session.Topic);
            session.TaskVersion = CardVersion(session.TaskId);
            revision++;
        }

        void WriteProgress(int id, int job, string reader, string state, string note, int message)
        {
            // Only a delivery can create a result. A blocker or progress
            // report remains visible without becoming an acceptance request.
            bool submitted = state == "submitted";
            db.Query("UPDATE tasks SET state=?,updated_at=? WHERE id=?",
                state == "blocked" ? "blocked" : "doing", Shared.Now, id);
            if (job != 0)
                db.Query(@"UPDATE room_dispatches SET result=nullif(?,0) WHERE task_id=? AND job_id=? AND reader=?",
                    submitted ? message : 0, id, job, reader);
            ProgressEntry(id, job, reader, state, note, message);
            revision++;
        }

        Map MemberProgress(Map req, string actor)
        {
            int id = req.Number("id");
            var card = db.One(TaskColumns + "WHERE t.id=?", id);
            if (card == null || !Paths.Same(card.Text("owner"), actor) || card.Text("state") == "done")
                throw new InvalidOperationException("仅负责人可以更新自己未完成的任务。");
            if (card.Number("version") != req.Number("version"))
                throw new InvalidOperationException("任务已变化，请先核对当前版本。");
            string state = req.Text("state"), note = Required(req, "note", 320);
            if (state != "doing" && state != "blocked")
                throw new ArgumentException("成员进度只能选 doing 或 blocked。交付请使用当前任务的最终回复。");
            if (card.Number("result_id") > 0)
                throw new InvalidOperationException("已提交结果，请等待验收或再次派发。");
            int job = card.Number("dispatch_id");
            Discussion session = null;
            if (card.Number("dispatch_active") > 0 && (card.Text("dispatch_stage") != "talk_read" ||
                !activeDiscussions.TryGetValue(job, out session) || session.TaskId != id ||
                !Paths.Same(session.Speaker.Text("reader"), actor) || !CurrentMember(session.Speaker)))
                throw new InvalidOperationException("该派发尚未由当前会话接收。");
            WriteProgress(id, job, actor, state, note, 0);
            if (session != null) session.TaskVersion = CardVersion(id);
            return db.One(TaskColumns + "WHERE t.id=?", id);
        }

        void ReportWork(Discussion session, Map report, int message)
        {
            if (!session.Direct || session.Alignment || session.Synchronizing) return;
            var progress = report.Child("progress");
            string reader = session.Speaker.Text("reader"), state = progress.Text("state");
            string note = BoardText(progress, "note", 320);
            bool final = message != 0;
            bool valid = (state == "doing" || state == "blocked" || final && state == "submitted") &&
                note != "交付物和仍需核对的范围";
            if (session.TaskId == 0)
            {
                if (!valid || note == "" || !BindReportedWork(session, progress)) return;
            }
            int id = session.TaskId;
            var card = db.One(TaskColumns + "WHERE t.id=? AND d.job_id=? AND d.reader=? AND t.owner=? AND j.ended=0",
                id, session.Id, reader, reader);
            if (card == null || card.Text("state") == "done") return;
            if (card.Number("version") != session.TaskVersion)
            {
                // Preserve a user's intervening status change. The reply is
                // still reachable from the original instruction in the room.
                if (final)
                {
                    ProgressEntry(id, session.Id, reader, "reply", "已回复，保留手动更新的状态", message);
                    db.Query("UPDATE tasks SET updated_at=? WHERE id=?", Shared.Now, id);
                }
                return;
            }
            if (progress.ContainsKey("id") && progress.Number("id") != id) valid = false;
            if (!valid)
            {
                if (!final) return;
                state = card.Text("state") == "blocked" ? "blocked" : "reply";
                note = "已回复，未明确提交交付物";
            }
            if (note == "") note = state == "submitted" ? "已提交结果" :
                state == "blocked" ? "遇到阻碍，请查看回复" : "正在处理";
            WriteProgress(id, session.Id, reader, state, note, message);
            session.TaskVersion = CardVersion(id);
        }
    }
}
