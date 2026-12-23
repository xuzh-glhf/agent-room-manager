using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore : IDisposable
    {
        static readonly string[] Kinds = { "msg", "status", "proposal", "question", "decision", "artifact" };
        static readonly string[] States = { "todo", "doing", "blocked", "done" };
        readonly object sync = new object();
        readonly Database db;
        readonly MemberNames names;
        readonly Room room;
        readonly Map ping;
        int revision;
        bool closed;

        public RoomStore(Room room, int port, int pid)
        {
            this.room = room;
            names = new MemberNames(room);
            db = new Database(room);
            try
            {
                foreach (string target in names.Targets)
                    if (db.One("SELECT name FROM agents WHERE name = ?", target) != null)
                        throw new InvalidDataException("用户名已存在，不能将其他成员映射到 " + target + "。");
                // Search the labels actually shown on the board, including users whose
                // original login is still used in messages. Rebuild on every restart.
                db.Query("CREATE TEMP TABLE member_labels(login TEXT PRIMARY KEY COLLATE NOCASE, handle TEXT, title TEXT)");
                foreach (var row in db.Query("SELECT name FROM agents")) IndexMember(row.Text("name"));
                InitializeRouting();
            }
            catch { db.Dispose(); throw; }
            ping = new Map { { "home", room.Home }, { "name", room.name }, { "pid", pid }, { "web_port", port },
                { "started_at", Shared.Now / 1000.0 }, { "version", Shared.Version } };
        }

        void IndexMember(string login)
        {
            string handle = names.Display(login);
            string title = "网页用户";
            if (handle != "web")
            {
                try { title = MemberId.Parse(handle).Title; }
                catch (ArgumentException) { title = handle; } // Unmapped pre-1.1 login.
            }
            db.Query("INSERT INTO member_labels VALUES(?,?,?)", login, handle, title);
        }

        Map Stats()
        {
            return db.One(@"SELECT (SELECT count(*) FROM messages) AS messages,
                (SELECT count(*) FROM agents) AS agents, (SELECT count(*) FROM tasks) AS tasks,
                (SELECT count(*) FROM tasks WHERE state <> 'done') AS active_tasks,
                (SELECT count(*) FROM decisions) AS decisions,
                (SELECT count(*) FROM claims WHERE released_at IS NULL) AS claims");
        }

        static string Required(Map input, string key, int max)
        {
            var value = input.Text(key).Trim();
            if (value.Length == 0 || value.Length > max || value.Contains('\0'))
                throw new ArgumentException(key + " 需要 1–" + max + " 个字符。");
            return value;
        }

        static int Limit(Map input, int fallback)
        {
            int limit = input.Number("limit", fallback);
            if (limit < 1 || limit > 200) throw new ArgumentException("每次可读取 1–200 条记录。");
            return limit;
        }

        string Identify(Map request, bool browser)
        {
            string name = browser ? "web" : names.Login(Required(request, "agent", MemberId.MaxLength));
            Paths.CheckName(name, true);
            if (!browser && (Paths.Same(name, "web") || Paths.Same(name, CodexLink.Admin)))
                throw new ArgumentException("这是房间专用用户名。");
            string hash = browser ? "web" : Shared.Digest(Required(request, "token", 128));
            var found = db.One("SELECT name,token_hash,last_seen FROM agents WHERE name = ?", name);
            long now = Shared.Now;
            if (found == null)
            {
                if (!browser) MemberId.Parse(names.Display(name));
                db.Query("INSERT INTO agents(name,token_hash,created_at,last_seen) VALUES(?,?,?,?)", name, hash, now, now);
                IndexMember(name);
                revision++;
            }
            else
            {
                if (found.Text("token_hash") != hash) throw new InvalidOperationException("成员令牌不匹配，请恢复原令牌或更换用户名。");
                name = found.Text("name");
                if (now - (long)found["last_seen"] > 15000)
                {
                    db.Query("UPDATE agents SET last_seen = ? WHERE name = ?", now, name);
                    revision++;
                }
            }
            return name;
        }

        public Map Execute(Map request, bool browser = false)
        {
            string op = request.Text("op");
            if (op == "invite.catalog" && browser) return InvitationCatalog();
            if (op == "ag.take" && !browser && request.Flag("wait")) delegateReady.WaitOne(4200);
            lock (sync)
            {
                if (closed) throw new IOException("房间正在关闭。");
                var result = new Map();
                if (op == "board" || op == "request.cancel" || op == "invite.add" || op == "post" ||
                    op.StartsWith("admin.") || op.StartsWith("ag.") || op == "invite.accept")
                    ExpireRequests();
                switch (op)
                {
                    case "status":
                        result["ping"] = ping;
                        result["stats"] = Stats();
                        break;
                    case "board":
                        result["revision"] = revision;
                        if (request.Number("revision", -1) == revision) break;
                        result["ping"] = ping;
                        result["stats"] = Stats();
                        result["messages"] = Tail(80, 0);
                        result["tasks"] = Tasks();
                        result["decisions"] = Decisions();
                        result["agents"] = Agents();
                        result["claims"] = Claims();
                        AddRoutingStatus(result);
                        break;
                    case "invite.add":
                    case "request.cancel":
                        if (!browser) throw new ArgumentException("请从房间看板提交。");
                        if (op == "invite.add") result["request"] = Invite(request);
                        else CancelRequest(request.Number("id"));
                        break;
                    case "admin.reload":
                    case "admin.status":
                    case "admin.test":
                    case "admin.mcp":
                    case "admin.hello":
                    case "ag.take":
                    case "ag.failed":
                    case "invite.accept":
                        if (browser) throw new ArgumentException("仅限本机客户端。");
                        return LocalRequest(op, request);
                    case "readme": result["readme"] = RoomDocs.ReadGuide(room); break;
                    case "agent.list": result["agents"] = Agents(); break;
                    case "claim.list": result["claims"] = Claims(); break;
                    case "decision.list": result["decisions"] = Decisions(); break;
                    case "task.list": result["tasks"] = Tasks(); break;
                    case "tail":
                        result["messages"] = Tail(Limit(request, 20), request.Number("before"));
                        break;
                    case "search":
                        string keyword = Required(request, "query", 200);
                        string term = keyword.Length > 1 && keyword[0] == '@' ? keyword.Substring(1) : keyword;
                        result["messages"] = db.Query(@"WITH matches AS (
                                SELECT login,handle FROM member_labels WHERE
                                instr(lower(handle), lower(?1)) > 0 OR instr(lower(title), lower(?1)) > 0)
                            SELECT * FROM (SELECT * FROM messages WHERE instr(lower(body),lower(?2)) > 0
                            OR instr(lower(agent),lower(?2)) > 0 OR agent IN (SELECT login FROM matches)
                            OR (instr(body,'@') > 0 AND EXISTS (SELECT 1 FROM matches WHERE
                                instr(lower(body),'@' || lower(login)) > 0 OR instr(lower(body),'@' || lower(handle)) > 0))
                            ORDER BY id DESC LIMIT ?3) ORDER BY id", term, keyword, Limit(request, 80));
                        break;
                    default:
                        // All authenticated mutations and cursor updates are serialized together.
                        db.Query("BEGIN IMMEDIATE");
                        try
                        {
                            string agent = Identify(request, browser);
                            if (op == "read") Read(request, agent, result);
                            else
                            {
                                var item = Update(op, request, agent);
                                result["item"] = item;
                                if (browser && op == "post") RouteMention(item, request.Flag("manage"), result);
                                revision++;
                            }
                            db.Query("COMMIT");
                        }
                        catch
                        {
                            db.Query("ROLLBACK");
                            throw;
                        }
                        break;
                }
                names.Present(result);
                return result;
            }
        }

        List<Map> Tail(int limit, int before)
        {
            return db.Query(@"SELECT * FROM (SELECT * FROM messages WHERE (? = 0 OR id < ?)
                ORDER BY id DESC LIMIT ?) ORDER BY id", before, before, limit);
        }

        List<Map> Tasks() { return db.Query("SELECT * FROM tasks ORDER BY (state = 'done'), updated_at DESC, id DESC LIMIT 200"); }
        List<Map> Agents() { return db.Query("SELECT name,created_at,last_seen,cursor FROM agents ORDER BY last_seen DESC LIMIT 200"); }
        List<Map> Decisions() { return db.Query("SELECT * FROM decisions ORDER BY id DESC LIMIT 200"); }
        List<Map> Claims() { return db.Query("SELECT * FROM claims WHERE released_at IS NULL ORDER BY id DESC"); }

        void Read(Map req, string agent, Map result)
        {
            int cursor = db.One("SELECT cursor FROM agents WHERE name = ?", agent).Number("cursor");
            int since = req.Number("since", cursor);
            if (since < 0) throw new ArgumentException("since 不能小于 0。");
            int limit = Limit(req, 100);
            List<Map> messages;
            if (req.Flag("mentions"))
            {
                string current = names.Display(agent);
                messages = new List<Map>();
                while (messages.Count < limit)
                {
                    var page = db.Query(@"SELECT * FROM messages WHERE id > ? AND
                        (instr(lower(body),lower(?)) > 0 OR instr(lower(body),lower(?)) > 0)
                        ORDER BY id LIMIT 100", since, "@" + agent, "@" + current);
                    messages.AddRange(page.Where(m => MemberId.Mention.Matches(m.Text("body")).Cast<Match>()
                        .Any(mention => Paths.Same(names.Login(mention.Groups[1].Value), agent))).Take(limit - messages.Count));
                    if (page.Count < 100) break;
                    since = page.Last().Number("id");
                }
            }
            else messages = db.Query("SELECT * FROM messages WHERE id > ? ORDER BY id LIMIT ?", since, limit);
            if (!req.Flag("peek") && messages.Count > 0 && messages.Last().Number("id") > cursor)
            {
                cursor = messages.Last().Number("id");
                db.Query("UPDATE agents SET cursor = ? WHERE name = ?", cursor, agent);
                revision++;
            }
            result["messages"] = messages;
            result["cursor"] = cursor;
        }

        Map Update(string op, Map req, string agent)
        {
            long now = Shared.Now;
            int id = req.Number("id");
            switch (op)
            {
                case "post":
                    string kind = req.Text("kind", "msg"), body = Required(req, "body", 8000);
                    if (!Kinds.Contains(kind)) throw new ArgumentException("未知消息类型。");
                    db.Query("INSERT INTO messages(agent,kind,body,created_at) VALUES(?,?,?,?)", agent, kind, body, now);
                    var message = db.One("SELECT * FROM messages WHERE id = ?", db.LastId);
                    if (kind == "decision") AddDecision(agent, "来自消息 #" + message["id"], body, now);
                    return message;
                case "decision.add":
                    return AddDecision(agent, Required(req, "title", 160), Required(req, "body", 8000), now);
                case "task.add":
                    string description = req.Text("desc").Trim();
                    if (description.Length > 4000 || description.Contains('\0')) throw new ArgumentException("任务说明过长或含无效字符。");
                    db.Query("INSERT INTO tasks(title,description,creator,created_at,updated_at) VALUES(?,?,?,?,?)",
                        Required(req, "title", 160), description, agent, now, now);
                    return db.One("SELECT * FROM tasks WHERE id = ?", db.LastId);
                case "task.claim":
                case "task.update":
                    Map task = db.One("SELECT * FROM tasks WHERE id = ?", id);
                    if (task == null) throw new ArgumentException("任务不存在。");
                    string owner = task.Text("owner");
                    if (op == "task.claim")
                    {
                        if (task.Text("state") == "done") throw new InvalidOperationException("该任务已完成。");
                        if (owner.Length > 0 && owner != agent) throw new InvalidOperationException("已由 " + names.Display(owner) + " 认领。");
                        db.Query("UPDATE tasks SET owner = ?, state = 'doing', updated_at = ? WHERE id = ?", agent, now, id);
                    }
                    else
                    {
                        string state = req.Text("state");
                        if (!States.Contains(state)) throw new ArgumentException("任务状态可选 todo、doing、blocked、done。");
                        if (owner.Length > 0 && owner != agent && task.Text("creator") != agent &&
                            agent != "web" && agent != CodexLink.Admin)
                            throw new InvalidOperationException("任务由 " + names.Display(owner) + " 负责。");
                        db.Query("UPDATE tasks SET state = ?, updated_at = ? WHERE id = ?", state, now, id);
                    }
                    return db.One("SELECT * FROM tasks WHERE id = ?", id);
                case "claim":
                    string pattern = Required(req, "pattern", 512).Replace('\\', '/');
                    foreach (Map active in Claims())
                    {
                        string other = active.Text("pattern");
                        if (!Paths.Same(pattern, other) && !Matches(pattern, other) && !Matches(other, pattern)) continue;
                        if (active.Text("agent") == agent && Paths.Same(pattern, other)) return active;
                        if (active.Text("agent") != agent)
                            throw new InvalidOperationException(other + " 已由 " + names.Display(active.Text("agent")) + " 占用。");
                    }
                    db.Query("INSERT INTO claims(agent,pattern,created_at) VALUES(?,?,?)", agent, pattern, now);
                    return db.One("SELECT * FROM claims WHERE id = ?", db.LastId);
                case "claim.release":
                    var claim = db.One("SELECT * FROM claims WHERE id = ? AND released_at IS NULL", id);
                    if (claim == null || claim.Text("agent") != agent) throw new InvalidOperationException("只能释放自己正在占用的文件。");
                    db.Query("UPDATE claims SET released_at = ? WHERE id = ?", now, id);
                    return db.One("SELECT * FROM claims WHERE id = ?", id);
                default: throw new ArgumentException("未知操作：" + op);
            }
        }

        static bool Matches(string pattern, string path)
        {
            if (path.IndexOfAny(new[] { '*', '?' }) >= 0) return false;
            string expr = Regex.Escape(pattern).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
            return Regex.IsMatch(path, @"\A" + expr + @"\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }

        Map AddDecision(string agent, string title, string body, long now)
        {
            db.Query("INSERT INTO decisions(agent,title,body,created_at) VALUES(?,?,?,?)", agent, title, body, now);
            return db.One("SELECT * FROM decisions WHERE id = ?", db.LastId);
        }

        public void Dispose()
        {
            lock (sync) { closed = true; delegateReady.Set(); db.Dispose(); }
        }
    }
}
