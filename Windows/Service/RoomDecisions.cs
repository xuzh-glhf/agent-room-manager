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

        const string DecisionColumns = @"SELECT d.*,m.version,m.status,m.scope,m.source,m.topic,m.task_id,m.group_name,
                CASE WHEN m.personal_key='' THEN 'shared' ELSE 'personal' END AS visibility,
            m.review_source,m.changed_at,(SELECT max(e.edited_at) FROM room_decision_edits e
                WHERE e.decision_id=d.id) AS edited_at
            FROM decisions d JOIN room_decision_meta m ON m.decision_id=d.id ";

        List<Map> Decisions(string access = "")
        {
            var records = db.Query(DecisionColumns + @"WHERE (?1='*' OR m.personal_key='' OR m.personal_key=?1)
                ORDER BY (m.status='archived'),m.changed_at DESC,d.id DESC LIMIT 500", access);
            if (records.Count == 0) return records;
            var votes = db.Query(@"SELECT decision_id,reader,position,source FROM room_decision_votes
                WHERE decision_id IN (" + string.Join(",", records.Select(d => d.Number("id"))) + ") ORDER BY source")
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
            int task = 0, string scope = "related", string personal = "", string groupName = "")
        {
            bool approved = agent == "web" || agent == CodexLink.Admin;
            if (groupName == "" && task > 0)
            {
                var related = db.One("SELECT group_name FROM room_task_meta WHERE task_id=? AND personal_key=''", task);
                if (related != null) groupName = related.Text("group_name");
            }
            db.Query("INSERT INTO decisions(agent,title,body,created_at) VALUES(?,?,?,?)", agent, title, body, now);
            int id = (int)db.LastId;
            db.Query(@"INSERT INTO room_decision_meta(decision_id,status,scope,source,topic,task_id,changed_at,personal_key,group_name)
                VALUES(?,?,?,nullif(?,0),nullif(?,0),nullif(?,0),?,?,?)", id, personal != "" ? "personal" : approved ? "confirmed" : "proposed",
                approved && personal == "" ? scope : "related", source, topic, task, now, personal, groupName);
            if (!approved && personal == "")
                db.Query("INSERT INTO room_decision_votes(decision_id,reader,position,source) VALUES(?,?,'support',?)",
                    id, agent, source);
            return db.One(DecisionColumns + "WHERE d.id=?", id);
        }

        // Agents can revise their notes and their own unadopted proposals.
        // A change of wording clears votes on the previous wording.
        Map ReviseDecision(Map request, string reader, int source = 0)
        {
            int id = request.Number("id");
            var card = db.One(DecisionColumns + @"WHERE d.id=? AND d.agent=? AND m.status IN ('personal','proposed')
                AND (m.personal_key='' OR m.personal_key=?)", id, reader, BoardKey(reader));
            if (card == null || card.Number("version") != request.Number("version"))
                throw new InvalidOperationException("只能修改自己最新版本的个人记录或尚未采纳的提案。");
            bool archive = request.Flag("archive");
            if (archive)
            {
                db.Query("UPDATE room_decision_meta SET status='archived',version=version+1,changed_at=? WHERE decision_id=?", Shared.Now, id);
                return db.One(DecisionColumns + "WHERE d.id=?", id);
            }
            string title = request.ContainsKey("title") ? Required(request, "title", 160) : card.Text("title");
            string body = Required(request, "body", 8000);
            if (title == card.Text("title") && body == card.Text("body")) return card;
            db.Query("INSERT INTO room_decision_edits(decision_id,title,body,source,edited_at) VALUES(?,?,?,?,?)",
                id, card["title"], card["body"], source, Shared.Now);
            db.Query("UPDATE decisions SET title=?,body=? WHERE id=?", title, body, id);
            db.Query("DELETE FROM room_decision_votes WHERE decision_id=?", id);
            if (card.Text("visibility") == "shared")
                db.Query("INSERT INTO room_decision_votes(decision_id,reader,position,source) VALUES(?,?,'support',?)", id, reader, source);
            db.Query("UPDATE room_decision_meta SET version=version+1,changed_at=? WHERE decision_id=?", Shared.Now, id);
            return db.One(DecisionColumns + "WHERE d.id=?", id);
        }

        Map MemberVote(Map request, string reader)
        {
            int id = request.Number("id");
            string position = request.Text("position");
            var target = db.One(DecisionColumns + "WHERE d.id=? AND m.personal_key='' AND m.status IN ('proposed','consensus')", id);
            if (target == null || target.Number("version") != request.Number("version") ||
                (position != "support" && position != "oppose"))
                throw new InvalidOperationException("请核对共享提案的最新版本和立场。");
            ConsiderDecision(id, reader, position, 0);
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
            else if (status == "confirmed" && item.Text("visibility") == "shared")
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
            return db.Query(@"SELECT d.id,d.title,substr(d.body,1,600) AS body,length(d.body)>600 AS truncated,m.status,m.source,m.version
                FROM room_decision_meta m JOIN decisions d ON d.id=m.decision_id
                WHERE m.personal_key='' AND m.status IN ('proposed','consensus') AND (m.topic=?1 OR m.source=?2 OR
                    (?3>0 AND m.task_id=?3) OR m.topic IN (SELECT question FROM room_exchanges WHERE job_id=?4) OR
                    m.topic=(SELECT reply_to FROM messages WHERE id=?1 AND id IN (SELECT question FROM room_exchanges)) OR
                    m.source IN (SELECT source FROM room_peer_sources WHERE message_id=?1) OR
                    m.topic=?2 OR (?2>0 AND EXISTS(SELECT 1 FROM room_decision_votes v WHERE v.decision_id=d.id AND v.source=?2)))
                ORDER BY m.changed_at DESC,d.id DESC LIMIT 6", session.Topic, session.Parent, session.ContextTask, session.Id);
        }

        void RecordConclusions(Discussion session, Map report, int source)
        {
            string actor = session.Speaker.Text("reader");
            var candidates = session.Candidates ?? new List<Map>();
            var voted = new HashSet<int>();
            foreach (var vote in report.Rows("votes").Take(6))
            {
                int id = vote.Number("id");
                var shown = candidates.FirstOrDefault(c => c.Number("id") == id);
                if (shown == null || !voted.Add(id)) continue;
                if (shown.Number("truncated") != 0)
                {
                    MemoryReceipt(session, source, id, "vote", "rejected", "仅收到决策节选，请按编号补读全文后再表态。");
                    continue;
                }
                var current = db.One("SELECT title,body FROM decisions WHERE id=?", id);
                if (current == null || current.Text("title") != shown.Text("title") || current.Text("body") != shown.Text("body"))
                {
                    MemoryReceipt(session, source, id, "vote", "rejected", "提案已改写，请先核对最新内容。");
                    continue;
                }
                ConsiderDecision(id, actor, vote.Text("position"), source);
            }
            if (!report.ContainsKey("decisions")) return;
            var known = db.Query(DecisionColumns + @"WHERE (m.personal_key='' OR m.personal_key=?) AND
                (m.topic=? OR m.source=?) ORDER BY d.id DESC LIMIT 64", BoardKey(actor), session.Topic, session.Parent);
            foreach (var proposal in report.Rows("decisions").Take(3))
            {
                string title = BoardText(proposal, "title", 120), body = BoardText(proposal, "body", 600);
                if (title == "" || title == "适用范围" && body == "结论和依据" ||
                    body == "") continue;
                string key = DecisionKey(body);
                if (key == "") continue;
                string visibility = proposal.Text("visibility", "shared");
                if (known.Concat(candidates).Any(d => d.Text("visibility", "shared") == visibility && DecisionKey(d.Text("body")) == key)) continue;
                try
                {
                    var card = AddDecision(actor, title, body, Shared.Now, source, session.Topic, SharedTask(proposal, session),
                        "related", PersonalKey(proposal, actor), BoardGroup(proposal));
                    known.Add(card);
                    MemoryReceipt(session, source, card.Number("id"), "decision", "applied",
                        visibility == "personal" ? "已记入个人决策" : "已提出共享决策");
                }
                catch (ArgumentException error) { MemoryReceipt(session, source, 0, "decision", "rejected", error.Message); }
            }
        }
    }
}
