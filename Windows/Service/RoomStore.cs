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
        readonly CodexBridge bridge;
        readonly Room room;
        readonly Map ping;
        public string BoardIdentity { get { return Shared.Digest(room.id + "\n" + room.Home.ToUpperInvariant()); } }
        int revision;
        bool closed;

        public RoomStore(Room room, int port, int pid)
        {
            this.room = room;
            names = new MemberNames(room);
            db = new Database(room);
            try
            {
                var backup = BeforeBoardUpgrade();
                if (!db.Query("PRAGMA table_info(agents)").Any(c => c.Text("name") == "removed_at"))
                    db.Query("ALTER TABLE agents ADD COLUMN removed_at INTEGER");
                foreach (string target in names.Targets)
                    if (db.One("SELECT name FROM agents WHERE name = ?", target) != null)
                        throw new InvalidDataException("用户名已存在，不能将其他成员映射到 " + target + "。");
                // Search the labels actually shown on the board, including users whose
                // original login is still used in messages. Rebuild on every restart.
                db.Query("CREATE TEMP TABLE member_labels(login TEXT PRIMARY KEY COLLATE NOCASE, handle TEXT, title TEXT)");
                foreach (var row in db.Query("SELECT name FROM agents")) IndexMember(row.Text("name"));
                InitializeAliases();
                InitializeAttachments();
                InitializeActivity();
                InitializeCardActions();
                InitializeFileExchanges();
                InitializeWorkDirectories();
                InitializeRouting();
                InitializeHistory(backup);
                bridge = new CodexBridge(room, () => { lock (sync) if (!closed) revision++; },
                    db.Query("SELECT workspace FROM room_channels WHERE client='codex'").Select(row => row.Text("workspace")).ToList());
            }
            catch { db.Dispose(); throw; }
            ping = new Map { { "home", room.Home }, { "name", room.name }, { "pid", pid }, { "web_port", port },
                { "started_at", Shared.Now / 1000.0 }, { "version", Shared.Version } };
        }

        void IndexMember(string login)
        {
            string handle = names.Display(login);
            string title = "用户";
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
                (SELECT count(*) FROM agents WHERE removed_at IS NULL) AS agents, (SELECT count(*) FROM tasks) AS tasks,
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

        string Identify(Map request, bool browser, bool acceptedInvite = false)
        {
            string name = browser ? "web" : names.Login(Required(request, "agent", MemberId.MaxLength));
            Paths.CheckName(name, true);
            if (!browser && (Paths.Same(name, "web") || Paths.Same(name, CodexLink.Admin)))
                throw new ArgumentException("这是房间专用用户名。");
            string hash = browser ? "web" : Shared.Digest(Required(request, "token", 128));
            var found = db.One("SELECT name,token_hash,last_seen,removed_at FROM agents WHERE name = ?", name);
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
                if (found.Text("removed_at") != "")
                {
                    if (!acceptedInvite) throw new InvalidOperationException("你已被移出房间，请先重新接受邀请。");
                    db.Query(@"UPDATE agents SET removed_at=NULL,created_at=?,last_seen=?,
                        cursor=(SELECT COALESCE(max(id),0) FROM messages) WHERE name=?", now, now, name);
                    revision++;
                }
                else if (now - (long)found["last_seen"] > 15000)
                {
                    db.Query("UPDATE agents SET last_seen = ? WHERE name = ?", now, name);
                    revision++;
                }
            }
            return name;
        }

        public Map Execute(Map request, bool browser = false, List<Map> files = null)
        {
            string op = request.Text("op");
            if (op == "sftp.pull" && !browser) return ReceiveSftp(request);
            if (op == "workspaces.sftp" && browser && request.Flag("enabled"))
            {
                // Verify the local known_hosts entry outside the room lock.
                string primary = request.Text("primary");
                CheckProjectRoot(primary);
                SftpTransport.KnownKey(SftpRoute.From(request.Child("route"), primary));
            }
            if (op == "invite.catalog" && browser)
            {
                if (request.Flag("directory")) return InvitationDirectory();
                return InvitationCatalog(request.Flag("external"), request.Flag("refresh"), null, true, request.Flag("ssh"));
            }
            if (op == "ag.take" && !browser && request.Flag("wait")) delegateReady.WaitOne(4200);
            lock (sync)
            {
                if (closed) throw new IOException("房间正在关闭。");
                if (browser && op == "post" && request.Text("alias_version") != "" &&
                    request.Text("alias_version") != AliasVersion(AliasTargets()))
                    throw new InvalidOperationException("成员或别名已在其他窗口变更，消息未发送。请重新核对收件人。");
                var result = new Map();
                string historyReader = null;
                if (op == "board" || op == "agent.list" || op == "admin.status") ExpireActivity();
                if (op == "board" || op == "admin.status") MonitorCodex();
                if (op == "board" || op == "request.cancel" || op == "invite.add" || op == "post" || op.StartsWith("task.") ||
                    op.StartsWith("admin.") || op.StartsWith("ag.") || op.StartsWith("discussion.") || op == "invite.accept")
                    ExpireRequests();
                switch (op)
                {
                    case "command.review":
                        if (!browser) throw new ArgumentException("仅限本机用户查看临时项目会话的命令。");
                        OpenCommandReview(request);
                        break;
                    case "usage.read":
                        if (!browser) throw new ArgumentException("仅供本机用户查看。");
                        ExpireAdminHealth(Shared.Now);
                        return AccountUsage(request.Text("client"));
                    case "status":
                        result["ping"] = ping;
                        result["stats"] = Stats();
                        result["client_sync"] = ClientSyncStatus();
                        break;
                    case "mention.read":
                        if (!browser) throw new ArgumentException("仅供本机用户操作。");
                        ReadMentions(request);
                        break;
                    case "board":
                        result["revision"] = revision;
                        if (request.Number("revision", -1) == revision) break;
                        result["ping"] = ping;
                        result["stats"] = Stats();
                        // Messages are append-only. A receipt, task edit or
                        // presence change need not resend the conversation.
                        int after = browser ? request.Number("after") : 0;
                        result["messages"] = after > 0
                            ? db.Query(@"SELECT * FROM (SELECT * FROM messages WHERE id>?
                                ORDER BY id DESC LIMIT 80) ORDER BY id", after) : Tail(80, 0);
                        if (after > 0) result["after"] = after;
                        result["activity"] = Activity();
                        result["tasks"] = Tasks(browser ? "*" : "");
                        if (browser)
                        {
                            result["seen_mentions"] = SeenMentions();
                            result["task_sync"] = TaskDeliveryStatus();
                            result["board_history"] = HistorySummary();
                            result["admin_policy"] = AdminPolicy();
                            result["settings"] = Preferences();
                            result["admin_reviews"] = PendingAdminReviews();
                            result["workspaces"] = WorkspaceSettings();
                            var aliasTargets = AliasTargets();
                            result["aliases"] = aliasTargets.Select(t => t.Public()).ToList();
                            result["alias_version"] = AliasVersion(aliasTargets);
                        }
                        result["decisions"] = Decisions(browser ? "*" : "");
                        result["agents"] = Agents();
                        result["claims"] = Claims();
                        AddRoutingStatus(result);
                        break;
                    case "board.archive":
                    case "board.preview":
                    case "board.sync":
                    case "board.review":
                        if (!browser) throw new ArgumentException("请由用户从任务或决策看板操作。");
                        if (op == "board.archive") return ArchiveNow();
                        if (op == "board.review") return ReviewSuggestion(request);
                        return op == "board.preview" ? FullPreview(request) : StartFullSync(request);
                    case "room.settings":
                        if (!browser) throw new ArgumentException("请在房间设置中操作。");
                        result["settings"] = ChangePreferences(request, request.Number("version"));
                        break;
                    case "admin.confirm":
                        if (!browser) throw new ArgumentException("请在房间中核对操作。");
                        return ConfirmAdminReview(request);
                    case "member.alias":
                        if (!browser) throw new ArgumentException("成员别名只能由本机用户在看板中设置。");
                        return SaveAlias(request);
                    case "workspaces.save":
                        if (!browser) throw new ArgumentException("仅本机用户可从看板设置工作目录。");
                        return SaveWorkDirectories(request);
                    case "workspaces.access":
                    case "workspaces.sftp":
                        if (!browser) throw new ArgumentException("仅本机用户可从成员页调整项目写入授权。");
                        return SetProjectAccess(request, op == "workspaces.sftp");
                    case "workbench.link":
                    case "workbench.unlink":
                    case "workbench.check":
                        if (!browser) throw new ArgumentException("请在本机成员页管理工作台联系。");
                        return ConfigureWorkbench(op, request);
                    case "admin.directory":
                        if (!browser) throw new ArgumentException("请从房间看板确认同步。");
                        result["request"] = RequestDirectorySync(request);
                        break;
                    case "admin.policy":
                        if (!browser) throw new ArgumentException("仅限本机用户调整管理员权限。");
                        return SaveAdminPolicy(request);
                    case "request.retry.preview":
                    case "request.retry":
                        if (!browser) throw new ArgumentException("仅本机用户可从看板再次发送。");
                        return RetryDelivery(request, op == "request.retry");
                    case "invite.add":
                    case "request.cancel":
                        if (!browser) throw new ArgumentException("请从房间看板提交。");
                        if (op == "invite.add") result["request"] = Invite(request);
                        else CancelRequest(request.Number("id"));
                        break;
                    case "admin.upgrade":
                        result["request"] = RequestListenerUpgrade();
                        break;
                    case "invite.verify":
                        ExpireRequests();
                        int verification = request.Number("id");
                        result["request"] = browser && db.One("SELECT id FROM room_jobs WHERE id=? AND client='codex'", verification) != null
                            ? VerifyDesktopInvitation(verification, request.Flag("align"))
                            : VerifyInvitation(verification, browser && request.Flag("align"));
                        break;
                    case "admin.reload":
                    case "admin.resume":
                    case "admin.profile":
                    case "admin.status":
                    case "admin.test":
                    case "admin.mcp":
                    case "admin.hello":
                    case "ag.take":
                    case "ag.heartbeat":
                    case "ag.started":
                    case "ag.activity":
                    case "ag.failed":
                    case "ag.usage":
                    case "ag.delivery":
                    case "ag.result":
                    case "invite.accept":
                        if (browser) throw new ArgumentException("仅限本机客户端。");
                        return LocalRequest(op, request);
                    case "attachment":
                        if (browser) throw new ArgumentException("请通过附件链接下载。");
                        result["attachment"] = Attachment(Required(request, "file", 32));
                        break;
                    case "readme": result["readme"] = RoomDocs.ReadGuide(room); break;
                    case "agent.list": result["agents"] = Agents(); break;
                    case "claim.list": result["claims"] = Claims(); break;
                    case "message":
                        if (request.Number("id") <= 0) throw new ArgumentException("需要消息编号。");
                        if (!browser && request.ContainsKey("agent"))
                        {
                            historyReader = Identify(request, false);
                            LimitMemberLookup(historyReader, request.Number("id"));
                        }
                        result["messages"] = db.Query("SELECT * FROM messages WHERE id=?", request.Number("id"));
                        break;
                    case "task.context":
                        if (!browser) throw new ArgumentException("请从任务板预览派发内容。");
                        result["decisions"] = PreviewDecisions(request);
                        break;
                    case "task.list":
                    case "decision.list":
                        string access = request.ContainsKey("agent") ? BoardKey(Identify(request, false)) : "";
                        if (op == "task.list") result["tasks"] = Tasks(access);
                        else result["decisions"] = Decisions(access);
                        break;
                    case "tail":
                        result["messages"] = Tail(browser ? Limit(request, 20) : Math.Min(12, Limit(request, 6)), request.Number("before"));
                        break;
                    case "search":
                        string keyword = Required(request, "query", 200);
                        string term = keyword.Length > 1 && keyword[0] == '@' ? keyword.Substring(1) : keyword;
                        result["messages"] = db.Query(@"WITH matches AS (
                                SELECT login,handle FROM member_labels WHERE
                                instr(lower(handle), lower(?1)) > 0 OR instr(lower(title), lower(?1)) > 0
                                OR instr(?4, ',' || login || ',') > 0
                                UNION SELECT 'RoomAdmin','RoomAdmin' WHERE instr(?4, ',RoomAdmin,') > 0
                                UNION SELECT 'AntigravityRoomAdmin','AntigravityRoomAdmin' WHERE instr(?4, ',AntigravityRoomAdmin,') > 0)
                            SELECT * FROM (SELECT * FROM messages WHERE instr(lower(body),lower(?2)) > 0
                            OR instr(lower(agent),lower(?2)) > 0 OR agent IN (SELECT login FROM matches)
                            OR id IN (SELECT message_id FROM room_attachments WHERE instr(lower(filename),lower(?2))>0)
                            OR (instr(body,'@') > 0 AND EXISTS (SELECT 1 FROM matches WHERE
                                instr(lower(body),'@' || lower(login)) > 0 OR instr(lower(body),'@' || lower(handle)) > 0))
                            ORDER BY id DESC LIMIT ?3) ORDER BY id", term, keyword, browser ? Limit(request, 80) : Math.Min(12, Limit(request, 6)), browser ? AliasSearch(term) : "");
                        break;
                    default:
                        // All authenticated mutations and cursor updates are serialized together.
                        db.Query("BEGIN IMMEDIATE");
                        try
                        {
                            string agent = Identify(request, browser);
                            if (op == "task.dispatch" || op == "task.sync" || (browser && op == "task.add"))
                            {
                                if (!browser) throw new ArgumentException("派发或立即同步任务需要用户从看板发起。");
                                BoardTask(op, request, result, true);
                                revision++;
                            }
                            else if (op == "card.group")
                            {
                                result["item"] = GroupCard(request, agent);
                                revision++;
                            }
                            else if (op == "decision.review")
                            {
                                if (!browser) throw new ArgumentException("决策确认与归档仅限看板用户。");
                                result["item"] = ReviewDecision(request);
                                revision++;
                            }
                            else if (op == "read") Read(request, agent, result);
                            else if (op == "ask" || op == "discuss" || op == "answers" || op == "peers")
                            {
                                if (browser) throw new ArgumentException("请使用成员本人的客户端。");
                                MemberTool(op, agent, request, result);
                            }
                            else if (op == "discussion.read" || op == "discussion.reply")
                            {
                                if (browser) throw new ArgumentException("仅限受邀讨论成员。");
                                Discuss(op, agent, request, result);
                            }
                            else if (op == "presence")
                            {
                                if (browser) throw new ArgumentException("仅成员客户端可更新状态。");
                                result["activity"] = MemberActivity(agent, request.Text("activity"), request);
                            }
                            else
                            {
                                var item = Update(op, request, agent, files != null);
                                if (files != null) SaveAttachments(item.Number("id"), files);
                                result["item"] = item;
                                if (!browser && op == "post") MemberActivity(agent, "idle");
                                if (browser && op == "post")
                                {
                                    var selection = request.ContainsKey("speakers") ? request["speakers"] as System.Collections.IList : null;
                                    if (request.Text("discussion", "none") != "none" || request.Number("rounds") != 0 ||
                                        (selection != null && selection.Count > 0)) StartDiscussion(item, request, result, fromPanel: true);
                                    else RouteMention(item, request, result);
                                }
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
                if (result.ContainsKey("messages"))
                {
                    var messages = (List<Map>)result["messages"];
                    if (!browser && (op == "tail" || op == "search")) LimitHistory(messages, true);
                    AttachSources(messages);
                    WithAttachments(messages);
                    if (!browser && request.ContainsKey("agent") && (op == "tail" || op == "search"))
                        historyReader = Identify(request, false);
                    if (historyReader != null && !request.Flag("peek"))
                    {
                        // Only complete originals returned to this member count.
                        // No cursor advancement, implicit ancestors or thinking.
                        foreach (var message in messages)
                            if (!Paths.Same(message.Text("agent"), historyReader)) MarkRead(message.Number("id"), historyReader, context: true);
                    }
                    if (browser) AttachCardFeedback(messages);
                    if (browser)
                    {
                        ReplyPreviews(messages);
                        AddReceipts(messages, request, result);
                    }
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

        List<Map> Agents()
        {
            var agents = db.Query(@"SELECT a.name,a.created_at,a.last_seen,a.cursor,
                (SELECT max(message_id) FROM room_receipts r WHERE r.reader=a.name) AS last_read,
                i.message_id AS introduction_id,i.context AS initial_context,i.responsibility,
                f.focus AS confirmed_focus,f.message_id AS confirmation_id,
                CASE WHEN j.note<>'' THEN 1 ELSE 0 END AS assigned
                FROM agents a LEFT JOIN room_introductions i ON i.reader=a.name
                LEFT JOIN room_jobs j ON j.id=i.job_id LEFT JOIN room_channels c ON c.reader=a.name
                LEFT JOIN room_responsibilities f ON f.reader=c.reader AND f.fingerprint=c.fingerprint
                WHERE a.removed_at IS NULL ORDER BY a.last_seen DESC LIMIT 200");
            foreach (var agent in agents) agent["activity"] = MemberState(agent.Text("name"));
            return agents;
        }
        List<Map> Claims() { return db.Query("SELECT * FROM claims WHERE released_at IS NULL ORDER BY id DESC"); }

        bool DirectedTo(Map message, string agent)
        {
            if (message.Text("roster") != "") return message.Text("roster").Split(',').Any(reader => Paths.Same(reader, agent));
            if (message.Text("agent") == "web")
            {
                // Only the explicit roster counts for a task. Additional
                // mentions in a task description, assignment or admin request
                // are not recipients of the current instruction.
                if (MemberId.Mention.Matches(message.Text("body")).Cast<Match>()
                    .Any(m => Paths.Same(m.Groups[1].Value, CodexLink.Admin))) return false;
            }
            return Paths.Same(message.Text("reply_author"), agent) ||
                MemberId.Mention.Matches(message.Text("body")).Cast<Match>()
                .Any(m => MemberId.Broadcast(m.Groups[1].Value) || Paths.Same(names.Login(m.Groups[1].Value), agent));
        }

        void Read(Map req, string agent, Map result)
        {
            int cursor = db.One("SELECT cursor FROM agents WHERE name = ?", agent).Number("cursor");
            int since = req.Number("since", cursor);
            if (since < 0) throw new ArgumentException("since 不能小于 0。");
            int limit = Math.Min(20, Limit(req, 8));
            List<Map> messages;
            if (req.Flag("mentions"))
            {
                messages = new List<Map>();
                while (messages.Count < limit)
                {
                    var page = db.Query(@"SELECT m.*,p.agent AS reply_author,
                        (SELECT group_concat(j.note, ',') FROM room_jobs j WHERE j.source=m.id AND j.category='discussion') AS roster
                        FROM messages m
                        LEFT JOIN messages p ON p.id=m.reply_to WHERE m.id > ? AND m.agent<>? COLLATE NOCASE AND
                        (instr(m.body,'@') > 0 OR instr(m.body,'＠') > 0 OR p.agent=? COLLATE NOCASE)
                        ORDER BY m.id LIMIT 100", since, agent, agent);
                    messages.AddRange(page.Where(m => DirectedTo(m, agent)).Take(limit - messages.Count));
                    if (page.Count < 100) break;
                    since = page.Last().Number("id");
                }
                foreach (var message in messages) { message.Remove("reply_author"); message.Remove("roster"); }
            }
            else messages = db.Query("SELECT * FROM messages WHERE id > ? ORDER BY id LIMIT ?", since, limit);
            LimitHistory(messages, false);
            if (messages.Count > 0)
            {
                ManualTaskUpdates(agent, result, req.Flag("peek"));
                ManualDecisionUpdates(agent, messages, result);
            }
            if (!req.Flag("peek") && messages.Count > 0)
            {
                var received = new List<int>();
                foreach (var message in messages)
                    if (!Paths.Same(message.Text("agent"), agent))
                    {
                        int id = message.Number("id");
                        MarkRead(id, agent, context: true);
                        if (req.Flag("thinking"))
                        {
                            MarkProcessing(id, agent);
                            received.Add(id);
                        }
                    }
                if (messages.Last().Number("id") > cursor)
                {
                    cursor = messages.Last().Number("id");
                    db.Query("UPDATE agents SET cursor = ? WHERE name = ?", cursor, agent);
                    revision++;
                }
                if (received.Count != 0) MemberActivity(agent, "thinking", req, received.ToArray());
            }
            result["messages"] = messages;
            result["cursor"] = cursor;
        }

        Map Update(string op, Map req, string agent, bool hasFiles = false, bool nativeReply = false, bool peerQuestion = false)
        {
            long now = Shared.Now;
            int id = req.Number("id");
            switch (op)
            {
                case "post":
                    string kind = req.Text("kind", "msg");
                    string body = hasFiles && req.Text("body") == "" ? "" : Required(req, "body", nativeReply ? 32000 : 8000);
                    if (kind == "task" && agent == "web")
                    {
                        if (!req.ContainsKey("speakers") || !(req["speakers"] is System.Collections.IList) ||
                            ((System.Collections.IList)req["speakers"]).Count == 0)
                            throw new ArgumentException("请为任务选择已关联的执行者。");
                    }
                    else if (kind == "greeting")
                    {
                        if (agent == "web" || nativeReply || req.ContainsKey("reply_to") || body.Length > 360)
                            throw new ArgumentException("入房问候仅限受邀成员本人发送，不引用消息，最多 360 字。");
                        if (db.One("SELECT message_id FROM room_introductions WHERE reader=? AND message_id IS NOT NULL", agent) != null)
                            throw new InvalidOperationException("本次入房已经发送过问候。");
                        if (!Regex.IsMatch(body, @"^[@＠](?:所有人|全员|all\b)", RegexOptions.IgnoreCase)) body = "@所有人 " + body;
                    }
                    else if (!Kinds.Contains(kind)) throw new ArgumentException("未知消息类型。");
                    int parent = req.Number("reply_to");
                    if (req.ContainsKey("reply_to") && (parent <= 0 || db.One("SELECT id FROM messages WHERE id=?", parent) == null))
                        throw new ArgumentException("回复的消息不在当前房间中。");
                    db.Query("INSERT INTO messages(agent,kind,body,created_at,reply_to) VALUES(?,?,?,?,?)",
                        agent, kind, body, now, parent == 0 ? null : (object)parent);
                    var message = db.One("SELECT * FROM messages WHERE id = ?", db.LastId);
                    if (kind == "greeting")
                    {
                        db.Query(@"INSERT OR IGNORE INTO room_introductions(reader,job_id,message_id,context,responsibility)
                            VALUES(?,NULL,?,'','')", agent, message.Number("id"));
                        db.Query(@"UPDATE room_introductions SET message_id=?,alignment_id=0
                            WHERE reader=? AND message_id IS NULL", message.Number("id"), agent);
                    }
                    if (!peerQuestion && parent > 0 && agent != "web" && kind != "status" &&
                        !Paths.Same(db.One("SELECT agent FROM messages WHERE id=?", parent).Text("agent"), agent))
                        MarkAnswered(parent, agent, message.Number("id"));
                    if (kind == "decision") AddDecision(agent, "来自消息 #" + message["id"], body, now,
                        message.Number("id"), parent > 0 ? parent : message.Number("id"));
                    return message;
                case "decision.add":
                    return AddDecision(agent, Required(req, "title", 160), Required(req, "body", 8000), now,
                        0, 0, SharedTask(req), agent == "web" ? DecisionScope(req) : "related", PersonalKey(req, agent), BoardGroup(req));
                case "decision.revise":
                    return ReviseDecision(req, agent);
                case "decision.vote":
                    return MemberVote(req, agent);
                case "task.contribute":
                    return Contribute(req, agent);
                case "task.progress":
                    return MemberProgress(req, agent);
                case "task.add":
                    string description = req.Text("desc").Trim();
                    if (description.Length > 4000 || description.Contains('\0')) throw new ArgumentException("任务说明过长或含无效字符。");
                    db.Query("INSERT INTO tasks(title,description,creator,created_at,updated_at) VALUES(?,?,?,?,?)",
                        Required(req, "title", 160), description, agent, now, now);
                    int created = (int)db.LastId;
                    SetTaskBoard(created, req, agent);
                    return db.One(TaskColumns + "WHERE t.id=?", created);
                case "task.claim":
                case "task.update":
                    RequireTaskAccess(id, agent);
                    Map task = db.One(TaskColumns + "WHERE t.id=?", id);
                    if (agent != "web" && agent != CodexLink.Admin && !req.ContainsKey("version"))
                        throw new InvalidOperationException("请先读取任务卡并带上最新 version。");
                    if (task == null) throw new ArgumentException("任务不存在。");
                    if (req.ContainsKey("version") && req.Number("version") !=
                        db.One("SELECT version FROM room_task_meta WHERE task_id=?", id).Number("version"))
                        throw new InvalidOperationException("任务已更新，请核对最新状态。");
                    string owner = task.Text("owner");
                    if (op == "task.claim")
                    {
                        if (task.Text("state") == "done") throw new InvalidOperationException("该任务已完成。");
                        if (owner == agent) return task;
                        if (owner.Length > 0 && owner != agent) throw new InvalidOperationException("已由 " + (owner == "web" ? "用户" : names.Display(owner)) + " 认领。");
                        db.Query("UPDATE tasks SET owner = ?, state = 'doing', updated_at = ? WHERE id = ?", agent, now, id);
                    }
                    else
                    {
                        string state = req.Text("state");
                        if (!States.Contains(state)) throw new ArgumentException("任务状态可选 todo、doing、blocked、done。");
                        if (agent != "web" && agent != CodexLink.Admin && owner.Length == 0)
                            throw new InvalidOperationException("请先认领，或通过协作记录补充进度。");
                        if (owner.Length > 0 && owner != agent &&
                            agent != "web" && agent != CodexLink.Admin)
                            throw new InvalidOperationException("任务由 " + (owner == "web" ? "用户" : names.Display(owner)) + " 负责。");
                        if (state == task.Text("state")) return task;
                        if (state == "done" && agent != "web" && agent != CodexLink.Admin &&
                            db.One("SELECT task_id FROM room_dispatches WHERE task_id=?", id) != null)
                            throw new InvalidOperationException("已派发任务请先提交结果，等待用户验收。");
                        if (state == "done" && db.One(@"SELECT d.task_id FROM room_dispatches d JOIN room_jobs j
                            ON j.id=d.job_id WHERE d.task_id=? AND j.ended=0", id) != null)
                            throw new InvalidOperationException("这张卡还在执行，请先等待交付或取消本次派发。");
                        db.Query("UPDATE tasks SET state = ?, updated_at = ? WHERE id = ?", state, now, id);
                    }
                    ProgressEntry(id, 0, agent, op == "task.claim" ? "doing" : req.Text("state"),
                        op == "task.claim" ? "已认领" : req.Text("state") == "done" ? "标记完成" : "更新了任务状态");
                    return db.One(TaskColumns + "WHERE t.id=?", id);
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

        public void Dispose()
        {
            lock (sync) { closed = true; delegateReady.Set(); db.Dispose(); }
            bridge.Dispose();
        }
    }
}
