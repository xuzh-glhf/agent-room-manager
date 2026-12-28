using System;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // The native turn supplies a short public greeting, a closed context
        // category and a duty summary. Only the verified binding names the model.
        // No text from the conversation history is needed for this handshake.
        sealed class Introduction
        {
            public string Greeting, Context, Responsibility;

            public static string PublicLine(Map reply, string key, int limit)
            {
                object value;
                if (!reply.TryGetValue(key, out value) || !(value is string)) return "";
                string text = Regex.Replace(((string)value).Trim(), @"\s+", " ");
                if (key == "greeting")
                    text = Regex.Replace(text, @"^[@＠](?:所有人|全员|all\b)[\s，,:：]*", "", RegexOptions.IgnoreCase);
                if (text.Length == 0 || text.Length > limit ||
                    Regex.IsMatch(text, @"[\p{Cc}\p{Cf}@＠<>]|://|[A-Za-z]:[\\/]|\\{2}|\]\(")) return "";
                return text;
            }

            public static string Duty(Map reply)
            {
                string text = PublicLine(reply, "responsibility", 120).TrimEnd('。', '.', '！', '!');
                return text;
            }

            public static Introduction Read(Map reply)
            {
                string hello = PublicLine(reply, "greeting", 48);
                if (hello.Trim('，', ',', '。', '.', '!', '！', ' ') == "") return null;
                string context = reply.Text("context").Trim().ToLowerInvariant();
                if (context != "related" && context != "none") context = "unknown";
                return new Introduction {
                    Greeting = hello, Context = context,
                    Responsibility = Duty(reply)
                };
            }

            public string Body(string profile, bool assigned, bool defer)
            {
                string title = MemberTitle(profile);
                string hello = Greeting.TrimEnd('，', ',', '。', '.', '!', '！') + "！";
                string context = Context == "related" ? "加入前，这个会话已有相关项目上下文。" :
                    Context == "none" ? "加入前，这个会话没有相关项目上下文。" :
                    "我暂时无法确认加入前是否已有相关项目上下文。";
                string duty = Responsibility == "" ?
                    (assigned ? "我会按邀请中的职责说明配合。" : "具体分工待定，等你安排。") :
                    (assigned ? "我的分工是" : "分工待定，我可以先协助") +
                        Responsibility + "。";
                if (defer) duty = "先向大家报到，等工作目标明确后再一起讨论分工。";
                return "@所有人 " + hello + " 我是 " + title + "。" + context + "\n" + duty;
            }
        }

        void InitializeIntroductions()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_introductions (
                reader TEXT PRIMARY KEY COLLATE NOCASE, job_id INTEGER UNIQUE,
                message_id INTEGER UNIQUE, context TEXT NOT NULL, responsibility TEXT NOT NULL, alignment_id INTEGER)");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_responsibilities (
                reader TEXT PRIMARY KEY COLLATE NOCASE, fingerprint TEXT NOT NULL, topic INTEGER NOT NULL,
                message_id INTEGER UNIQUE NOT NULL, focus TEXT NOT NULL)");
        }

        void RecordIntroduction(Map job, string login, Introduction intro)
        {
            int source = job.Number("source");
            db.Query("DELETE FROM room_responsibilities WHERE reader=?", login);
            object message = null;
            if (intro != null)
            {
                bool defer = job.Number("defer_assignment") != 0;
                if (defer) intro.Responsibility = "";
                // Do not run the browser post path, route mentions, or create a
                // receipt claiming this member read the user's admin request.
                db.Query(@"INSERT INTO messages(agent,kind,body,created_at,reply_to)
                    VALUES(?,'greeting',?,?,?)", login, intro.Body(job.Text("profile"), job.Text("note") != "", defer),
                    Shared.Now, source == 0 ? null : (object)source);
                message = db.LastId;
            }
            // A legacy confirmation may have no introduction. Keep the real
            // binding and the approved note without inventing an agent message.
            db.Query(@"INSERT OR REPLACE INTO room_introductions(reader,job_id,message_id,context,responsibility)
                VALUES(?,?,?,?,?)", login, job["id"], message,
                intro == null ? "" : intro.Context, intro == null ? "" : intro.Responsibility);
        }

        // The original user-entered assignment is the only standing instruction.
        // A suggested specialty from a greeting never authorizes work.
        string AssignmentFor(string reader)
        {
            var row = db.One(@"SELECT j.note FROM room_introductions i JOIN room_jobs j ON j.id=i.job_id
                WHERE i.reader=? AND j.category='invite' AND j.stage='joined'", reader);
            return row == null ? "" : row.Text("note");
        }
    }
}
