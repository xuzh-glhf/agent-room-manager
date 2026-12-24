using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class AntigravityClient
    {
        const string Conversations = "/product.v1.ConversationService/";
        const string LanguageServer = "/exa.language_server_pb.LanguageServerService/";
        string projectId;
        readonly Dictionary<string, long> observations = new Dictionary<string, long>();

        sealed class AutoPresetException : Exception { }

        // Both values come from the dedicated conversation's own terminal.
        // Never take an address, HTTP method, header or preset from room text.
        static Map LocalCall(string service, string method, object payload, int timeout = 3500)
        {
            Uri address;
            string token = Shared.Env("ANTIGRAVITY_CSRF_TOKEN");
            if (token.Length == 0 ||
                !Uri.TryCreate("http://" + Shared.Env("ANTIGRAVITY_LS_ADDRESS"), UriKind.Absolute, out address) ||
                !address.IsLoopback || address.UserInfo.Length != 0 || address.AbsolutePath != "/" ||
                address.Query.Length != 0 || address.Fragment.Length != 0 || address.Port < 1)
                throw new InvalidOperationException("需要 Antigravity 对话的本机连接。");
            var request = (HttpWebRequest)WebRequest.Create(new Uri(address, service + method));
            request.Method = "POST";
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = timeout;
            request.ContentType = "application/json";
            request.Headers["Connect-Protocol-Version"] = "1";
            request.Headers[service == Conversations ? "x-antigravity-csrf-token" : "x-codeium-csrf-token"] = token;
            byte[] bytes = Shared.Utf8.GetBytes(Shared.Json(payload));
            request.ContentLength = bytes.Length;
            using (var output = request.GetRequestStream()) output.Write(bytes, 0, bytes.Length);
            using (var reply = (HttpWebResponse)request.GetResponse())
            {
                if (reply.StatusCode != HttpStatusCode.OK || reply.ContentLength > 2 * 1024 * 1024)
                    throw new InvalidDataException("Antigravity 本机接口返回无效响应。");
                using (var data = reply.GetResponseStream())
                using (var buffer = new MemoryStream())
                {
                    var chunk = new byte[8192];
                    int length;
                    while ((length = data.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (buffer.Length + length > 2 * 1024 * 1024) throw new InvalidDataException();
                        buffer.Write(chunk, 0, length);
                    }
                    var result = Map.Parse(Shared.Utf8.GetString(buffer.ToArray()));
                    if (result.ContainsKey("error") || result.ContainsKey("code")) throw new InvalidDataException();
                    return result;
                }
            }
        }

        string CreateMemberConversation(string title, string model, bool auto)
        {
            // The desktop agentapi launcher has no --mode. Create an empty
            // conversation and apply only that conversation's annotation before
            // handing it the invitation. Existing threads never call this path.
            try
            {
                Guid project;
                if (!Guid.TryParseExact(projectId, "D", out project) || project == Guid.Empty)
                    throw new InvalidOperationException();
                var conversation = LocalCall(Conversations, "CreateConversation", new {
                    projectId = project.ToString(), title, model
                }).Child("conversation");
                Guid target;
                if (!Guid.TryParseExact(conversation.Text("id"), "D", out target) || target == Guid.Empty ||
                    target.ToString() == thread || target.ToString() == link.thread ||
                    !Paths.Same(conversation.Child("metadata").Text("projectId"), project.ToString()))
                    throw new InvalidOperationException();
                if (auto)
                    LocalCall(LanguageServer, "UpdateConversationAnnotations", new {
                        cascadeId = target.ToString(), mergeAnnotations = true,
                        annotations = new { permissionPreset = "AGENT_PERMISSION_PRESET_AUTO" }
                    });
                return target.ToString();
            }
            catch (Exception)
            {
                if (auto) throw new AutoPresetException();
                throw new DeliveryException("create");
            }
        }

        void RegisterTarget(Room destination, CodexLink local, Map work, string target)
        {
            var started = Message("ag.started");
            started["binding"] = local.key;
            started["code"] = work.Text("code");
            started["target"] = target;
            Ipc.Call(destination, started);
        }

        string ObserveSession(string target, string workspace)
        {
            Guid id;
            if (!Guid.TryParseExact(target, "D", out id) || id == Guid.Empty || string.IsNullOrEmpty(projectId)) return null;
            var conversation = LocalCall(Conversations, "GetConversation", new { conversationId = target });
            if (conversation.ContainsKey("conversation")) conversation = conversation.Child("conversation");
            string actual = conversation.Child("metadata").Text("projectId");
            if (!Paths.Same(conversation.Text("id"), target) || string.IsNullOrEmpty(actual) ||
                (workspace == "" ? !Paths.Same(actual, projectId) : !Paths.Same(workspace, "ag:" + actual))) return null;
            string state = conversation.Child("state").Text("runState");
            if (state != "RUN_STATE_RUNNING" && state != "RUN_STATE_IDLE") return null;
            // Limit inspection to the tail of this one pending operation. Only
            // the kind of user interaction is reported, never arguments or text.
            var metadata = LocalCall(LanguageServer, "GetConversationMetadata", new { conversationId = target });
            int count = metadata.Number("numSteps");
            if (count > 0)
            {
                var page = LocalCall(LanguageServer, "GetCascadeTrajectorySteps", new {
                    cascadeId = target, stepOffset = Math.Max(0, count - 4), disableRehydration = true,
                    trajectoryVerbosity = "CLIENT_TRAJECTORY_VERBOSITY_PROD_UI"
                });
                bool input = false;
                foreach (var step in page.Rows("steps"))
                {
                    if (step.Text("status") != "CORTEX_STEP_STATUS_WAITING") continue;
                    var interaction = step.Child("requestedInteraction");
                    if (interaction.ContainsKey("permission") || interaction.ContainsKey("runCommand") ||
                        interaction.ContainsKey("openBrowserUrl") || interaction.ContainsKey("runExtensionCode") ||
                        interaction.ContainsKey("executeBrowserJavascript") || interaction.ContainsKey("deploy") ||
                        step.Flag("requiresInputApproval")) return "approval";
                    input = true;
                }
                if (input) return "input";
            }
            return state == "RUN_STATE_RUNNING" ? "thinking" : "idle";
        }

        // Observation never delays the delivery loop or starts a model turn.
        void ReportActivity(Room destination, CodexLink local, Map response)
        {
            if (Shared.Env("ANTIGRAVITY_CSRF_TOKEN").Length == 0) return;
            var watch = new List<Map>(response.Rows("watch"));
            if (watch.Count == 0) return;
            lock (observations)
            {
                long next;
                if (observations.TryGetValue(destination.id, out next) && Shared.Now < next) return;
                observations[destination.id] = long.MaxValue;
            }
            ThreadPool.QueueUserWorkItem(_ => {
                try
                {
                    foreach (var signal in watch)
                    {
                        try
                        {
                            string state = ObserveSession(signal.Text("target"), signal.Text("workspace"));
                            if (state == null) continue;
                            signal["state"] = state;
                            var req = Message("ag.activity");
                            req["binding"] = local.key;
                            req["signals"] = new[] { signal };
                            Ipc.Call(destination, req);
                        }
                        catch (Exception) { } // No guessing when a version lacks status information.
                    }
                }
                finally { lock (observations) observations[destination.id] = Shared.Now + 3000; }
            });
        }
    }
}
