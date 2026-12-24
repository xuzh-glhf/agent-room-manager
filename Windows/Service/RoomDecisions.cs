using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        void InitializeDecisions()
        {
            // Earlier versions only had explicitly recorded decisions. Keep
            // their numbers, content and edit history when opening a room.
            db.Query(@"CREATE TABLE IF NOT EXISTS room_decision_meta (
                decision_id INTEGER PRIMARY KEY, status TEXT NOT NULL DEFAULT 'confirmed',
                scope TEXT NOT NULL DEFAULT 'related', version INTEGER NOT NULL DEFAULT 1,
                source INTEGER,topic INTEGER,task_id INTEGER,review_source INTEGER,changed_at INTEGER NOT NULL)");
            db.Query(@"INSERT OR IGNORE INTO room_decision_meta(decision_id,changed_at)
                SELECT d.id,coalesce((SELECT max(e.edited_at) FROM room_decision_edits e
                    WHERE e.decision_id=d.id),d.created_at) FROM decisions d");
            db.Query("CREATE INDEX IF NOT EXISTS decision_topics ON room_decision_meta(topic,status)");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_decision_votes (
                decision_id INTEGER NOT NULL,reader TEXT COLLATE NOCASE NOT NULL,position TEXT NOT NULL,
                source INTEGER NOT NULL,PRIMARY KEY(decision_id,reader))");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_decision_links (
                task_id INTEGER NOT NULL,decision_id INTEGER NOT NULL,PRIMARY KEY(task_id,decision_id))");
            // A read receipt describes precisely what the recipient saw, even
            // when a new revision is adopted before that client acknowledges.
            db.Query(@"CREATE TABLE IF NOT EXISTS room_decision_delivery (
                job_id INTEGER NOT NULL,turn INTEGER NOT NULL,reader TEXT NOT NULL,
                decision_id INTEGER NOT NULL,version INTEGER NOT NULL,title TEXT NOT NULL,
                status TEXT NOT NULL,reason TEXT NOT NULL,topic INTEGER NOT NULL,
                task_id INTEGER,seen_at INTEGER NOT NULL,PRIMARY KEY(job_id,turn,decision_id))");
            db.Query("CREATE INDEX IF NOT EXISTS decision_by_card ON room_decision_delivery(task_id,job_id)");
            db.Query("CREATE INDEX IF NOT EXISTS decision_by_record ON room_decision_delivery(decision_id,seen_at)");
        }

        const string DecisionColumns = @"SELECT d.*,m.version,m.status,m.scope,m.source,m.topic,m.task_id,
            m.review_source,m.changed_at,(SELECT max(e.edited_at) FROM room_decision_edits e
                WHERE e.decision_id=d.id) AS edited_at
            FROM decisions d JOIN room_decision_meta m ON m.decision_id=d.id ";

        List<Map> Decisions()
        {
            var records = db.Query(DecisionColumns + "ORDER BY (m.status='archived'),m.changed_at DESC,d.id DESC LIMIT 200");
            if (records.Count == 0) return records;
            var votes = db.Query(@"SELECT decision_id,reader,position,source FROM room_decision_votes
                WHERE decision_id IN (SELECT decision_id FROM room_decision_meta
                ORDER BY (status='archived'),changed_at DESC,decision_id DESC LIMIT 200) ORDER BY source")
                .ToLookup(v => v.Number("decision_id"));
            var sent = db.Query(@"SELECT decision_id,version,reader,topic,task_id,seen_at,reason FROM room_decision_delivery
                ORDER BY seen_at DESC,job_id DESC LIMIT 400").ToLookup(v => v.Number("decision_id"));
            foreach (var record in records)
            {
                int id = record.Number("id");
                var positions = votes[id].ToList();
                var deliveries = sent[id].Take(8).ToList();
                foreach (var row in positions.Concat(deliveries)) row["reader"] = names.Display(row.Text("reader"));
                record["votes"] = positions;
                record["deliveries"] = deliveries;
            }
            return records;
        }

        static string DecisionScope(Map input)
        {
            string scope = input.Text("scope", "related");
            if (scope != "related" && scope != "room") throw new ArgumentException("请选择决策适用范围。");
            return scope;
        }

        Map AddDecision(string agent, string title, string body, long now, int source = 0, int topic = 0,
            int task = 0, string scope = "related")
        {
            bool approved = agent == "web" || agent == CodexLink.Admin;
            db.Query("INSERT INTO decisions(agent,title,body,created_at) VALUES(?,?,?,?)", agent, title, body, now);
            int id = (int)db.LastId;
            db.Query(@"INSERT INTO room_decision_meta(decision_id,status,scope,source,topic,task_id,changed_at)
                VALUES(?,?,?,nullif(?,0),nullif(?,0),nullif(?,0),?)", id, approved ? "confirmed" : "proposed",
                approved ? scope : "related", source, topic, task, now);
            if (!approved)
                db.Query("INSERT INTO room_decision_votes(decision_id,reader,position,source) VALUES(?,?,'support',?)",
                    id, agent, source);
            return db.One(DecisionColumns + "WHERE d.id=?", id);
        }

        Map ReviewDecision(Map request)
        {
            int id = request.Number("id");
            var item = db.One(DecisionColumns + "WHERE d.id=?", id);
            if (item == null || item.Number("version") != request.Number("version"))
                throw new InvalidOperationException("决策已变化，请刷新后核对最新版本。");
            string status = request.Text("status");
            if (status == "archived")
                db.Query(@"UPDATE room_decision_meta SET status='archived',version=version+1,changed_at=?
                    WHERE decision_id=?", Shared.Now, id);
            else if (status == "confirmed")
                ConfirmDecision(item, Required(request, "title", 160), Required(request, "body", 8000),
                    DecisionScope(request), 0);
            else throw new ArgumentException("只能确认或归档决策。");
            return db.One(DecisionColumns + "WHERE d.id=?", id);
        }

        void ConfirmDecision(Map original, string title, string body, string scope, int source)
        {
            int id = original.Number("id");
            if (original.Text("title") != title || original.Text("body") != body)
            {
                db.Query("INSERT INTO room_decision_edits(decision_id,title,body,source,edited_at) VALUES(?,?,?,?,?)",
                    id, original["title"], original["body"], source, Shared.Now);
                db.Query("UPDATE decisions SET title=?,body=? WHERE id=?", title, body, id);
                // Endorsements of a previous wording cannot endorse the edit.
                db.Query("DELETE FROM room_decision_votes WHERE decision_id=?", id);
            }
            db.Query(@"UPDATE room_decision_meta SET status='confirmed',scope=?,version=version+1,
                changed_at=?,review_source=nullif(?,0) WHERE decision_id=?", scope, Shared.Now, source, id);
        }

        static string DecisionKey(string text)
        {
            return Regex.Replace(text.Trim().TrimEnd('。', '.'), @"\s+", "").ToLowerInvariant();
        }

        // Only the current member can cast a position. Repeating the same
        // position in a later round does not count as another participant.
        void ConsiderDecision(int id, string actor, string position, int source)
        {
            if (position != "support" && position != "oppose") return;
            var meta = db.One(@"SELECT status FROM room_decision_meta WHERE decision_id=?
                AND status IN ('proposed','consensus')", id);
            if (meta == null) return;
            var previous = db.One("SELECT position FROM room_decision_votes WHERE decision_id=? AND reader=?", id, actor);
            if (previous != null && previous.Text("position") == position) return;
            db.Query(@"INSERT OR REPLACE INTO room_decision_votes(decision_id,reader,position,source)
                VALUES(?,?,?,?)", id, actor, position, source);
            db.Query(@"UPDATE room_decision_meta SET version=version+1,changed_at=?2,status=(
                SELECT CASE WHEN count(*)>=2 AND sum(position='oppose')=0 THEN 'consensus' ELSE 'proposed' END
                FROM room_decision_votes WHERE decision_id=?1) WHERE decision_id=?1", id, Shared.Now);
        }

        List<Map> TopicDecisions(Discussion session)
        {
            // Include a direct quotation of a proposal even when the user
            // continues the discussion as a new message. No unrelated drafts.
            return db.Query(@"SELECT d.id,d.title,substr(d.body,1,600) AS body,m.status,m.source,m.version
                FROM room_decision_meta m JOIN decisions d ON d.id=m.decision_id
                WHERE m.status IN ('proposed','consensus') AND (m.topic=?1 OR m.source=?2 OR
                    m.topic=?2 OR (?2>0 AND EXISTS(SELECT 1 FROM room_decision_votes v WHERE v.decision_id=d.id AND v.source=?2)))
                ORDER BY m.changed_at DESC,d.id DESC LIMIT 6", session.Topic, session.Parent);
        }

        // If a discussion participant uses a plain, explicitly labelled
        // conclusion, retain it for review only. Never infer a vote from
        // free text, a quotation, a question, a code block or a user prompt.
        static Map LabelledConclusion(string text)
        {
            bool fenced = false;
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("~~~") || line.StartsWith("\x60\x60\x60")) { fenced = !fenced; continue; }
                if (fenced || raw.StartsWith("    ") || raw.StartsWith("\t") || line.Length > 620) continue;
                var match = Regex.Match(line, @"^(?:[-*]\s+)?(?:\*\*)?(本轮共识|讨论共识|达成共识|最终决策|决策)(?:\*\*)?\s*[：:]\s*(?:\*\*)?(.{4,600})$");
                if (!match.Success) continue;
                string body = match.Groups[2].Value.Trim().Trim('*').Trim();
                if (Regex.IsMatch(body, @"^([无未暂待否]|尚未|仅供|例如|假设|建议|如果)|[?？]|尚未达成|没有达成|并未达成|没有共识|\[\[room:")) continue;
                return new Map { { "title", Short(body.Split('。', '，', '；')[0], 60) }, { "body", body } };
            }
            return null;
        }

        void RecordConclusions(Discussion session, Map report, int source, string text)
        {
            string actor = session.Speaker.Text("reader");
            var candidates = session.Candidates ?? new List<Map>();
            var voted = new HashSet<int>();
            foreach (var vote in report.Rows("votes").Take(6))
            {
                int id = vote.Number("id");
                if (!candidates.Any(c => c.Number("id") == id) || !voted.Add(id)) continue;
                ConsiderDecision(id, actor, vote.Text("position"), source);
            }
            bool labelled = !session.Direct && !report.ContainsKey("decisions") && !report.ContainsKey("votes");
            if (labelled)
            {
                var note = LabelledConclusion(text);
                if (note != null) report["decisions"] = new[] { note };
            }
            if (!report.ContainsKey("decisions")) return;
            var known = db.Query(DecisionColumns + "WHERE m.topic=? OR m.source=? ORDER BY d.id DESC LIMIT 64",
                session.Topic, session.Parent);
            foreach (var proposal in report.Rows("decisions").Take(3))
            {
                string title = BoardText(proposal, "title", 120), body = BoardText(proposal, "body", 600);
                if (title == "" || title == "适用范围" && body == "结论和依据" ||
                    body == "" || body.EndsWith("？") || body.EndsWith("?")) continue;
                string key = DecisionKey(body);
                if (key == "") continue;
                var duplicate = known.Concat(candidates).FirstOrDefault(d => DecisionKey(d.Text("body")) == key);
                if (duplicate != null)
                {
                    int id = duplicate.Number("id");
                    if (!labelled && voted.Add(id)) ConsiderDecision(id, actor, "support", source);
                    continue;
                }
                known.Add(AddDecision(actor, title, body, Shared.Now, source, session.Topic, session.TaskId));
            }
        }
    }
}
