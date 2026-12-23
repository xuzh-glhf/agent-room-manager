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
            if (string.IsNullOrWhiteSpace(program) || !Path.IsPathRooted(program) ||
                !Paths.Same(Path.GetFileName(program), "codex.exe") || !File.Exists(program))
                throw new ArgumentException("请通过 --codex 指定本机 codex.exe 的完整路径。");
            if (string.IsNullOrEmpty(project) || !Path.IsPathRooted(project) || string.IsNullOrEmpty(thread))
                throw new ArgumentException("请指定 --project 的完整路径及 --thread 管理对话 ID。");
            var link = new CodexLink { room_id = room.id, program = Paths.Full(program), project = Paths.Full(project),
                key = Guid.NewGuid().ToString("N"), thread = "", profile = "", title = "" };
            using (var rpc = new CodexConnection(link))
            {
                var target = rpc.Describe(thread);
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
    internal sealed class CodexConnection : IDisposable
    {
        readonly Process child;
        readonly CodexLink link;
        int sequence;
        string unsettledId;
        long unsettledSince;

        public CodexConnection(CodexLink link)
        {
            this.link = link;
            if (!Directory.Exists(link.project) || !File.Exists(link.program) ||
                !Paths.Same(Path.GetFileName(link.program), "codex.exe"))
                throw new InvalidOperationException("Codex 路径或项目已移动，请重新关联。");
            var info = new ProcessStartInfo(link.program, "app-server --stdio")
            {
                WorkingDirectory = link.project, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Shared.Utf8, StandardErrorEncoding = Shared.Utf8
            };
            info.EnvironmentVariables.Remove("CODEX_THREAD_ID");
            info.EnvironmentVariables.Remove("ROOM_HOME");
            info.EnvironmentVariables.Remove("ROOM_INSTANCE_ID");
            info.EnvironmentVariables.Remove("ROOM_MANAGER_CLI");
            info.EnvironmentVariables.Remove("ROOM_PORT");
            info.EnvironmentVariables.Remove("ROOM_CHAT_SRC");
            if (string.IsNullOrWhiteSpace(info.EnvironmentVariables["PATH"]))
                info.EnvironmentVariables["PATH"] = Environment.SystemDirectory + ";" + Path.GetDirectoryName(link.program);
            child = Process.Start(info);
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

        public Map Request(string method, object args)
        {
            int id = ++sequence;
            Send(new { jsonrpc = "2.0", id = id, method = method, @params = args });
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 18000)
            {
                var line = child.StandardOutput.ReadLineAsync();
                if (!line.Wait(Math.Max(1, 18000 - (int)watch.ElapsedMilliseconds))) break;
                if (line.Result == null) throw new IOException("Codex 已断开，请检查登录状态。");
                var msg = Map.Parse(line.Result);
                if (msg.ContainsKey("method"))
                {
                    // No approvals, external actions or tool requests are granted by this client.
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

        Map Describe(Map item)
        {
            Guid uuid;
            if (!Guid.TryParseExact(item.Text("id"), "D", out uuid) ||
                !Paths.Same(Paths.Full(item.Text("cwd")), link.project) || item.Flag("ephemeral"))
                throw new ArgumentException("只能选择当前项目中已保存的对话。");
            string model = item.Text("model"), effort = item.Text("reasoningEffort");
            var profile = MemberId.Create(model, effort);
            string name = item.Text("name").Trim();
            if (name.Length == 0) name = "未命名对话 · " + uuid.ToString().Substring(0, 8);
            return new Map { { "id", uuid.ToString() }, { "title", name.Length > 88 ? name.Substring(0, 88) : name },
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
            var thread = Request("thread/read", new { threadId = id, includeTurns = false }).Child("thread");
            if (!Paths.Same(id, thread.Text("id")) || !Paths.Same(link.project, Paths.Full(thread.Text("cwd")))) return null;
            var status = thread.Child("status");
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

        public List<Map> Threads()
        {
            var list = new List<Map>();
            var page = Request("thread/list", new { cwd = link.project, limit = 100, archived = false,
                sourceKinds = new[] { "vscode", "cli", "appServer", "exec" } });
            foreach (var row in page.Rows("data"))
            {
                if (row.Text("id") == link.thread) continue;
                try { list.Add(Describe(row)); }
                catch (ArgumentException) { } // Unknown model, other workspace or unsaved session.
            }
            return list;
        }

        public string Create(MemberId member, string title)
        {
            var result = Request("thread/start", new { cwd = link.project, model = member.Model,
                ephemeral = false,
                config = new { model_reasoning_effort = member.Effort } });
            var thread = result.Child("thread");
            Guid id;
            if (!Guid.TryParseExact(thread.Text("id"), "D", out id) || result.Text("model") != member.Model)
                throw new InvalidOperationException("未能按所选模型创建对话。");
            Request("thread/name/set", new { threadId = id.ToString(), name = title });
            return id.ToString();
        }

        public void Deliver(string threadId, string requestId, string prompt, MemberId profile, bool fresh)
        {
            var input = new[] { new { type = "text", text = prompt, text_elements = new object[0] } };
            if (fresh)
            {
                Request("turn/start", new { threadId = threadId, clientUserMessageId = requestId, input = input,
                    model = profile.Model, effort = profile.Effort });
                return;
            }
            if (Describe(threadId).Text("profile") != profile.Name)
                throw new InvalidOperationException("对话模型或强度已改变，请检查后重新连接。");
            Request("thread/queue/add", new { threadId = threadId, clientUserMessageId = requestId, input = input });
        }

        // Match the native user item, never the newest assistant text. A
        // desktop session can contain manual turns and multiple queued items.
        public string Reply(string threadId, string requestId, out bool read)
        {
            read = false;
            var page = Request("thread/turns/list", new { threadId = threadId, limit = 6, itemsView = "full",
                deferImages = true, sortDirection = "desc" });
            foreach (var turn in page.Rows("data"))
            {
                var items = turn.Rows("items").ToList();
                if (!items.Any(m => m.Text("type") == "userMessage" && m.Text("clientId") == requestId)) continue;
                if (items.Any(m => m.Text("type") == "userMessage" && m.Text("clientId") != requestId))
                    throw new InvalidOperationException("该回合还包含其他用户输入，为保护会话内容，结果仅保留在 Codex。");
                read = true;
                if (turn.Text("status") == "inProgress") return null;
                var answer = items.LastOrDefault(m => m.Text("type") == "agentMessage" &&
                    (m.Text("phase") == "final_answer" || m.Text("phase") == ""));
                // A reader in another app-server sees an incomplete rollout
                // as "interrupted" while the desktop writer is still running.
                // An unfinished snapshot is not evidence of cancellation.
                if (turn.Text("status") != "completed" || answer == null)
                {
                    if (turn.Text("status") == "interrupted" && turn.Text("completedAt") == "" &&
                        turn.Child("error").Count == 0) return null;
                    if (unsettledId != requestId) { unsettledId = requestId; unsettledSince = Shared.Now; }
                    if (Shared.Now - unsettledSince < 12000) return null;
                    if (turn.Text("status") == "completed")
                        throw new InvalidOperationException("该回合没有可用的最终答复，请查看原会话。");
                    throw new InvalidOperationException("Codex 回合已中断或执行失败，请查看原会话。");
                }
                return answer.Text("text").Trim();
            }
            return null;
        }

        public void Dispose()
        {
            try
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(2000)) child.Kill();
            }
            catch (InvalidOperationException) {}
            catch (IOException) {}
            finally { child.Dispose(); }
        }
    }
}
