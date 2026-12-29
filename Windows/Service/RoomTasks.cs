using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        void InitializeTaskBoard()
        {
            // Keep stable IDs for existing rooms. Each change has a version
            // independent of the wall clock (two writes can share a millisecond).
            db.Query(@"CREATE TABLE IF NOT EXISTS room_task_meta (
                task_id INTEGER PRIMARY KEY,version INTEGER NOT NULL DEFAULT 1,origin_id INTEGER)");
            if (!db.Query("PRAGMA table_info(room_task_meta)").Any(c => c.Text("name") == "decision_mode"))
                db.Query("ALTER TABLE room_task_meta ADD COLUMN decision_mode TEXT NOT NULL DEFAULT 'auto'");
            db.Query(@"INSERT OR IGNORE INTO room_task_meta(task_id) SELECT id FROM tasks");
            db.Query(@"CREATE TRIGGER IF NOT EXISTS room_task_created AFTER INSERT ON tasks
                BEGIN INSERT INTO room_task_meta(task_id) VALUES(NEW.id); END");
            db.Query(@"CREATE TRIGGER IF NOT EXISTS room_task_changed AFTER UPDATE ON tasks
                BEGIN UPDATE room_task_meta SET version=version+1 WHERE task_id=NEW.id; END");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_task_history (
                task_id INTEGER NOT NULL,job_id INTEGER PRIMARY KEY,source INTEGER NOT NULL,
                reader TEXT NOT NULL,result INTEGER)");
            db.Query("CREATE INDEX IF NOT EXISTS room_task_past ON room_task_history(task_id,job_id)");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_task_seen (
                reader TEXT COLLATE NOCASE NOT NULL,channel TEXT NOT NULL,task_id INTEGER NOT NULL,
                version INTEGER NOT NULL,seen_at INTEGER NOT NULL,PRIMARY KEY(reader,channel,task_id))");
        }

        const string TaskColumns = @"SELECT t.*,v.version,v.origin_id,v.decision_mode,v.group_name,
                CASE WHEN v.personal_key='' THEN 'shared' ELSE 'personal' END AS visibility,d.source AS message_id,d.result AS result_id,
            d.job_id AS dispatch_id,j.stage AS dispatch_stage,CASE WHEN j.ended=0 THEN 1 ELSE 0 END AS dispatch_active,
            CASE WHEN d.result IS NULL AND j.stage IN ('failed','cancelled') THEN j.detail END AS dispatch_error
            FROM tasks t JOIN room_task_meta v ON v.task_id=t.id
            LEFT JOIN room_dispatches d ON d.task_id=t.id LEFT JOIN room_jobs j ON j.id=d.job_id ";

        List<Map> Tasks(string access = "")
        {
            var cards = db.Query(TaskColumns + @"WHERE (?1='*' OR v.personal_key='' OR v.personal_key=?1)
                ORDER BY (t.state='done'),t.updated_at DESC,t.id DESC LIMIT 500", access);
            if (cards.Count == 0) return cards;
            TaskDetails(cards);
            var attempts = db.Query(@"SELECT h.task_id,h.source AS message_id,h.result AS result_id,h.reader,j.stage
                FROM room_task_history h LEFT JOIN room_jobs j ON j.id=h.job_id
                WHERE h.task_id IN (" + string.Join(",", cards.Select(c => c.Number("id"))) + ") ORDER BY h.job_id DESC").ToLookup(r => r.Number("task_id"));
            foreach (var card in cards)
            {
                var history = attempts[card.Number("id")].ToList();
                if (history.Count == 0) continue;
                foreach (var entry in history) entry["reader"] = names.Display(entry.Text("reader"));
                card["history"] = history;
            }
            return cards;
        }

        // A browser can explicitly dispatch a reviewed card to one bound
        // conversation. No agent, MCP tool, description or quoted text can
        // select additional recipients or convert a board update into work.
        void BoardTask(string op, Map request, Map result, bool fromPanel = false)
        {
            bool edit = request.Flag("workspace_write");
            if (edit && (!fromPanel || request.Text("assignee") == "" || op == "task.sync"))
                throw new ArgumentException("只有从任务板选择执行者时可以确认工作区写入。");
            if (op == "task.sync")
            {
                SynchronizeTasks(request, result);
                return;
            }
            bool create = op == "task.add";
            int id;
            if (create)
            {
                id = Update("task.add", request, "web").Number("id");
                if (request.ContainsKey("origin_id"))
                {
                    int origin = request.Number("origin_id");
                    if (origin <= 0 || db.One("SELECT id FROM messages WHERE id=?", origin) == null)
                        throw new ArgumentException("引用的消息不在当前房间。");
                    db.Query("UPDATE room_task_meta SET origin_id=? WHERE task_id=?", origin, id);
                }
            }
            else id = request.Number("id");
            var card = db.One(TaskColumns + "WHERE t.id=?", id);
            if (card == null) throw new ArgumentException("没有找到这张任务卡。");
            if (card.Text("visibility") == "personal" && (!create || request.Text("assignee") != ""))
                throw new InvalidOperationException("个人卡不会广播或派发。需交接时请另建共享任务，只写可共享的内容。");
            LinkDecisions(request, id);
            if (create && request.Text("assignee") == "")
            {
                result["item"] = card;
                return;
            }
            if (!create && request.Number("version") != card.Number("version"))
                throw new InvalidOperationException("任务已变化，请刷新后核对最新内容再派发。");
            if (card.Text("state") == "done") throw new InvalidOperationException("已完成的任务请先重新打开。");
            if (card.Number("dispatch_active") != 0)
                throw new InvalidOperationException("本卡已派发，请等待这次处理结束或取消后再派发。");
            var actor = TaskRecipient(request.Text("assignee"), request.Text("contact"));
            var paths = EffectiveWorkPaths(actor);
            if (edit || request.ContainsKey("work_binding") || (fromPanel && ProjectAccess(actor, paths) != ""))
                RequireWorkBinding(actor, paths, request.Text("work_binding"));
            string writeRoot = null;
            if (edit)
            {
                writeRoot = EditablePrimary(actor, paths);
                if (writeRoot == "" || NormalizeWorkPath(writeRoot, false) != writeRoot)
                    throw new InvalidOperationException("仅本房间新建的本机 Codex 成员可以在其原主目录中使用工作区写入。");
            }
            string reader = actor.Text("reader");
            string note = request.Text("instruction").Trim();
            if (note.Length > 1600 || note.Contains('\0')) throw new ArgumentException("本次补充要求最多 1600 字。");
            int reference = card.Number("origin_id");
            if (card.Number("dispatch_id") > 0)
            {
                // Retire only a terminal attempt. Its original instruction,
                // failure state and answer remain available from this card.
                RetireDispatch(id);
                if (reference == 0)
                {
                    reference = card.Number("message_id");
                    db.Query("UPDATE room_task_meta SET origin_id=? WHERE task_id=?", reference, id);
                }
            }
            db.Query("UPDATE tasks SET owner=?,state='todo',updated_at=? WHERE id=?", reader, Shared.Now, id);
            string body = "@" + names.Display(reader) + " 请处理任务 #" + id + "「" + card.Text("title") + "」。";
            if (card.Text("description") != "") body += "\n\n" + card.Text("description");
            if (note != "") body += "\n\n本次要求\n" + note;
            var post = new Map { { "kind", "task" }, { "body", body }, { "speakers", new[] { names.Display(reader) } } };
            if (request.ContainsKey("discussion")) post["discussion"] = request["discussion"];
            if (reference > 0) post["reply_to"] = reference;
            var message = Update("post", post, "web");
            StartDiscussion(message, post, result, new List<Map> { actor }, id, writeRoot, fromPanel);
            result["item"] = db.One(TaskColumns + "WHERE t.id=?", id);
            result["message_id"] = message["id"];
        }

        int BindTask(Discussion session, Map message, int id)
        {
            if (id == 0)
            {
                string body = message.Text("body");
                string title = MemberId.Mention.Replace(body, "").Trim().TrimStart('，', ',', '：', ':').Trim();
                if (title == "") title = "任务 #" + session.Topic;
                long now = Shared.Now;
                db.Query(@"INSERT INTO tasks(title,description,creator,owner,created_at,updated_at)
                    VALUES(?,?,'web',?,?,?)", Short(title.Split('\n')[0].Trim(), 90),
                    body == title && title.Length <= 90 ? "" : Short(body, 4000), session.Speaker["reader"], now, now);
                id = (int)db.LastId;
                if (message.Number("reply_to") > 0)
                    db.Query("UPDATE room_task_meta SET origin_id=? WHERE task_id=?", message["reply_to"], id);
            }
            db.Query("INSERT INTO room_dispatches(task_id,job_id,source,reader) VALUES(?,?,?,?)",
                id, session.Id, session.Topic, session.Speaker["reader"]);
            return id;
        }

    }
}
