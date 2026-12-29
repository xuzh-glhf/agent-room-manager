using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Questions keep the originating task as context, never as a dispatch.
        // A reviewer cannot deliver or take ownership on behalf of the assignee.
        void InitializeExchanges()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_exchanges (
                question INTEGER PRIMARY KEY, job_id INTEGER, task_id INTEGER, purpose TEXT NOT NULL,
                signature TEXT NOT NULL, created_at INTEGER NOT NULL)");
            db.Query("CREATE INDEX IF NOT EXISTS room_exchanges_task ON room_exchanges(task_id,question)");
            db.Query("CREATE INDEX IF NOT EXISTS room_exchanges_recent ON room_exchanges(signature,created_at)");
        }

        int SharedTask(Map input, Discussion session = null)
        {
            int anchor = session == null ? 0 : session.ContextTask;
            if (!input.ContainsKey("task_id")) return anchor;
            int id = input.Number("task_id");
            if (id <= 0 || (session != null && id != anchor &&
                !session.OpenTasks.Any(t => t.Number("id") == id && t.Text("visibility") == "shared")) ||
                db.One("SELECT task_id FROM room_task_meta WHERE task_id=? AND personal_key=''", id) == null)
                throw new ArgumentException("请先核对要关联的共享任务编号。");
            return id;
        }

        Map TaskBrief(int id)
        {
            if (id <= 0) return null;
            var task = db.One(@"SELECT t.id,t.title,t.owner,t.state,v.version,v.group_name FROM tasks t
                JOIN room_task_meta v ON v.task_id=t.id WHERE t.id=? AND v.personal_key=''", id);
            if (task != null) task["owner"] = names.Display(task.Text("owner"));
            return task;
        }

        // A member may create the task only after a clarification was answered.
        // Backfill just the questions issued from that delivery, never its siblings.
        void AnchorExchanges(int job, int task)
        {
            db.Query("UPDATE room_exchanges SET task_id=? WHERE job_id=? AND task_id IS NULL", task, job);
            db.Query(@"UPDATE room_decision_meta SET task_id=?1 WHERE task_id IS NULL AND personal_key=''
                AND topic IN (SELECT question FROM room_exchanges WHERE job_id=?2 AND task_id=?1)", task, job);
        }

        void TaskExchanges(List<Map> cards, string visible)
        {
            // Use message IDs and a short subject. Fetch each original only on demand.
            var rows = db.Query(@"SELECT e.task_id,e.question,e.purpose,m.agent,substr(m.body,1,130) AS subject,
                    j.note AS member,j.answer_id AS answer,j.stage,j.ended
                FROM room_exchanges e JOIN messages m ON m.id=e.question
                JOIN room_jobs j ON j.source=e.question AND j.category='discussion' AND j.mode IN ('ask','discuss')
                WHERE NOT EXISTS(SELECT 1 FROM room_delivery_routes WHERE retry_of=j.id)
                AND e.task_id IN " + visible + @" AND e.question IN (
                    SELECT question FROM room_exchanges WHERE task_id=e.task_id ORDER BY question DESC LIMIT 24)
                ORDER BY e.question DESC,j.id").ToLookup(row => row.Number("task_id"));
            foreach (var card in cards)
            {
                var exchanges = rows[card.Number("id")].GroupBy(r => r.Number("question")).Select(group =>
                    new Map { { "id", group.Key }, { "purpose", group.First()["purpose"] },
                        { "author", names.Display(group.First().Text("agent")) }, { "subject", group.First()["subject"] },
                        { "replies", group.Select(row => new Map {
                            { "reader", names.Display(row.Text("member")) }, { "id", row.Number("answer") },
                            { "stage", row.Text("stage") }, { "pending", row.Number("ended") == 0 }
                        }).ToList() }
                    }).ToList();
                if (exchanges.Count > 0) card["exchanges"] = exchanges;
            }
        }
    }
}
