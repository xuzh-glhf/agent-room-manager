using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Synchronization has no write authority. Only shared records on the
        // acknowledged page can be compared. A proposal has no executable fields.
        void SuggestChange(Discussion session, List<Map> page, Map input, bool last)
        {
            string type = input.Text("card"), note = BoardText(input, "note", 320);
            int id = input.Number("id", -1);
            if ((type != "task" && type != "decision") || note == "" || id < 0 || id == 0 && !last) return;
            var row = page.FirstOrDefault(r => r.Text("card") == type && r.Number("id") == id &&
                r.Text("visibility") == "shared");
            if (id != 0 && row == null) return;
            var change = new Map { { "note", note } };
            if (id != 0 && type == "task")
            {
                string state = input.Text("state");
                if (!States.Contains(state) || row.Text("state") == state) return;
                change["state"] = state;
            }
            else if (id != 0 && input.Flag("archive"))
            {
                if (row.Text("status") == "archived") return;
                change["archive"] = true;
            }
            else
            {
                string title = BoardText(input, "title", 160), body = BoardText(input, "body", 4000);
                if (title == "" || body == "" || row != null && title == row.Text("title") &&
                    body == row.Text("body") && row.Text("status") == "confirmed") return;
                change["title"] = title;
                change["body"] = body;
            }
            string json = Shared.Json(change);
            db.Query(@"INSERT INTO room_board_suggestions(job_id,reader,source,card,card_id,version,proposal,created_at)
                SELECT ?1,?2,?3,?4,?5,?6,?7,?8 WHERE NOT EXISTS(SELECT id FROM room_board_suggestions
                    WHERE reader=?2 AND card=?4 AND card_id=?5 AND version=?6 AND proposal=?7 AND status='pending')",
                session.Id, session.Speaker["reader"], session.Topic, type, id,
                row == null ? 0 : row.Number("version"), json, Shared.Now);
        }

        Map SuggestionTarget(Map suggestion)
        {
            int id = suggestion.Number("card_id");
            if (id == 0) return null;
            return suggestion.Text("card") == "task" ?
                db.One(TaskColumns + "WHERE t.id=? AND v.personal_key=''", id) :
                db.One(DecisionColumns + "WHERE d.id=? AND m.personal_key=''", id);
        }

        List<Map> PendingSuggestions()
        {
            var rows = db.Query(@"SELECT id,reader,source,card,card_id,version,proposal,created_at
                FROM room_board_suggestions WHERE status='pending' ORDER BY id LIMIT 36");
            foreach (var item in rows)
            {
                var current = SuggestionTarget(item);
                item["reader"] = names.Display(item.Text("reader"));
                item["proposal"] = Map.Parse(item.Text("proposal"));
                item["before"] = current;
                item["stale"] = item.Number("card_id") > 0 && (current == null ||
                    current.Number("version") != item.Number("version") || current.Number("dispatch_active") != 0);
            }
            return rows;
        }

        Map ReviewSuggestion(Map request)
        {
            string action = request.Text("action");
            if (action != "accept" && action != "dismiss") throw new ArgumentException("请明确选择采纳或忽略建议。");
            int id = request.Number("id");
            var answer = new Map();
            Atomic(() => {
                var item = db.One("SELECT * FROM room_board_suggestions WHERE id=? AND status='pending'", id);
                if (item == null) throw new InvalidOperationException("这条建议已处理，请刷新。");
                if (action == "accept") answer["item"] = ApplySuggestion(item);
                db.Query("UPDATE room_board_suggestions SET status=? WHERE id=?", action, id);
            });
            revision++;
            return answer;
        }

        Map ApplySuggestion(Map item)
        {
            int id = item.Number("card_id"), version = item.Number("version");
            bool task = item.Text("card") == "task";
            var proposed = Map.Parse(item.Text("proposal"));
            if (id == 0)
            {
                string title = Required(proposed, "title", 160), body = Required(proposed, "body", 4000);
                string existing = task ? @"SELECT t.title FROM tasks t JOIN room_task_meta v ON v.task_id=t.id
                    WHERE v.personal_key='' AND t.state<>'done'" :
                    @"SELECT d.title FROM decisions d JOIN room_decision_meta m ON m.decision_id=d.id
                    WHERE m.personal_key='' AND m.status<>'archived'";
                if (db.Query(existing).Any(r => CardKey(r.Text("title")) == CardKey(title)))
                    throw new InvalidOperationException("已有同名共享卡片，请先查看现有记录。");
                if (!task) return AddDecision("web", title, body, Shared.Now, item.Number("source"));
                var card = Update("task.add", new Map { { "title", title }, { "desc", body } }, "web");
                ProgressEntry(card.Number("id"), 0, "web", "todo", "完整同步后新增，未派发", item.Number("source"));
                return card;
            }
            var current = SuggestionTarget(item);
            if (current == null || current.Number("version") != version || current.Number("dispatch_active") != 0)
                throw new InvalidOperationException("卡片已变化或正在执行，保留当前状态，请核对后处理。");
            if (task)
                return Update("task.update", new Map { { "id", id }, { "version", version },
                    { "state", proposed.Text("state") } }, "web");
            if (proposed.Flag("archive"))
                return ReviewDecision(new Map { { "id", id }, { "version", version }, { "status", "archived" } });
            ConfirmDecision(current, Required(proposed, "title", 160), Required(proposed, "body", 4000),
                current.Text("scope"), item.Number("source"));
            return db.One(DecisionColumns + "WHERE d.id=?", id);
        }
    }
}
