using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        const int DecisionLimit = 6;
        static readonly Regex DecisionReference = new Regex(
            @"(?:决策|决定|decision)\s*[#＃第]?\s*([1-9][0-9]{0,8})(?!\d)", RegexOptions.IgnoreCase);
        static readonly Regex TopicWords = new Regex(@"[a-z][a-z0-9_+.-]*|[\u3400-\u9fff]+");
        static readonly Regex TopicNoise = new Regex(
            @"请帮我|请你|需要|这次|这个|可以|我们|以及|如何|进行|完成|任务|决策|讨论|方案|要求|使用|采用|执行|处理|问题|支持|提供|当前|更新|之前|后续|结果|相关|工作|一下|负责|检查|确认|项目|实现|继续|给出|按照|建议|应该|必须|保持|默认|所有|本次|提交|测试一下|时候|[的了和是为在把将与及对按或]",
            RegexOptions.CultureInvariant);
        static readonly HashSet<string> CommonWords = new HashSet<string>(
            "the and for with are this that use using you your can please task decision tasks decisions from current should will about must what how which into have not all new update check review work implement please make fix need".Split(' '));

        // No model call or external index. A compound English identifier or
        // overlapping Chinese terms provide stronger evidence than one short
        // word in a long decision. Do not match on recipient handles.
        static HashSet<string> Keywords(string text)
        {
            var words = new HashSet<string>();
            string cleaned = TopicNoise.Replace(MemberId.Mention.Replace(text.ToLowerInvariant(), " "), " ");
            foreach (Match match in TopicWords.Matches(cleaned))
            {
                string token = match.Value.Trim('.', '-', '_');
                if (token.Length < 2 || CommonWords.Contains(token)) continue;
                if (token[0] < 128)
                {
                    if (token.Length >= 3) words.Add(token);
                    foreach (string part in token.Split('.', '-', '_'))
                        if (part.Length >= 3 && !CommonWords.Contains(part)) words.Add(part);
                }
                else
                {
                    for (int i = 0; i + 1 < token.Length; i++)
                        words.Add(token.Substring(i, 2));
                }
            }
            return words;
        }

        static int Overlap(HashSet<string> query, string text, bool title)
        {
            int score = 0;
            foreach (string term in Keywords(text))
                if (query.Contains(term)) score += term.Length >= 3 ? 3 : 1;
            return title ? score * 2 : score;
        }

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
                if (ids.Contains(id) || db.One(@"SELECT decision_id FROM room_decision_meta WHERE decision_id=?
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

        // Split only the lookup text when the user actually sent separate
        // instructions to multiple people. Every addressee still receives
        // the unmodified user message. Consecutive names share one clause.
        string RecipientText(string text, int topic, string reader)
        {
            var mentions = MemberId.Mention.Matches(text).Cast<Match>().ToList();
            if (mentions.Count < 2) return text;
            var recipients = new HashSet<string>(db.Query(@"SELECT note FROM room_jobs WHERE category='discussion'
                AND mode='direct' AND source=?", topic).Select(m => m.Text("note")), StringComparer.OrdinalIgnoreCase);
            if (recipients.Count < 2 || !recipients.Contains(reader)) return text;
            mentions = mentions.Where(m => MemberId.Broadcast(m.Groups[1].Value) ||
                recipients.Contains(names.Login(m.Groups[1].Value))).ToList();
            if (mentions.Count < 2) return text;
            var clauses = new List<string> { text.Substring(0, mentions[0].Index) };
            bool include = false;
            for (int i = 0; i < mentions.Count; i++)
            {
                Match match = mentions[i];
                string name = match.Groups[1].Value;
                include |= MemberId.Broadcast(name) || Paths.Same(names.Login(name), reader);
                int start = match.Index + match.Length;
                int end = i + 1 < mentions.Count ? mentions[i + 1].Index : text.Length;
                string clause = text.Substring(start, end - start);
                if (Regex.IsMatch(clause, @"^[\s,，、&]*(?:和|与|及|and)?[\s,，、&]*$", RegexOptions.IgnoreCase)) continue;
                if (include) clauses.Add(clause);
                include = false;
            }
            return string.Join("\n", clauses);
        }

        List<Map> PreviewDecisions(Map request)
        {
            int id = request.Number("id"), origin = request.Number("origin_id");
            var task = id > 0 ? db.One(TaskColumns + "WHERE t.id=?", id) : null;
            if (id > 0 && (task == null || task.Number("version") != request.Number("version")))
                throw new InvalidOperationException("任务已变化，请重新打开派发窗口。");
            string text = (task == null ? request.Text("title") + "\n" + request.Text("desc") :
                task.Text("title") + "\n" + task.Text("description")) + "\n" + request.Text("instruction");
            if (text.Length > 6000) throw new ArgumentException("请缩短任务说明。");
            if (task != null) origin = task.Number("origin_id", task.Number("message_id"));
            return RelevantDecisions(text, id, origin, SelectedDecisions(request, id), request.Flag("pinned_only"));
        }

        List<Map> RelevantDecisions(string text, int taskId, int parent, List<int> pins, bool? pinnedOnly = null)
        {
            bool manual = pinnedOnly ?? (taskId > 0 && db.One("SELECT task_id FROM room_task_meta WHERE task_id=? AND decision_mode='pinned'", taskId) != null);
            if (manual && pins.Count == 0) return new List<Map>();
            var selected = new List<KeyValuePair<int, Map>>();
            var numbered = new HashSet<int>(DecisionReference.Matches(text).Cast<Match>()
                .Select(m => int.Parse(m.Groups[1].Value)));
            var topics = new HashSet<int>();
            if (parent > 0) topics.Add(parent);
            if (taskId > 0)
                foreach (var row in db.Query(@"SELECT source,result FROM room_task_history WHERE task_id=?1
                    UNION ALL SELECT source,result FROM room_dispatches WHERE task_id=?1", taskId))
                {
                    topics.Add(row.Number("source"));
                    topics.Add(row.Number("result"));
                }
            topics.Remove(0);
            var query = Keywords(text);
            var quote = parent > 0 ? db.One("SELECT substr(body,1,800) AS body FROM messages WHERE id=?", parent) : null;
            var quoted = quote == null ? null : Keywords(quote.Text("body"));
            var rows = db.Query(@"SELECT d.id,d.title,substr(d.body,1,1200) AS body,length(d.body)>1200 AS truncated,
                m.status,m.scope,m.version,m.source,m.topic,m.task_id FROM room_decision_meta m
                JOIN decisions d ON d.id=m.decision_id WHERE m.status IN ('confirmed','consensus')
                ORDER BY m.changed_at DESC,d.id DESC");
            foreach (var row in rows)
            {
                int id = row.Number("id"), rank;
                string reason;
                if (pins.Contains(id)) { rank = 600; reason = "卡片指定"; }
                else if (manual) continue;
                else if (numbered.Contains(id)) { rank = 500; reason = "指令点名"; }
                else if (taskId > 0 && row.Number("task_id") == taskId) { rank = 400; reason = "同一任务"; }
                else if (topics.Contains(row.Number("source")) ||
                    row.Number("task_id") == 0 && topics.Contains(row.Number("topic")))
                { rank = 350; reason = "关联原文"; }
                else if (row.Text("scope") == "room") { rank = 300; reason = "全房间"; }
                else
                {
                    int score = Overlap(query, row.Text("title"), true) + Overlap(query, row.Text("body"), false);
                    if (score >= 2) { rank = 100 + Math.Min(score, 90); reason = "主题相关"; }
                    else if (quoted != null && Overlap(quoted, row.Text("title"), true) >= 4)
                    { rank = 90; reason = "引用相关"; }
                    else continue;
                }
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
                    session.TaskId, Shared.Now);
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
                string text = RecipientText(message.Text("body"), message.Number("id"), agent);
                var decisions = RelevantDecisions(text, id, message.Number("reply_to"),
                    SelectedDecisions(new Map(), id));
                if (decisions.Count > 0) deliveries.Add(new Map { { "message_id", message["id"] }, { "decisions", decisions } });
                if (deliveries.Count == 3) break;
            }
            if (deliveries.Count != 0) result["decision_updates"] = deliveries;
        }
    }
}
