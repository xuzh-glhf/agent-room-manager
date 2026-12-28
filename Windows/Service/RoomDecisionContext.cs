using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        const int DecisionLimit = 6;
        List<int> SelectedDecisions(Map request, int taskId)
        {
            if (!request.ContainsKey("decisions"))
                return db.Query("SELECT decision_id FROM room_decision_links WHERE task_id=?", taskId)
                    .Select(m => m.Number("decision_id")).ToList();
            var links = request["decisions"] as System.Collections.IList;
            var ids = new List<int>();
            if (links == null || links.Count > DecisionLimit) throw new ArgumentException("最多指定 6 条决策。");
            foreach (var row in request.Rows("decisions"))
            {
                int id = row.Number("id");
                if (ids.Contains(id) || db.One(@"SELECT decision_id FROM room_decision_meta WHERE personal_key='' AND decision_id=?
                    AND version=? AND status IN ('confirmed','consensus')", id, row.Number("version")) == null)
                    throw new InvalidOperationException("所选决策有变化，请重新查看派发内容。");
                ids.Add(id);
            }
            if (links.Count != ids.Count) throw new ArgumentException("需要选择可用的决策。");
            return ids;
        }

        void LinkDecisions(Map request, int taskId)
        {
            if (!request.ContainsKey("decisions")) return;
            var selected = SelectedDecisions(request, taskId);
            db.Query("UPDATE room_task_meta SET decision_mode=? WHERE task_id=?",
                request.Flag("pinned_only") ? "pinned" : "auto", taskId);
            db.Query("DELETE FROM room_decision_links WHERE task_id=?", taskId);
            foreach (int id in selected)
                db.Query("INSERT INTO room_decision_links(task_id,decision_id) VALUES(?,?)", taskId, id);
        }

        List<Map> PreviewDecisions(Map request)
        {
            int id = request.Number("id"), origin = request.Number("origin_id");
            var task = id > 0 ? db.One(TaskColumns + "WHERE t.id=?", id) : null;
            if (id > 0 && (task == null || task.Number("version") != request.Number("version")))
                throw new InvalidOperationException("任务已变化，请重新打开派发窗口。");
            if (task != null) origin = task.Number("origin_id", task.Number("message_id"));
            return RelevantDecisions(id, origin, SelectedDecisions(request, id), request.Flag("pinned_only"),
                task == null ? BoardGroup(request) : task.Text("group_name"));
        }

        List<Map> RelevantDecisions(int taskId, int parent, List<int> pins, bool? pinnedOnly = null, string groupName = null)
        {
            if (groupName == null && taskId > 0)
            {
                var card = db.One("SELECT group_name FROM room_task_meta WHERE task_id=? AND personal_key=''", taskId);
                groupName = card == null ? "" : card.Text("group_name");
            }
            bool manual = pinnedOnly ?? (taskId > 0 && db.One("SELECT task_id FROM room_task_meta WHERE task_id=? AND decision_mode='pinned'", taskId) != null);
            if (manual && pins.Count == 0) return new List<Map>();
            var selected = new List<KeyValuePair<int, Map>>();
            var topics = new HashSet<int>();
            if (parent > 0)
            {
                topics.Add(parent);
                foreach (var row in db.Query("SELECT source FROM room_peer_sources WHERE message_id=?", parent))
                    topics.Add(row.Number("source"));
            }
            if (taskId > 0)
                foreach (var row in db.Query(@"SELECT source,result FROM room_task_history WHERE task_id=?1
                    UNION ALL SELECT source,result FROM room_dispatches WHERE task_id=?1", taskId))
                {
                    topics.Add(row.Number("source"));
                    topics.Add(row.Number("result"));
                }
            topics.Remove(0);
            var rows = db.Query(@"SELECT d.id,d.title,substr(d.body,1,1200) AS body,length(d.body)>1200 AS truncated,
                m.status,m.scope,m.version,m.source,m.topic,m.task_id,m.group_name FROM room_decision_meta m
                JOIN decisions d ON d.id=m.decision_id WHERE m.personal_key='' AND m.status IN ('confirmed','consensus')
                ORDER BY m.changed_at DESC,d.id DESC");
            foreach (var row in rows)
            {
                int id = row.Number("id"), rank;
                string reason;
                if (pins.Contains(id)) { rank = 600; reason = "卡片指定"; }
                else if (manual) continue;
                else if (taskId > 0 && row.Number("task_id") == taskId) { rank = 400; reason = "同一任务"; }
                else if (topics.Contains(row.Number("source")) ||
                    row.Number("task_id") == 0 && topics.Contains(row.Number("topic")))
                { rank = 350; reason = "关联原文"; }
                else if (!string.IsNullOrEmpty(groupName) && Paths.Same(groupName, row.Text("group_name")))
                { rank = 325; reason = "同一分组"; }
                else if (row.Text("scope") == "room") { rank = 300; reason = "全房间"; }
                else continue;
                row["reason"] = reason;
                row.Remove("topic");
                row.Remove("task_id");
                selected.Add(new KeyValuePair<int, Map>(rank, row));
            }
            return selected.OrderByDescending(p => p.Key).ThenByDescending(p => p.Value.Text("status") == "confirmed")
                .Take(DecisionLimit).Select(p => p.Value).ToList();
        }

        void ReceivedDecisions(Discussion session)
        {
            if (session.DecisionUpdates == null) return;
            foreach (var item in session.DecisionUpdates)
                db.Query(@"INSERT OR IGNORE INTO room_decision_delivery(
                    job_id,turn,reader,decision_id,version,title,status,reason,topic,task_id,seen_at)
                    VALUES(?,?,?,?,?,?,?,?,?,nullif(?,0),?)", session.Id, session.Index, session.Speaker["reader"],
                    item["id"], item["version"], item["title"], item["status"], item["reason"], session.Topic,
                    session.ContextTask, Shared.Now);
            if (session.DecisionUpdates.Count > 0) revision++;
        }

        // An unbound MCP member can also receive a user request via room_read.
        // Never attach a different recipient's context to a general history read.
        void ManualDecisionUpdates(string agent, List<Map> messages, Map result)
        {
            var deliveries = new List<Map>();
            foreach (var message in messages.Where(m => m.Text("agent") == "web" &&
                (m.Text("kind") == "task" || m.Text("kind") == "msg")).Reverse().Take(24))
            {
                var target = db.One(@"SELECT (SELECT group_concat(j.note, ',') FROM room_jobs j
                        WHERE j.source=?1 AND j.category='discussion' AND j.mode='direct') AS roster,
                    (SELECT agent FROM messages WHERE id=?2) AS reply_author,
                    (SELECT task_id FROM room_dispatches WHERE source=?1 AND reader=?3) AS task_id",
                    message["id"], message.Number("reply_to"), agent);
                int id = target.Number("task_id");
                var addressed = new Map(message) { { "roster", target["roster"] }, { "reply_author", target["reply_author"] } };
                if (id == 0 && (message.Text("kind") == "task" || !DirectedTo(addressed, agent))) continue;
                var decisions = RelevantDecisions(id, message.Number("reply_to"),
                    SelectedDecisions(new Map(), id));
                if (decisions.Count > 0) deliveries.Add(new Map { { "message_id", message["id"] }, { "decisions", decisions } });
                if (deliveries.Count == 3) break;
            }
            if (deliveries.Count != 0) result["decision_updates"] = deliveries;
        }
    }
}
