using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        readonly Dictionary<int, Discussion> activeDiscussions = new Dictionary<int, Discussion>();
        readonly List<Discussion> queuedDiscussions = new List<Discussion>();

        string ChannelDigest(string agent, string client, string target, string workspace = "")
        {
            return Shared.Digest(link.key + "|" + agent + "|" + client + "|" + target + (workspace == "" ? "" : "|" + workspace));
        }

        bool Available(Map row)
        {
            if (link == null || row == null) return false;
            string client = row.Text("client"), id = row.Text("target");
            Guid target;
            if (!Guid.TryParseExact(id, "D", out target) || target == Guid.Empty ||
                Paths.Same(id, link.thread) || Paths.Same(id, link.ag_thread)) return false;
            if (client != "codex" && (client != "antigravity" || !link.HasDelegate)) return false;
            return row.Text("fingerprint") == ChannelDigest(row.Text("reader"), client, id, row.Text("workspace"));
        }

        Map Channel(string agent, string target)
        {
            var row = db.One("SELECT * FROM room_channels WHERE reader=? AND target=?", agent, target);
            return Available(row) ? row : null;
        }

        List<Map> Speakers()
        {
            if (link == null) return new List<Map>();
            return db.Query(@"SELECT c.*,coalesce(i.job_id,0) AS membership,
                CASE WHEN j.category='invite' AND j.client='codex' AND j.mode='new' AND j.stage='joined'
                     THEN 1 ELSE 0 END AS created_here FROM room_channels c
                LEFT JOIN room_introductions i ON i.reader=c.reader
                LEFT JOIN room_jobs j ON j.id=i.job_id ORDER BY c.rowid").Where(Available).ToList();
        }

        // Addressing the user message and allowing peer contact are separate.
        // A private assignment has one initial recipient even when discussion is on.
        void StartDiscussion(Map message, Map req, Map result, List<Map> taskRecipients = null, int taskId = 0,
            string writeRoot = null, bool fromPanel = false)
        {
            object roster;
            var selection = req.TryGetValue("speakers", out roster) ? roster as IList : null;
            bool syncTasks = taskRecipients != null && taskId == 0;
            var mentions = taskRecipients == null ?
                MemberId.Mention.Matches(message.Text("body")).Cast<Match>().Select(m => m.Groups[1].Value).ToList() :
                taskRecipients.Select(m => names.Display(m.Text("reader"))).ToList();
            if (mentions.Any(name => Paths.Same(name, CodexLink.Admin)) || req.Flag("manage") || req.Flag("decide"))
                throw new ArgumentException("请将管理请求和成员消息分开发送。");
            int parent = message.Number("reply_to");
            // A caller can explicitly attach originals to a direct handoff.
            // A bare number in the prose never expands into history.
            int[] refs = taskRecipients == null ? SourceIds(req, "refs") : new int[0];
            if (refs.Length > 0)
            {
                int id = message.Number("id");
                if (refs.Any(r => r >= id || r == parent) || parent > 0 &&
                    (refs.Length >= ReferenceLimit || refs.Concat(new[] { parent }).Sum(r => SourceRecord(r).Text("body").Length) > ReferenceChars))
                    throw new ArgumentException("请引用不重复的原文，含回复目标最多 3 条、32000 字。");
                foreach (int source in refs)
                    db.Query("INSERT INTO room_peer_sources(message_id,source) VALUES(?,?)", id, source);
            }
            if (mentions.Count == 0 && parent > 0)
            {
                string author = db.One("SELECT agent FROM messages WHERE id=?", parent).Text("agent");
                if (author != "web") mentions.Add(author);
            }
            bool optional = message.Text("kind") == "msg" && mentions.Count == 0;
            bool group = mentions.Count == 0 || mentions.Any(MemberId.Broadcast);
            var speakers = Speakers();
            var direct = taskRecipients ?? speakers.Where(p => group || mentions.Any(n =>
                Paths.Same(names.Login(n), p.Text("reader")))).ToList();
            if (direct.Count == 0 || selection == null ||
                !direct.Select(p => names.Display(p.Text("reader"))).SequenceEqual(selection.Cast<object>().Select(a => a as string)))
                throw new InvalidOperationException("收件人已变化，请刷新后核对。");
            string mode = req.Text("discussion", "allow");
            if ((mode != "none" && mode != "allow") || req.Number("rounds") != 0)
                throw new InvalidOperationException("讨论设置已更新，请刷新房间。");
            // Direct messages are already addressed and written to the room.
            // A busy recipient must not exhaust another conversation's inbox.
            if (syncTasks) CheckRoomCapacity(direct.Count);
            var directories = syncTasks ? null : direct.ToDictionary(TaskContact, EffectiveWorkPaths);
            Dictionary<string,string> verifiedBindings = null;
            if (!syncTasks && req.ContainsKey("work_bindings"))
            {
                var bindings = req.Child("work_bindings");
                foreach (var person in direct)
                    RequireWorkBinding(person, directories[TaskContact(person)], bindings.Text(names.Display(person.Text("reader"))));
                if (fromPanel && message.Text("agent") == "web")
                    verifiedBindings = direct.ToDictionary(TaskContact, p => bindings.Text(names.Display(p.Text("reader"))));
            }
            var scope = !syncTasks && mode == "allow" && Preferences().Flag("discussion") ?
                new PeerScope(speakers) : null;
            var added = new List<Discussion>();
            try
            {
                foreach (var actor in direct)
                {
                    var session = Delivery(actor, message.Number("id"), syncTasks ? "task_sync" : "direct");
                    session.Optional = optional;
                    session.Parent = parent;
                    session.References = refs;
                    session.Addressees = direct;
                    session.WorkDirectories = directories;
                    session.UserBindings = verifiedBindings;
                    session.WriteRoot = writeRoot;
                    if (fromPanel && !syncTasks && writeRoot == null && message.Text("agent") == "web")
                    {
                        AttachProjectAccess(session);
                        if (session.ProjectGrant != null && taskId == 0 && !req.ContainsKey("work_bindings"))
                            throw new InvalidOperationException("请刷新房间后核对最新的项目写入授权。");
                    }
                    session.Scope = scope;
                    if (message.Text("kind") == "task")
                    {
                        session.FromCard = taskId > 0;
                        session.TaskId = BindTask(session, message, taskId);
                        ProgressEntry(session.TaskId, session.Id, "web", "queued", "已派发，等待成员接收", session.Topic);
                    }
                    if (syncTasks) session.TaskUpdates = (List<Map>)session.Speaker["pending_tasks"];
                    if (!syncTasks) RememberDelivery(session);
                    if (!syncTasks && (session.WriteRoot == null || session.ProjectGrant != null)) SaveInbox(session);
                    added.Add(session);
                }
                queuedDiscussions.AddRange(added);
                BeginNextDiscussion();
                result["request"] = db.One("SELECT " + PublicJob + " FROM room_jobs WHERE id=?", added[0].Id);
                result["optional_reply"] = optional;
                result["queued_count"] = added.Count(queuedDiscussions.Contains);
                revision++;
            }
            catch
            {
                foreach (var item in added) { queuedDiscussions.Remove(item); activeDiscussions.Remove(item.Id); }
                throw;
            }
        }

        void CheckRoomCapacity(int count)
        {
            if (count + Deliveries().Count(d => d.Mode != "direct") > 48)
                throw new InvalidOperationException("等待处理的请求过多，请等待或取消已有请求。");
        }

        Discussion Delivery(Map actor, int topic, string mode)
        {
            long now = Shared.Now;
            db.Query(@"INSERT INTO room_jobs(category,source,client,mode,profile,target,note,manage,stage,detail,created_at,updated_at)
                VALUES('discussion',?,?,?,?, '',?,0,'talk_queued',?,?,?)",
                topic, actor["client"], mode, names.Display(actor.Text("reader")), actor.Text("reader"),
                "等待目标会话空闲。", now, now);
            return new Discussion { Id = (int)db.LastId, Mode = mode, Topic = topic, Members = new List<Map> { actor } };
        }

        // Serialize each native conversation, never an entire group. Peer
        // deliveries can run as soon as they have a free destination.
        bool scheduling, scheduleAgain;
        void BeginNextDiscussion()
        {
            if (closed) return;
            if (scheduling) { scheduleAgain = true; return; }
            scheduling = true;
            scheduleAgain = false;
            try
            {
                // A peer_wait job has yielded the native turn. It must not
                // block new user input or other work for this conversation.
                var occupied = new HashSet<string>(activeDiscussions.Values.SelectMany(s => s.Members)
                    .Select(m => m.Text("target")), StringComparer.OrdinalIgnoreCase);
                foreach (var next in queuedDiscussions.ToArray())
                {
                    if (activeDiscussions.Count >= 48) break;
                    if (next.Members.Any(m => occupied.Contains(m.Text("target")))) continue;
                    var job = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0 AND stage='talk_queued'", next.Id);
                    if (job == null) { queuedDiscussions.Remove(next); continue; }
                    if (next.Alignment && !CurrentMember(next.Speaker))
                    {
                        Finish(job, "cancelled", "成员对话已变更，跳过本次交接。");
                        continue;
                    }
                    if (WaitingForUpdates(next)) continue;
                    if (next.Peer && (!Preferences().Flag("discussion") || next.Origin == null || !CurrentMember(next.Origin)))
                    {
                        Finish(job, "cancelled", "讨论已关闭或发起人已离开。");
                        continue;
                    }
                    queuedDiscussions.Remove(next);
                    activeDiscussions.Add(next.Id, next);
                    try { NextSpeaker(next); }
                    catch (Exception ex) { Finish(job, "failed", Short(ex.Message, 240)); }
                    if (activeDiscussions.ContainsKey(next.Id))
                        foreach (var person in next.Members) occupied.Add(person.Text("target"));
                }
            }
            finally { scheduling = false; }
            // Cancelling the last queued child can make a continuation ready
            // while the current pass is already walking its queue snapshot.
            if (scheduleAgain) BeginNextDiscussion();
        }

        bool IsCurrent(Discussion session, string ticket)
        {
            Discussion current;
            return !closed && activeDiscussions.TryGetValue(session.Id, out current) &&
                current == session && ticket == session.Ticket;
        }

        string TurnLabel(Discussion session)
        {
            if (session.FullSync != null) return "完整同步任务和决策 " + (session.Index + 1) + "/" + session.FullSync.Pages.Count;
            if (session.Synchronizing) return "只读同步任务板";
            if (session.Alignment) return session.Mode == "align_share" ? "补充当前进展" : "接收交接并确认分工";
            if (session.Index != 0) return "接收协作结果，继续工作";
            if (session.Peer) return session.Mode == "ask" ? "收到成员提问" : "参与成员讨论";
            if (session.TaskId > 0) return "执行用户派发的任务";
            return session.Optional ? "普通群消息" : "直接回复用户";
        }

        object TaskInput(int id, bool remote)
        {
            var item = db.One("SELECT id,agent,body FROM messages WHERE id=?", id);
            if (item == null) throw new InvalidOperationException("找不到指令或引用原文。");
            var files = db.Query("SELECT file_id,filename FROM room_attachments WHERE message_id=? ORDER BY rowid", id)
                .Select(f => new { name = f.Text("filename"), path = remote ? null : FileLocation(f.Text("file_id"), f.Text("filename")) }).ToArray();
            return new { id, author = item.Text("agent") == "web" ? "用户" : names.Display(item.Text("agent")),
                text = item.Text("body"), attachments = files };
        }

        void PrepareTaskUpdates(Discussion session)
        {
            if (session.TaskUpdates != null) return;
            if (session.Peer || session.Index > 0) { session.TaskUpdates = new List<Map>(); return; }
            session.TaskUpdates = session.Alignment ? session.Brief.Facts.Rows("tasks").ToList() :
                TaskUpdates(session.Speaker.Text("reader"), TaskContact(session.Speaker), session.TaskId);
        }

        string TaskPrompt(Discussion session)
        {
            PrepareTaskUpdates(session);
            if (session.FullSync != null) return FullSyncPrompt(session);
            if (session.Synchronizing) return TaskSyncPrompt(session);
            if (session.Alignment) return AlignmentPrompt(session);
            PrepareWorkflow(session);
            if (session.Peer) return PeerPrompt(session);
            var instruction = db.One("SELECT agent FROM messages WHERE id=?", session.Topic);
            if (instruction == null || instruction.Text("agent") != "web")
                throw new InvalidOperationException("只有用户本人可以派发任务。");
            return DirectPrompt(session);
        }

        void Acknowledge(Discussion session, Map job)
        {
            if (job.Text("stage") != "talk_wait") return;
            session.NativeQueued = false;
            var actor = session.Speaker.Text("reader");
            MarkRead(session.Topic, actor);
            if (session.Alignment) ReadGreetings(session.Brief, actor);
            if (!session.Synchronizing && session.TaskUpdates != null)
                ReceivedTasks(actor, TaskContact(session.Speaker), session.TaskUpdates);
            if (session.FeedbackMessage > 0)
                feedbackSeen[TaskContact(session.Speaker)] = session.FeedbackMessage;
            AcknowledgeContext(session, actor);
            int parent = session.Parent;
            if (parent > 0 && !Paths.Same(db.One("SELECT agent FROM messages WHERE id=?", parent).Text("agent"), actor))
                MarkRead(parent, actor, context: true);
            db.Query("UPDATE agents SET last_seen=? WHERE name=?", Shared.Now, actor);
            ReceivedDecisions(session);
            if (session.Index == 0) StartCard(session);
            Stage(job, "talk_read", TurnLabel(session) + " · 已接收任务，等待执行结果", session.Ticket);
            job["stage"] = "talk_read";
            NoteInterleavedInput(session);
        }

        void PublishResult(Discussion session, string body, Map result)
        {
            body = body.Trim().Replace("\0", "");
            if (body.Length == 0) throw new InvalidOperationException("本回合没有返回最终答复。");
            string agent = session.Speaker.Text("reader");
            if (!CurrentMember(session.Speaker))
                throw new InvalidOperationException("目标会话已变更。");
            if (session.Synchronizing)
            {
                CompleteTaskSync(session, body, result);
                return;
            }
            if (session.Alignment)
            {
                PublishAlignment(session, body, result);
                return;
            }
            var report = ExtractBoard(session, ref body);
            if (ContinueCollaboration(session, report, body, result)) return;
            body = session.Contribution(body);
            if (body.Length == 0 && !session.Skipped) throw new InvalidOperationException("未收到有效的正文或协作请求。");
            int messageId = 0;
            if (body.Length > 0)
            {
                if (body.Length > 32000) body = Short(body, 31950) + "\n完整结果请在原会话查看。";
                Map item = null;
                Action publish = () => {
                    item = Update("post", new Map { { "kind", "msg" }, { "body", body },
                        { "reply_to", session.ReplyTo } }, agent, false, true);
                    messageId = item.Number("id");
                    db.Query("UPDATE room_jobs SET answer_id=? WHERE id=? AND ended=0", messageId, session.Id);
                    RecordTaskReport(session, report, messageId);
                    RecordBacklog(session, report, messageId);
                    RecordConclusions(session, report, messageId);
                    RecordFileExchange(session, report, messageId);
                };
                // The MCP discussion.reply path already owns a transaction.
                if (result == null) Atomic(publish);
                else publish();
                if (result != null)
                {
                    AttachCardFeedback(new List<Map> { item });
                    result["item"] = item;
                }
            }
            else
            {
                MarkSkipped(session.ReplyTo, agent);
                if (session.TaskId > 0)
                    throw new InvalidOperationException("成员已读但没有返回任务结果，任务已标为受阻。");
                if (result != null) result["skipped"] = true;
            }
            db.Query("UPDATE agents SET last_seen=? WHERE name=?", Shared.Now, agent);
            MemberActivity(agent, "idle");
            session.AnswerId = messageId;
            CompleteDelivery(session, session.Skipped ? "成员判断无需回复。" :
                session.Peer ? "已回复发起人。" : "已收到回复。");
            revision++;
        }

        void CompleteDelivery(Discussion session, string detail)
        {
            var job = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0", session.Id);
            if (job != null) Finish(job, "done", detail);
        }

        void NextSpeaker(Discussion session)
        {
            var job = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0", session.Id);
            if (job == null) throw new InvalidOperationException("此讨论已结束。");
            var actor = session.Speaker;
            if (!session.Synchronizing) session.TaskUpdates = null;
            string target = actor.Text("target");
            if (!CurrentMember(actor))
            {
                Finish(job, "cancelled", "成员对话已变更，讨论已停止。");
                return;
            }
            string profile = names.Display(actor.Text("reader"));
            db.Query("UPDATE room_jobs SET profile=?,client=?,target=?,workspace=?,peer_message=nullif(?,0) WHERE id=?",
                profile, actor["client"], target, actor.Text("workspace"), session.Received.Select(a => a.Number("answer")).LastOrDefault(id => id > 0), session.Id);
            session.Ticket = Guid.NewGuid().ToString("N");
            session.FileToken = null;
            session.Sent = false;
            session.NativePrepared = false;
            session.NativeQueued = false;
            session.BoardMarker = null;
            session.FilePlans = null;
            if (actor.Text("client") == "antigravity")
            {
                Stage(job, "talk_ready", TurnLabel(session) + " · 等待 Antigravity 连接");
                delegateReady.Set();
                return;
            }
            Stage(job, "talk_wait", TurnLabel(session) + " · 等待 Codex 会话接收", session.Ticket);
            var pinned = link;
            string ticket = session.Ticket;
            string prompt = TaskPrompt(session);
            ThreadPool.QueueUserWorkItem(_ => RunCodexTurn(pinned, job, session, ticket, target, profile, prompt));
        }

        void RunCodexTurn(CodexLink pinned, Map job, Discussion session, string ticket,
            string target, string profile, string prompt)
        {
            try
            {
                string key = session.Speaker.Text("workspace");
                if (CodexWorkspace.IsControl(key))
                {
                    var response = AskDesktop(pinned, job, key, target, profile, prompt, session, ticket);
                    if (response == null) return;
                    lock (sync)
                    {
                        if (IsCurrent(session, ticket) && Active(job, pinned))
                            PublishResult(session, response, null);
                    }
                    return;
                }
                using (var rpc = new CodexConnection(pinned, Workspace(pinned, key)))
                {
                    lock (sync) if (!IsCurrent(session, ticket) || !Active(job, pinned)) return;
                    string clientId = Guid.NewGuid().ToString();
                    rpc.Cancelled = () => session.Cancelled;
                    if (session.WriteRoot != null || session.Reception != null)
                    {
                        Map fileTools;
                        if (session.ProjectGrant != null && session.Reception == null)
                            rpc.ReviewFileCommand = (request, answer) =>
                                ReviewFileCommand(session, ticket, job, pinned, request, answer);
                        lock (sync)
                        {
                            if (!IsCurrent(session, ticket) || !Active(job, pinned)) return;
                            CheckProjectTurn(session);
                            fileTools = FileToolSettings(session);
                        }
                        // Serialize the final authorization check and the write
                        // to stdin with revocation. Never wait for RPC under the lock.
                        Action<Action> submit = send => {
                            lock (sync)
                            {
                                if (!IsCurrent(session, ticket) || !Active(job, pinned) || session.Cancelled)
                                    throw new InvalidOperationException("本次工作已取消。");
                                CheckProjectTurn(session);
                                send();
                            }
                        };
                        if (!rpc.TryDeliverWorkspaceTask(target, clientId, prompt, MemberId.Parse(profile),
                            session.WriteRoot ?? session.Reception.Primary, session.ProjectGrant != null || session.Peer,
                            submit, fileTools, session.Peer))
                        {
                            lock (sync)
                            {
                                if (IsCurrent(session, ticket) && Active(job, pinned))
                                    WaitForWorkspace(session, job);
                            }
                            return;
                        }
                    }
                    else rpc.Deliver(target, clientId, prompt, MemberId.Parse(profile), false);
                    lock (sync)
                    {
                        if (!IsCurrent(session, ticket) || !Active(job, pinned)) return;
                        session.UsingParent = rpc.UsingParent;
                        if (rpc.QueueConfirmed || session.WriteRoot != null || session.Reception != null) MarkSent(session);
                        if (rpc.QueueConfirmed)
                        {
                            session.NativeQueued = true;
                            PickupReminder(job, "已进入 Codex 队列，自动等候原会话接收。");
                        }
                    }
                    bool reminded = false, acknowledged = false;
                    for (int i = 0; ; i++)
                    {
                        Thread.Sleep(i < 5 ? 1200 : 3200);
                        lock (sync)
                        {
                            if (!IsCurrent(session, ticket)) return;
                            ExpireRequests();
                            if (!Active(job, pinned)) return;
                        }
                        bool read = false;
                        Map turn = null;
                        string answer;
                        try { answer = rpc.Reply(target, clientId, out read, observed => turn = observed); }
                        finally
                        {
                            if (read && !acknowledged) lock (sync)
                            {
                                if (IsCurrent(session, ticket) && Active(job, pinned))
                                {
                                    Acknowledge(session, db.One("SELECT * FROM room_jobs WHERE id=?", session.Id));
                                    acknowledged = true;
                                }
                            }
                        }
                        string activity = null;
                        if (!read)
                            rpc.StartPending(() => { lock (sync) return IsCurrent(session, ticket) && Active(job, pinned); });
                        if (answer == null && read)
                        {
                            try { activity = rpc.Activity(target); }
                            catch (InvalidOperationException) { }
                        }
                        lock (sync)
                        {
                            if (!IsCurrent(session, ticket) || !Active(job, pinned)) return;
                            var current = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0", session.Id);
                            if (read)
                            {
                                if (turn != null)
                                    ObserveProgress(session, turn.Rows("items").Where(item => item.Text("type") == "agentMessage" &&
                                        item.Text("phase") == "commentary").Select(item => item.Text("text")));
                            }
                            else if (!reminded && !session.NativeQueued && rpc.PickupDelayed)
                            {
                                PickupReminder(current);
                                reminded = true;
                            }
                            if (answer != null)
                            {
                                PublishResult(session, answer, null);
                                return;
                            }
                            if (rpc.TurnRunning && (activity == null || activity == "idle")) activity = "thinking";
                            if (activity != null) JobActivity(session.Id, current.Text("stage"), activity);
                            if (read || rpc.WaitingInQueue) ExtendTask(current);
                        }
                    }
                }
            }
            catch (Exception error)
            {
                lock (sync)
                {
                    if (IsCurrent(session, ticket))
                        Finish(job, "failed", error is InvalidOperationException || error is TimeoutException ?
                            Short(error.Message, 220) : "Codex 会话连接中断，请在原对话核对任务结果。未重复派发。");
                }
            }
        }

        const int BusyRetryDelay = 5000;

        // Only reached when Codex confirmed busy before turn/start. Release
        // the client between attempts. Keep the same position in this inbox.
        void WaitForWorkspace(Discussion session, Map job)
        {
            string token = session.Ticket = Guid.NewGuid().ToString("N");
            Stage(job, "talk_busy", "目标会话忙碌，等待空闲后重新核对工作目录。");
            System.Threading.Tasks.Task.Delay(BusyRetryDelay).ContinueWith(_ => {
                lock (sync)
                {
                    if (closed || !IsCurrent(session, token)) return;
                    try { NextSpeaker(session); }
                    catch (Exception ex) { Finish(job, "failed", Short(ex.Message, 240)); }
                }
            });
        }

        void ExtendTask(Map job)
        {
            // Renew only with fresh evidence for this exact queue item/turn.
            long now = Shared.Now;
            if (now - (long)job["updated_at"] > 60000)
                db.Query("UPDATE room_jobs SET updated_at=? WHERE id=? AND ended=0 AND stage IN ('talk_wait','talk_read','contact_wait')", now, job["id"]);
        }

        // The listener reports busy only before preparing a native input.
        // Never retry once a submit is possible, even if no receipt arrived.
        bool WaitForAntigravity(Map job, Map request)
        {
            Discussion session;
            if (request.Text("listener") != listenerInstance || listenerInstance == "" ||
                job.Text("category") != "discussion" || job.Text("client") != "antigravity" ||
                job.Text("stage") != "talk_wait" || !activeDiscussions.TryGetValue(job.Number("id"), out session) ||
                !IsCurrent(session, request.Text("code")) || session.NativePrepared || session.Sent ||
                !CurrentMember(session.Speaker)) return false;
            session.Ticket = Guid.NewGuid().ToString("N");
            Stage(job, "talk_busy", "目标会话忙碌，空闲后自动接收。");
            return true;
        }

        Map TakeDiscussion()
        {
            if (ListenerNeedsUpdate || !listenerReady) return null;
            var job = db.One(@"SELECT * FROM room_jobs WHERE ended=0 AND client='antigravity' AND
                (stage='talk_ready' OR (stage='talk_busy' AND updated_at<=?)) ORDER BY updated_at,id LIMIT 1", Shared.Now - BusyRetryDelay);
            Discussion session;
            if (job == null || !activeDiscussions.TryGetValue(job.Number("id"), out session) ||
                session.Speaker.Text("client") != "antigravity") return null;
            if (!CurrentMember(session.Speaker))
            {
                Finish(job, "cancelled", "目标会话已变更，未投递到客户端。");
                return null;
            }
            if (session.Speaker.Text("workspace") != "" && !ProjectListener)
            {
                Finish(job, "failed", "请更新 Antigravity 监听器后再向其他项目派发。");
                return null;
            }
            var dispatch = new Map { { "mode", "existing" }, { "target", session.Speaker.Text("target") },
                { "workspace", session.Speaker.Text("workspace") },
                { "title", "Agent Room · " + room.name + " · " + TurnLabel(session) }, { "prompt", TaskPrompt(session) },
                { "native", "task" }, { "profile", job["profile"] }, { "board_marker", session.BoardMarker },
                { "code", session.Ticket }, { "id", session.Id } };
            Stage(job, "talk_wait", TurnLabel(session) + " · 等待 Antigravity 接收", session.Ticket);
            return new Map { { "dispatch", dispatch } };
        }

        void Discuss(string op, string agent, Map req, Map result)
        {
            string code = Required(req, "ticket", 32);
            var session = activeDiscussions.Values.FirstOrDefault(s => s.Ticket == code);
            if (session == null || code != session.Ticket || !Paths.Same(agent, session.Speaker.Text("reader")) ||
                !CurrentMember(session.Speaker))
                throw new InvalidOperationException("本轮讨论已结束，或身份与发言成员不符。");
            var job = db.One(@"SELECT * FROM room_jobs WHERE id=? AND ended=0 AND ticket=? AND stage IN ('talk_wait','talk_read')",
                session.Id, Shared.Digest(code));
            if (job == null) throw new InvalidOperationException("无效的本轮发言请求。");
            int topic = session.Topic;
            if (op == "discussion.read")
            {
                var messages = db.Query("SELECT * FROM messages WHERE id IN (?,?) ORDER BY id", topic,
                    session.Parent);
                foreach (var message in messages)
                    if (!Paths.Same(message.Text("agent"), agent)) MarkRead(message.Number("id"), agent);
                result["messages"] = messages;
                result["discussion"] = session.Scope != null && Preferences().Flag("discussion") ? "allow" : "none";
                result["topic"] = topic;
                if (session.Parent > 0) result["quoted_id"] = session.Parent;
                PrepareTaskUpdates(session);
                result["task_updates"] = session.TaskUpdates;
                if (session.FullSync != null) result["full_sync"] = FullSyncPrompt(session);
                result["task_id"] = session.TaskId;
                if (!session.Synchronizing && !session.Alignment)
                {
                    PrepareWorkflow(session);
                    result["board"] = WorkflowData(session);
                    result["board_instructions"] = WorkflowInstructions(session, result.Child("board"));
                }
                result["phase"] = session.Synchronizing ? "task_sync" : session.Alignment ? "alignment" : session.Peer ? session.Mode : "direct";
                result["optional_reply"] = session.Optional;
                result["reply_to"] = session.ReplyTo;
                Acknowledge(session, job);
                return;
            }
            if (job.Text("stage") != "talk_read") throw new InvalidOperationException("请先读取本轮讨论。");
            PublishResult(session, Required(req, "body", 8000), result);
        }
    }
}
