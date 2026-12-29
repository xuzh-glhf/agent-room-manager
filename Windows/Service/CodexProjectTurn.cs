using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class CodexConnection
    {
        void RequireWorkspaceProfile(string cwd)
        {
            var config = Request("config/read", new { cwd }).Child("config");
            string mode = config.Text("sandbox_mode"), permissions = config.Text("default_permissions");
            if (config.Count == 0 || (mode != "" && mode != "workspace-write") ||
                (permissions != "" && permissions != ":workspace") ||
                !Request("permissionProfile/list", new { cwd }).Rows("data")
                    .Any(r => r.Text("id") == ":workspace" && r.Flag("allowed")))
                throw new InvalidOperationException("Codex 当前配置未允许使用内置工作区写入。保留原权限，未启动任务。");
        }

        bool EmptyQueue(string threadId)
        {
            var queue = Request("thread/queue/list", new { threadId, limit = 1 });
            if (!queue.ContainsKey("data") || !(queue["data"] is IList))
                throw new InvalidOperationException("无法核对 Codex 的输入队列，未启动写入任务。");
            return ((IList)queue["data"]).Count == 0;
        }

        // Desktop can own an idle writer, and queue/add cannot bind a sandbox
        // to one input. Never modify the writer, its defaults or its queue.
        // Check the last turn without retrieving conversation content.
        bool ProjectSourceReady(string threadId, MemberId profile)
        {
            var source = Request("thread/read", new { threadId, includeTurns = false }).Child("thread");
            if (!Paths.Same(source.Text("id"), threadId) || Describe(source).Text("profile") != profile.Name)
                throw new InvalidOperationException("原对话、项目或模型已变化，请重新核对成员。");
            string state = source.Child("status").Text("type");
            if (state == "active") return false;
            if (state != "idle" && state != "notLoaded")
                throw new InvalidOperationException("无法核实原会话状态，未启动项目工作。");
            var page = Request("thread/turns/list", new { threadId, limit = 1, itemsView = "notLoaded",
                deferImages = true, sortDirection = "desc" });
            var last = page.Rows("data").FirstOrDefault();
            if (last == null || last.Text("id") == "")
                throw new InvalidOperationException("无法核实原会话最近的回合，未启动项目工作。");
            if (last.Text("status") == "inProgress" ||
                (last.Text("status") == "interrupted" && last.Text("completedAt") == "")) return false;
            if (last.Text("status") != "completed" && last.Text("status") != "failed" && last.Text("status") != "interrupted")
                throw new InvalidOperationException("原会话回合状态不明，未启动项目工作。");
            return EmptyQueue(threadId);
        }

        static bool OnlyRoot(Map value, string key, CodexWorkspace root, bool implicitCwd = false)
        {
            object raw;
            var paths = value.TryGetValue(key, out raw) ? raw as IList : null;
            return paths != null && ((implicitCwd && paths.Count == 0) ||
                (paths.Count == 1 && paths[0] is string && root.Matches((string)paths[0])));
        }

        static bool ConfirmProject(Map result, CodexWorkspace root, MemberId profile, bool readOnly)
        {
            var thread = result.Child("thread");
            var sandbox = result.Child("sandbox");
            var env = thread.Rows("environments").ToArray();
            return thread.Child("status").Text("type") == "idle" && root.Matches(result.Text("cwd")) &&
                root.Matches(thread.Text("cwd")) && OnlyRoot(result, "runtimeWorkspaceRoots", root) &&
                env.Length == 1 && env[0].Text("environmentId") == "local" && root.Matches(env[0].Text("cwd")) &&
                OnlyRoot(env[0], "runtimeWorkspaceRoots", root) &&
                result.Child("activePermissionProfile").Text("id") == (readOnly ? ":read-only" : ":workspace") &&
                sandbox.Text("type") == (readOnly ? "readOnly" : "workspaceWrite") &&
                sandbox.ContainsKey("networkAccess") && object.Equals(sandbox["networkAccess"], false) &&
                (readOnly ? !sandbox.ContainsKey("writableRoots") : OnlyRoot(sandbox, "writableRoots", root, true)) &&
                result.Text("model") == profile.Model && result.Text("reasoningEffort") == profile.Effort;
        }

        bool StartProjectTurn(string threadId, string requestId, string prompt, MemberId profile, string primary,
            Action<Action> submit, Map fileTools, bool receiveOnly)
        {
            if (!ProjectSourceReady(threadId, profile)) return false;
            var root = CodexWorkspace.Local(link, primary);
            // Reuse an already writable single-root original without changing any
            // of its settings. A private receiving tool must never outlive a turn.
            if (fileTools == null && !receiveOnly && workspace.Matches(primary))
            {
                Map original = null;
                try { original = Request("thread/resume", new { threadId, excludeTurns = true }, submit); }
                catch (InvalidOperationException) { } // A desktop-owned writer still permits an isolated turn.
                if (original != null && ConfirmProject(original, root, profile, false) &&
                    Paths.Same(original.Child("thread").Text("id"), threadId) &&
                    Describe(original.Child("thread")).Text("profile") == profile.Name)
                {
                    if (!ProjectSourceReady(threadId, profile)) return false;
                    UsingParent = true;
                    Request("turn/start", new { threadId, clientUserMessageId = requestId,
                        input = new[] { new { type = "text", text = prompt, text_elements = new object[0] } },
                        model = profile.Model, effort = profile.Effort }, submit);
                    return true;
                }
            }
            // Thread settings are sticky across turns. Use a native, unsaved
            // branch so cancellation, a crash or a concurrent desktop message
            // cannot inherit this permission. The parent is never reconfigured.
            var config = new Map { { "model_reasoning_effort", profile.Effort } };
            if (fileTools != null) config["mcp_servers"] = fileTools;
            var result = Request("thread/fork", new { threadId, ephemeral = true, excludeTurns = true,
                cwd = primary, runtimeWorkspaceRoots = new[] { primary }, permissions = receiveOnly ? ":read-only" : ":workspace",
                model = profile.Model, config }, submit);
            var childThread = result.Child("thread");
            string id = childThread.Text("id");
            Guid uuid;
            if (!Guid.TryParseExact(id, "D", out uuid) || uuid == Guid.Empty || Paths.Same(threadId, id) ||
                !childThread.Flag("ephemeral") || !Paths.Same(childThread.Text("forkedFromId"), threadId) ||
                !ConfirmProject(result, root, profile, receiveOnly))
                throw new InvalidOperationException("Codex 未确认本次项目回合的原模型、主目录和权限范围。未发送任务。");
            if (!ProjectSourceReady(threadId, profile)) return false;
            projectTurn = new ProjectTurn { Parent = threadId, Thread = id, Client = requestId };
            var start = Request("turn/start", new { threadId = id, clientUserMessageId = requestId,
                input = new[] { new { type = "text", text = prompt, text_elements = new object[0] } },
                model = profile.Model, effort = profile.Effort }, submit);
            projectTurn.Bind(start.Child("turn").Text("id"));
            return true;
        }

        // Ephemeral threads do not expose thread/turns/list. Consume only
        // notifications matching the verified branch, turn AND client input.
        sealed class ProjectTurn
        {
            public string Parent, Thread, Client, Turn, Final, Status, Activity;
            public bool Read, Blocked;
            public long IdleSince;
            public readonly List<Map> Progress = new List<Map>();
            readonly HashSet<string> commands = new HashSet<string>();

            public bool CanReview(Map msg)
            {
                if (!Read || Status != null || msg.Text("method") != "item/commandExecution/requestApproval") return false;
                var request = msg.Child("params");
                string command = request.Text("command");
                var choices = request.ContainsKey("availableDecisions") ? request["availableDecisions"] as IList : null;
                // A match only offers the user a review. Never use a command
                // string or an agent-provided reason to authorize execution.
                return request.Text("threadId") == Thread && request.Text("turnId") == Turn &&
                    request.Text("environmentId") == "local" && request.Text("kind") == "command" &&
                    commands.Contains(request.Text("itemId")) && choices != null && choices.Contains("accept") &&
                    request.Text("additionalPermissions") == "" && request.Text("networkApprovalContext") == "" &&
                    command.Length <= 8192 && !Regex.IsMatch(command, @"[\p{Cf}\x00-\x08\x0b\x0c\x0e-\x1f\x7f]") &&
                    Regex.IsMatch(command, @"(?i)(?:^|[\s'""\\/])(?:sftp|scp)(?:\.exe)?(?=$|[\s'""])");
            }

            public void Bind(string id)
            {
                if (id == "" || (Turn != null && id != Turn))
                    throw new InvalidOperationException("临时工作回合已变化，无法核对结果。未重发。");
                Turn = id;
            }

            public void Receive(Map msg)
            {
                var data = msg.Child("params");
                if (data.Text("threadId") != Thread) return;
                string method = msg.Text("method");
                if (msg.ContainsKey("id")) { Blocked = true; return; }
                if (method == "turn/started" || method == "turn/completed")
                {
                    var turn = data.Child("turn");
                    Bind(turn.Text("id"));
                    if (method == "turn/completed") Status = turn.Text("status");
                    return;
                }
                if (method == "item/started" && Read && data.Text("turnId") == Turn)
                {
                    var started = data.Child("item");
                    if (started.Text("type") == "commandExecution" && started.Text("id") != "")
                        commands.Add(started.Text("id"));
                }
                if (method != "item/completed") return;
                Bind(data.Text("turnId"));
                var item = data.Child("item");
                commands.Remove(item.Text("id"));
                if (item.Text("type") == "userMessage")
                {
                    if (item.Text("clientId") != Client)
                        throw new InvalidOperationException("临时回合混入其他输入，不采纳本次结果。");
                    Read = true;
                }
                if (!Read || item.Text("type") != "agentMessage") return;
                string phase = item.Text("phase");
                if (phase == "final_answer" || phase == "") Final = item.Text("text").Trim();
                if (phase == "commentary" && Progress.Count < 64 && item.Text("text").Length <= 1400)
                    Progress.Add(item);
            }
        }

        ProjectTurn projectTurn;

        string ReadProjectTurn(string source, string client, out bool read, Action<Map> observe)
        {
            var current = projectTurn;
            read = false;
            if (current.Parent != source || current.Client != client)
                throw new InvalidOperationException("项目工作回执不属于本次请求。");
            // Metadata read also drains the event stream via Request().
            if (current.Status == null)
            {
                var thread = Request("thread/read", new { threadId = current.Thread, includeTurns = false }).Child("thread");
                if (thread.Text("id") != current.Thread || !thread.Flag("ephemeral"))
                    throw new InvalidOperationException("临时工作会话已失去关联，未重复派发。");
                // The parent may be idle while the temporary branch is working.
                // A userMessage proves delivery, never ongoing computation.
                current.Activity = ThreadActivity(thread.Child("status")) ?? "idle";
                if (current.Activity != "idle") current.IdleSince = 0;
                else if (current.IdleSince == 0) current.IdleSince = Shared.Now;
            }
            read = current.Read;
            if (read && observe != null && current.Progress.Count > 0)
            {
                observe(new Map { { "items", current.Progress.ToArray() } });
                current.Progress.Clear();
            }
            if (current.Status == null && (current.IdleSince == 0 || Shared.Now - current.IdleSince < 12000))
            {
                TurnRunning = read && current.Activity == "thinking";
                return null;
            }
            if (current.Status != "completed" || !read || string.IsNullOrWhiteSpace(current.Final))
                throw new InvalidOperationException(current.Blocked ?
                    "工作需要额外的客户端授权。房间未代为批准，请核对项目范围与工作结果。" :
                    "未收到可核实的项目结果，请先核对文件和任务进度。未自动重发。");
            return current.Final;
        }
    }
}
