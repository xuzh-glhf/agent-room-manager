using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AgentRoom
{
    internal sealed partial class CodexLink
    {
        public static CodexLink Verify(Room room, string project, string program, string thread)
        {
            if (!Paths.Same(program, "auto") && (string.IsNullOrWhiteSpace(program) || !Path.IsPathRooted(program)))
                throw new ArgumentException("请用 --codex auto 选择 Windows 桌面版，或指定本机 codex.exe 的完整路径。");
            if (string.IsNullOrEmpty(project) || !Path.IsPathRooted(project) || string.IsNullOrEmpty(thread))
                throw new ArgumentException("请指定 --project 的完整路径及 --thread 管理对话 ID。");
            var link = new CodexLink { room_id = room.id, program = Paths.Same(program, "auto") ? "auto" : Paths.Full(program), project = Paths.Full(project),
                key = Guid.NewGuid().ToString("N"), thread = "", profile = "", title = "" };
            using (var rpc = new CodexConnection(link))
            {
                var target = rpc.Describe(thread);
                // Retain the original binding format, including for --codex auto.
                link.program = rpc.Executable;
                link.thread = target.Text("id");
                link.profile = target.Text("profile");
                link.title = target.Text("title");
            }
            return link;
        }

        public void SetDelegate(string threadId, string profile, string name, string projectId)
        {
            Guid id;
            if (!Guid.TryParseExact(threadId, "D", out id) || id.ToString() == thread || id == Guid.Empty)
                throw new ArgumentException("请使用独立的 Antigravity 管理对话 ID。");
            ag_thread = id.ToString();
            if (projectId.Length != 0)
            {
                if (!Guid.TryParseExact(projectId, "D", out id) || id == Guid.Empty)
                    throw new ArgumentException("请使用 Antigravity 的项目 ID。");
                ag_project = id.ToString();
            }
            ag_profile = GeminiModel.AdminProfile(profile);
            ag_title = string.IsNullOrWhiteSpace(name) ? "Antigravity RoomAdmin" : name.Trim();
            if (ag_title.Length > 100) throw new ArgumentException("对话标题过长。");
        }

        public Map Summary()
        {
            return new Map { { "connected", true }, { "project", Path.GetFileName(project) },
                { "shared", SharedTeam }, { "bound", HasAdmin }, { "title", title }, { "profile", profile },
                { "delegate", HasDelegate }, { "ag_profile", ag_profile }, { "ag_title", ag_title } };
        }

        public void RegisterExisting(string id, string profile, string name)
        {
            Guid existing;
            if (!HasDelegate || !Guid.TryParseExact(id, "D", out existing) || existing == Guid.Empty ||
                existing.ToString() == ag_thread || existing.ToString() == thread)
                throw new ArgumentException("请指定独立的 Antigravity 成员对话 ID。");
            ag_existing = existing.ToString();
            ag_existing_profile = MemberId.Parse(profile).Name;
            ag_existing_title = string.IsNullOrWhiteSpace(name) ? "已有 Antigravity 对话" : name.Trim();
            if (ag_existing_title.Length > 100) throw new ArgumentException("对话标题过长。");
        }
    }

    // Use the installed Codex app-server's JSON-RPC transport. All user text
    // travels over stdin, never as a shell command or part of a file name.
    internal sealed partial class CodexConnection : IDisposable
    {
        readonly Process child;
        readonly CodexLink link;
        readonly CodexWorkspace workspace;
        int sequence;
        Task<string> pendingRead;
        string unsettledId;
        long unsettledSince, queuedAt, nextAttempt;
        string queuedId, queuedThread, queuedClientId, queuedProfile;
        object restoreTaskSettings;
        public bool QueueConfirmed { get { return queuedId != null; } }
        public bool WaitingInQueue { get; private set; }
        public bool TurnRunning { get; private set; }
        public bool UsingParent { get; private set; }
        public string Executable { get; private set; }
        public Func<bool> Cancelled { private get; set; }
        public Action<Map, Action<bool>> ReviewFileCommand { private get; set; }

        public CodexConnection(CodexLink link, CodexWorkspace project = null)
        {
            this.link = link;
            workspace = project ?? CodexWorkspace.Local(link, link.project);
            if (!Directory.Exists(link.project))
                throw new CodexLaunchException("找不到 Codex 管理对话的项目目录，请检查目录位置和访问权限。");
            string program = link.program, args = "app-server --stdio";
            if (workspace.Control) throw new InvalidOperationException("请通过已绑定的 Codex 桌面端访问 Remote Control 对话。");
            if (workspace.Remote)
            {
                CodexWorkspace.RequireHost(workspace.Host);
                program = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
                if (!File.Exists(program)) throw new InvalidOperationException("未安装 Windows OpenSSH 客户端。");
                // This fixed command connects to an existing Codex daemon.
                // Project paths, message text and IDs only travel in JSON.
                args = "-T -o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=8 " +
                    "-o ClearAllForwardings=yes -o ForwardAgent=no " + workspace.Host + " codex app-server proxy";
            }
            else if (!Directory.Exists(workspace.Root)) throw new CodexLaunchException("所选 Codex 项目已移动或不可用。");
            var info = new ProcessStartInfo(program, args)
            {
                WorkingDirectory = workspace.Remote ? link.project : workspace.Root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Shared.Utf8, StandardErrorEncoding = Shared.Utf8
            };
            info.EnvironmentVariables.Remove("CODEX_THREAD_ID");
            info.EnvironmentVariables.Remove("ROOM_HOME");
            info.EnvironmentVariables.Remove("ROOM_INSTANCE_ID");
            info.EnvironmentVariables.Remove("ROOM_MANAGER_CLI");
            info.EnvironmentVariables.Remove("ROOM_PORT");
            info.EnvironmentVariables.Remove("ROOM_CHAT_SRC");
            if (workspace.Remote && string.IsNullOrWhiteSpace(info.EnvironmentVariables["PATH"]))
                info.EnvironmentVariables["PATH"] = Environment.SystemDirectory + ";" + Path.GetDirectoryName(program);
            child = workspace.Remote ? Process.Start(info) : CodexProgram.Start(link.program, info);
            Executable = info.FileName;
            try
            {
                child.BeginErrorReadLine();
                Request("initialize", new { clientInfo = new { name = "agent_room", title = "Agent Room", version = Shared.Version },
                    capabilities = new { experimentalApi = true } });
                Send(new { jsonrpc = "2.0", method = "initialized", @params = new {} });
            }
            catch { Dispose(); throw; }
        }

        void Send(object value)
        {
            byte[] data = Shared.Utf8.GetBytes(Shared.Json(value) + "\n");
            var stream = child.StandardInput.BaseStream;
            stream.Write(data, 0, data.Length);
            stream.Flush();
        }

        public Map Request(string method, object args, Action<Action> submit = null)
        {
            int id = ++sequence;
            var envelope = new { jsonrpc = "2.0", id = id, method = method, @params = args };
            if (submit == null) Send(envelope);
            else submit(() => Send(envelope));
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 18000)
            {
                // An optional wake-up can time out while the original input
                // is still queued. Reuse the outstanding stream read on retry.
                var line = pendingRead ?? (pendingRead = child.StandardOutput.ReadLineAsync());
                if (!line.Wait(Math.Max(1, 18000 - (int)watch.ElapsedMilliseconds))) break;
                pendingRead = null;
                if (line.Result == null) throw new IOException("Codex 已断开，请检查登录状态。");
                var msg = Map.Parse(line.Result);
                if (msg.ContainsKey("method"))
                {
                    if (msg.ContainsKey("id") && projectTurn != null && ReviewFileCommand != null &&
                        projectTurn.CanReview(msg))
                    {
                        // Suspend the RPC deadline, not the room. Only the owner
                        // can answer the original client callback, once.
                        watch.Stop();
                        ReviewFileCommand(msg.Child("params"), allow => {
                            if (!allow) projectTurn.Blocked = true;
                            Send(new { jsonrpc = "2.0", id = msg["id"],
                                result = new { decision = allow ? "accept" : "decline" } });
                        });
                        watch.Start();
                        continue;
                    }
                    if (projectTurn != null) projectTurn.Receive(msg);
                    // Other server requests are not handled by this client.
                    if (msg.ContainsKey("id")) Send(new { jsonrpc = "2.0", id = msg["id"],
                        error = new { code = -32601, message = "Agent Room does not handle tool or approval requests." } });
                    continue;
                }
                if (msg.Number("id") != id) continue;
                if (msg.ContainsKey("error"))
                {
                    var detail = msg.Child("error").Text("message");
                    if (detail.Contains("active writer")) throw new InvalidOperationException("该对话由 Codex 桌面版管理。");
                    throw new InvalidOperationException("Codex 请求失败（" + method + "）。请检查版本和对话状态。");
                }
                return msg.Child("result");
            }
            throw new TimeoutException("Codex 响应超时。请检查客户端。");
        }

        // Resolve through the local administrator's MCP registration. Browser
        // input cannot supply an MCP tool name, server name or host identifier.
        public Map DesktopDirectory(string admin, string host, string cursor)
        {
            if (workspace.Remote || admin != link.thread || (host != null && !CodexRemoteIndex.IsControlHost(host)))
                throw new InvalidOperationException("无效的桌面目录来源。");
            var args = new Map();
            if (host != null)
            {
                args["source"] = "codex";
                args["mode"] = "history";
                args["archived"] = false;
                args["hostId"] = host;
                args["limit"] = 50;
                if (cursor.Length > 0) args["cursor"] = cursor;
            }
            return DesktopData(DesktopCall(host == null ? "list_projects" : "list_threads", args));
        }

        Map Describe(Map item, bool browsing = false, CodexProjectNames labels = null)
        {
            Guid uuid;
            string cwd = item.Text("cwd");
            var scope = workspace;
            if (browsing && !workspace.Remote)
            {
                scope = CodexWorkspace.Local(link, cwd);
                if (scope.Key != "")
                {
                    scope.ProjectId = item.Text("projectId");
                    scope.Key = "project:" + Shared.Digest(scope.Root.ToUpperInvariant() + "\n" + scope.ProjectId);
                }
            }
            if (browsing && workspace.Remote)
            {
                if (!cwd.StartsWith("/", StringComparison.Ordinal) || cwd.Length > 1024)
                    throw new ArgumentException("远程项目目录无效。");
                scope = new CodexWorkspace { Host = workspace.Host, Root = cwd, ProjectId = item.Text("projectId"),
                    Name = cwd.TrimEnd('/').Split('/').Last(), Key = "ssh:" + Shared.Digest(workspace.Host + "\n" + cwd + "\n" + item.Text("projectId")) };
            }
            if (!Guid.TryParseExact(item.Text("id"), "D", out uuid) || uuid == Guid.Empty ||
                !scope.Matches(cwd) || (!string.IsNullOrEmpty(scope.ProjectId) && scope.ProjectId != item.Text("projectId")) ||
                item.Flag("ephemeral") || item.Flag("archived"))
                throw new ArgumentException("对话未保存、已归档或所属项目与本次选择不一致。");
            string model = item.Text("model"), effort = item.Text("reasoningEffort");
            var profile = MemberId.Create(model, effort);
            string name = item.Text("name").Trim();
            if (name.Length == 0) name = "未命名对话 · " + uuid.ToString().Substring(0, 8);
            if (name.Length > 240) name = name.Substring(0, char.IsHighSurrogate(name[239]) ? 239 : 240);
            return new Map { { "id", uuid.ToString() }, { "title", name }, { "workspace", scope.Key },
                { "project", labels == null ? scope.Name : labels.Label(item, scope.Name) }, { "root", scope.Root },
                { "project_id", item.Text("projectId") }, { "host", scope.Host }, { "remote", scope.Remote },
                { "model", profile.Model }, { "effort", profile.Effort }, { "profile", profile.Name } };
        }

        public Map Describe(string id)
        {
            Guid uuid;
            if (!Guid.TryParseExact(id, "D", out uuid)) throw new ArgumentException("请使用对话的完整 ID。");
            var target = Describe(Request("thread/read", new { threadId = id, includeTurns = false }).Child("thread"));
            if (target.Text("id") != uuid.ToString()) throw new ArgumentException("对话 ID 已变化。");
            return target;
        }

        public string Activity(string id)
        {
            if (projectTurn != null)
                return projectTurn.Parent == id && projectTurn.Read ? projectTurn.Activity : null;
            var thread = Request("thread/read", new { threadId = id, includeTurns = false }).Child("thread");
            if (!Paths.Same(id, thread.Text("id")) || !workspace.Matches(thread.Text("cwd")) ||
                (!string.IsNullOrEmpty(workspace.ProjectId) && workspace.ProjectId != thread.Text("projectId"))) return null;
            return ThreadActivity(thread.Child("status"));
        }

        static string ThreadActivity(Map status)
        {
            if (status.Text("type") == "idle") return "idle";
            if (status.Text("type") != "active") return null;
            object flags;
            if (status.TryGetValue("activeFlags", out flags) && flags is System.Collections.IList)
            {
                var values = (System.Collections.IList)flags;
                if (values.Contains("waitingOnApproval")) return "approval";
                if (values.Contains("waitingOnUserInput")) return "input";
            }
            return "thinking";
        }

        public Map Catalog()
        {
            var models = new List<Map>();
            foreach (var item in Request("model/list", new { includeHidden = false }).Rows("data"))
            {
                var efforts = item.Rows("supportedReasoningEfforts").Select(r => r.Text("reasoningEffort"))
                    .Where(s => !string.IsNullOrEmpty(s) && s != "persistent").ToArray();
                if (efforts.Length == 0) continue;
                models.Add(new Map { { "model", item.Text("model") }, { "efforts", efforts } });
            }
            return new Map { { "models", models } };
        }

        IEnumerable<Map> ThreadPages(bool allProjects)
        {
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = "";
            do
            {
                var args = new Map { { "limit", 100 }, { "archived", false }, { "currentAccountOnly", true },
                    { "sourceKinds", new[] { "vscode", "cli", "appServer", "exec" } } };
                if (!allProjects) args["cwd"] = workspace.Root;
                if (cursor != "") args["cursor"] = cursor;
                var page = Request("thread/list", args);
                foreach (var thread in page.Rows("data")) yield return thread;
                cursor = page.Text("nextCursor");
            } while (cursor != "" && cursors.Add(cursor));
        }

        public List<Map> Threads(bool browsing, Map desktop, List<Map> projects)
        {
            var labels = new CodexProjectNames(workspace.Remote);
            if (browsing)
            {
                labels.ReadDesktopLabels(desktop, workspace.Host);
                try
                {
                    var cursors = new HashSet<string>();
                    string cursor = "";
                    do
                    {
                        var args = new Map { { "limit", 100 } };
                        if (cursor != "") args["cursor"] = cursor;
                        var page = Request("project/list", args);
                        foreach (var project in page.Rows("data"))
                        {
                            labels.Add(project);
                            var roots = project.Rows("roots").Select(r => r.Text("path")).Where(p => p.Length > 0).ToList();
                            if (project.Text("id") == "" || project.Text("name").Trim() == "") continue;
                            projects.Add(new Map { { "project_id", project.Text("id") },
                                { "project", CodexRemoteIndex.Clean(project.Text("name"), 160) },
                                { "root", roots.FirstOrDefault() ?? "" }, { "host", workspace.Host },
                                { "remote", workspace.Remote } });
                        }
                        cursor = page.Text("nextCursor");
                    } while (cursor != "" && cursors.Add(cursor));
                }
                catch (InvalidOperationException) { } // Older app servers lack project/list.
            }
            var list = new List<Map>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in ThreadPages(browsing))
            {
                string id = row.Text("id");
                if (row.ContainsKey("canAcceptDirectInput") && row["canAcceptDirectInput"] is bool &&
                    !(bool)row["canAcceptDirectInput"]) continue;
                if (Paths.Same(id, link.thread) || Paths.Same(id, link.ag_thread) || !ids.Add(id)) continue;
                try { list.Add(Describe(row, browsing, labels)); }
                catch (ArgumentException) { } // Unusable profile or an unsaved session.
                catch (NotSupportedException) { } // Unsupported filesystem path.
                catch (PathTooLongException) { }
            }
            return list;
        }

        public string Create(MemberId member, string title, string[] roots)
        {
            if (workspace.Remote || (roots.Length == 0 ? workspace.Key != "" : !workspace.Matches(roots[0])))
                throw new InvalidOperationException("新会话只能使用本房间确认过的本机工作目录。");
            var options = new Map { { "cwd", workspace.Root }, { "model", member.Model },
                { "ephemeral", false }, { "config", new { model_reasoning_effort = member.Effort } } };
            // Let Codex materialize :workspace_roots with the user's existing
            // permission profile. Never replace sandbox or approval policy.
            if (roots.Length != 0) options["runtimeWorkspaceRoots"] = roots;
            var result = Request("thread/start", options);
            var thread = result.Child("thread");
            Guid id;
            if (!Guid.TryParseExact(thread.Text("id"), "D", out id) || result.Text("model") != member.Model)
                throw new InvalidOperationException("未能按所选模型创建对话。");
            if (roots.Length > 0)
            {
                object raw;
                var applied = result.TryGetValue("runtimeWorkspaceRoots", out raw) ? raw as System.Collections.IList : null;
                if (!workspace.Matches(thread.Text("cwd", result.Text("cwd"))) || applied == null ||
                    !roots.All(root => applied.OfType<string>().Any(CodexWorkspace.Local(link, root).Matches)))
                    throw new InvalidOperationException("Codex 未确认全部工作目录。新对话可能已创建，未发送邀请。请核对客户端版本和项目权限。");
            }
            Request("thread/name/set", new { threadId = id.ToString(), name = title });
            return id.ToString();
        }

        public void Deliver(string threadId, string requestId, string prompt, MemberId profile, bool fresh)
        {
            if (desktopOnly && (fresh || workspace.Remote || !Paths.Same(threadId, link.thread) || profile.Name != link.profile))
                throw new InvalidOperationException("远程转交只能使用已绑定的本机 Codex RoomAdmin 对话。");
            var input = new[] { new { type = "text", text = prompt, text_elements = new object[0] } };
            if (fresh)
            {
                Request("turn/start", new { threadId = threadId, clientUserMessageId = requestId, input = input,
                    model = profile.Model, effort = profile.Effort });
                return;
            }
            if (Describe(threadId).Text("profile") != profile.Name)
                throw new InvalidOperationException("对话模型或强度已改变，请检查后重新连接。");
            var result = Request("thread/queue/add", new { threadId = threadId, clientUserMessageId = requestId, input = input });
            var submission = result.Child("queuedSubmission");
            queuedAt = Shared.Now;
            queuedThread = threadId;
            queuedClientId = requestId;
            queuedProfile = profile.Name;
            // A missing/legacy queue receipt may still mean successful delivery.
            // Never add a second copy, or start a submission by position alone.
            if (submission.Text("clientUserMessageId") == requestId && submission.Text("id") != "")
                queuedId = submission.Text("id");
        }

        // Scoped edits use a dedicated local process. A persisted queue item
        // could be consumed by another client, in a different permission mode.
        // Never attach a write request to an admin, remote or busy conversation.
        public bool TryDeliverWorkspaceTask(string threadId, string requestId, string prompt, MemberId profile, string primary,
            bool personal, Action<Action> submit, Map fileTools = null, bool receiveOnly = false)
        {
            if (workspace.Remote || desktopOnly || Paths.Same(threadId, link.thread) || Paths.Same(threadId, link.ag_thread) ||
                (!personal && !workspace.Matches(primary)) || !Directory.Exists(primary))
                throw new InvalidOperationException("任务主目录和本机 Codex 会话不匹配。");
            Paths.NoLinks(primary);
            if (receiveOnly && (fileTools == null || !personal))
                throw new InvalidOperationException("只读交接缺少有效的接收权限。");
            if (!receiveOnly)
            {
                RequireWorkspaceProfile(primary);
                if (personal && !workspace.Matches(primary)) RequireWorkspaceProfile(workspace.Root);
            }
            if (Describe(threadId).Text("profile") != profile.Name)
                throw new InvalidOperationException("对话模型或强度已变化，请重新核对。");
            if (!EmptyQueue(threadId)) return false;
            if (personal) return StartProjectTurn(threadId, requestId, prompt, profile, primary, submit, fileTools, receiveOnly);
            var resumed = Request("thread/resume", new { threadId, excludeTurns = true });
            var thread = resumed.Child("thread");
            if (Paths.Same(thread.Text("id"), threadId) && thread.Child("status").Text("type") == "active")
                return false;
            var previous = resumed.Child("activePermissionProfile").Text("id");
            var environments = thread.Rows("environments").ToList();
            var env = environments.Count == 1 ? environments[0] : new Map();
            object raw;
            var roots = env.TryGetValue("runtimeWorkspaceRoots", out raw) ? raw as System.Collections.IList : null;
            if (!Paths.Same(thread.Text("id"), threadId) || Describe(thread).Text("profile") != profile.Name ||
                thread.Child("status").Text("type") != "idle" || !workspace.Matches(resumed.Text("cwd")) ||
                env.Text("environmentId") != "local" || !workspace.Matches(env.Text("cwd")) ||
                roots == null || roots.Count == 0 || roots.OfType<string>().Count() != roots.Count ||
                (previous != ":read-only" && previous != ":workspace") ||
                MemberId.Create(resumed.Text("model"), resumed.Text("reasoningEffort")).Name != profile.Name)
                throw new InvalidOperationException("无法确认空闲的原会话及其权限，未启动写入任务。");
            if (Cancelled != null && Cancelled()) throw new InvalidOperationException("任务已取消。");
            Paths.NoLinks(primary);
            // Both overrides persist in the native conversation. Preserve the
            // original environment from Codex, never from the task payload.
            restoreTaskSettings = new { threadId, permissions = previous,
                environments = new[] { new { environmentId = "local", cwd = env.Text("cwd"),
                    runtimeWorkspaceRoots = roots.Cast<string>().ToArray() } } };
            Request("turn/start", new { threadId, clientUserMessageId = requestId,
                input = new[] { new { type = "text", text = prompt, text_elements = new object[0] } },
                permissions = ":workspace", runtimeWorkspaceRoots = new[] { primary },
                model = profile.Model, effort = profile.Effort }, submit);
            return true;
        }

        void RestoreTaskProfile()
        {
            if (restoreTaskSettings == null) return;
            Request("thread/settings/update", restoreTaskSettings);
            restoreTaskSettings = null;
        }

        Map QueueHead()
        {
            return Request("thread/queue/list", new { threadId = queuedThread, limit = 1 }).Rows("data").FirstOrDefault();
        }

        bool OwnsHead(Map head)
        {
            return head != null && head.Text("id") == queuedId && head.Text("clientUserMessageId") == queuedClientId;
        }

        // Give the desktop writer first chance to consume the submission.
        // A dormant conversation can have a persisted queue but no worker.
        // Resume only that saved thread, without replacing its permissions or
        // configuration, and consume the original item by ID if still idle.
        public void StartPending(Func<bool> active)
        {
            WaitingInQueue = false;
            // The standalone app-server cannot supply Codex Desktop's host tools.
            if (desktopOnly || queuedId == null || Shared.Now < nextAttempt || !active()) return;
            nextAttempt = Shared.Now + 8000;
            try
            {
                var queue = Request("thread/queue/list", new { threadId = queuedThread, limit = 100 }).Rows("data").ToArray();
                WaitingInQueue = queue.Any(OwnsHead);
                if (!OwnsHead(queue.FirstOrDefault())) return;
                var thread = Request("thread/read", new { threadId = queuedThread, includeTurns = false }).Child("thread");
                if (!Paths.Same(thread.Text("id"), queuedThread) || Describe(thread).Text("profile") != queuedProfile) return;
                string state = thread.Child("status").Text("type");
                if (state == "notLoaded")
                {
                    if (!active() || !OwnsHead(QueueHead())) return;
                    var resumed = Request("thread/resume", new { threadId = queuedThread, excludeTurns = true });
                    thread = resumed.Child("thread");
                    if (!Paths.Same(thread.Text("id"), queuedThread) || Describe(thread).Text("profile") != queuedProfile ||
                        MemberId.Create(resumed.Text("model"), resumed.Text("reasoningEffort")).Name != queuedProfile) return;
                    state = thread.Child("status").Text("type");
                }
                if (state != "idle" || !OwnsHead(QueueHead()) || !active()) return;
                Request("thread/queue/start", new { threadId = queuedThread, queuedSubmissionId = queuedId });
                queuedId = null;
                WaitingInQueue = false;
            }
            catch (InvalidOperationException)
            {
                // Desktop ownership, a race with pickup, or an older protocol.
                // Keep watching the original client ID. Do not force a writer.
                nextAttempt = Shared.Now + 30000;
            }
            catch (ArgumentException) { nextAttempt = Shared.Now + 30000; }
            catch (TimeoutException) { nextAttempt = Shared.Now + 30000; }
        }

        public bool PickupDelayed { get { return queuedAt > 0 && Shared.Now - queuedAt >= 12000; } }
        public const string PickupHint = "已发出，仍在等 Codex 接收。请检查原对话是否忙碌或休眠，打开对话即可查看队列，无需重发。";

        void WithdrawPending()
        {
            if (queuedId == null || (!desktopOnly && (Cancelled == null || !Cancelled()))) return;
            try
            {
                // The ID was matched to our own client request. Never remove
                // another entry or interrupt a turn that has already started.
                Request("thread/queue/delete", new { threadId = queuedThread, queuedSubmissionId = queuedId });
            }
            catch (Exception) { } // Cancellation is best-effort after handoff.
        }

        // Match the native user item, never the newest assistant text. A
        // desktop session can contain manual turns and multiple queued items.
        public string Reply(string threadId, string requestId, out bool read, Action<Map> observe = null)
        {
            read = false;
            TurnRunning = false;
            if (projectTurn != null) return ReadProjectTurn(threadId, requestId, out read, observe);
            Func<Map> fetch = () => Request("thread/turns/list", new { threadId = threadId, limit = 6, itemsView = "full",
                deferImages = true, sortDirection = "desc" });
            var page = desktopOnly ? ProbeDesktop(fetch) : fetch();
            if (page == null) return null;
            foreach (var turn in page.Rows("data"))
            {
                var items = turn.Rows("items").ToList();
                if (!items.Any(m => m.Text("type") == "userMessage" && m.Text("clientId") == requestId)) continue;
                read = true;
                queuedId = null;
                queuedAt = 0;
                // Context membership can be proved even where the output
                // cannot safely be correlated to this room's input alone.
                if (items.Any(m => m.Text("type") == "userMessage" && m.Text("clientId") != requestId))
                    throw new InvalidOperationException("该回合还包含其他用户输入，为保护会话内容，结果仅保留在 Codex。");
                if (observe != null) observe(turn);
                if (turn.Text("status") == "inProgress") { TurnRunning = true; return null; }
                var answer = items.LastOrDefault(m => m.Text("type") == "agentMessage" &&
                    (m.Text("phase") == "final_answer" || m.Text("phase") == ""));
                // A reader in another app-server sees an incomplete rollout
                // as "interrupted" while the desktop writer is still running.
                // An unfinished snapshot is not evidence of cancellation.
                if (turn.Text("status") != "completed" || answer == null)
                {
                    if (turn.Text("status") == "interrupted" && turn.Text("completedAt") == "" &&
                        turn.Child("error").Count == 0)
                    {
                        TurnRunning = items.Any(m => m.Text("type") != "userMessage");
                        return null;
                    }
                    if (unsettledId != requestId) { unsettledId = requestId; unsettledSince = Shared.Now; }
                    if (Shared.Now - unsettledSince < 12000) return null;
                    if (turn.Text("status") == "completed")
                        throw new InvalidOperationException("该回合没有可用的最终答复，请查看原会话。");
                    throw new InvalidOperationException("Codex 回合已中断或执行失败，请查看原会话。");
                }
                RestoreTaskProfile();
                return answer.Text("text").Trim();
            }
            return null;
        }

        public void Dispose()
        {
            try
            {
                WithdrawPending();
                try { RestoreTaskProfile(); }
                catch (InvalidOperationException) { } // Always close the single-turn process.
                catch (TimeoutException) { }
                child.StandardInput.Close();
                if (!child.WaitForExit(2000)) child.Kill();
            }
            catch (InvalidOperationException) {}
            catch (IOException) {}
            finally { child.Dispose(); }
        }
    }
}
