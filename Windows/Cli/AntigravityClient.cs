using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AgentRoom
{
    // Runs in the designated Antigravity conversation's environment. The
    // language-service address and session credentials never leave that process
    // tree, and are never read from another process or written to room data.
    internal sealed partial class AntigravityClient
    {
        readonly Room room;
        readonly CodexLink link;
        readonly string thread;
        readonly string program;
        readonly bool team;
        readonly string instance = Guid.NewGuid().ToString("N");
        volatile bool sending;

        AntigravityClient(Arguments args)
        {
            team = args.Has("team");
            if (!team)
            {
                room = Catalog.Load(Paths.Current);
                room.RequireValid();
            }
            link = team ? CodexLink.Default() : CodexLink.Load(room);
            if (link == null || !link.HasDelegate) throw new InvalidOperationException("请先绑定 Antigravity RoomAdmin。");
            Guid id;
            if (!Guid.TryParseExact(Shared.Env("ANTIGRAVITY_CONVERSATION_ID"), "D", out id) || id == Guid.Empty)
                throw new InvalidOperationException("请在指定的 Antigravity 对话内运行此命令。");
            thread = id.ToString();
            program = args.Has("agentapi") ? Paths.Full(args.Get("agentapi")) :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\antigravity\resources\bin\language_server.exe");
        }

        public static Map Run(Arguments args)
        {
            string op = args.Word(1);
            if (args.Word(0) == "invite" ? op != "accept" :
                !new[] { "connect", "listen" }.Contains(op))
                throw new ArgumentException("不支持的 Antigravity 操作。");
            var client = new AntigravityClient(args);
            if (op == "accept" && client.team) throw new ArgumentException("需要指定受邀房间。");
            if (op != "accept" && client.thread != client.link.ag_thread)
                throw new InvalidOperationException("只能从指定的 Antigravity RoomAdmin 对话执行此操作。");
            if (op == "connect" || op == "listen")
            {
                args.Require(2);
                if (!Paths.Same(Path.GetFileName(client.program), "language_server.exe") || !File.Exists(client.program))
                    throw new FileNotFoundException("请通过 --agentapi 指定 Antigravity 的 language_server.exe 完整路径。");
                if (Shared.Env("ANTIGRAVITY_LS_ADDRESS").Length == 0)
                    throw new InvalidOperationException("Antigravity 本机接口不可用。请在指定对话中重试。");
                return client.Listen();
            }
            args.Require(3);
            var req = client.Message("invite.accept");
            req["code"] = args.Word(2);
            string member = MemberId.Parse(args.Get("as")).Name;
            req["agent"] = member;
            req["token"] = Client.Token(client.room, new MemberNames(client.room).Login(member));
            return Ipc.Call(client.room, req);
        }

        Map Message(string op)
        {
            return new Map { { "op", op }, { "binding", link.key }, { "thread", thread } };
        }

        // Escape each argument according to Windows' argv rules. No cmd.exe,
        // PowerShell evaluation, or interpolation into an executable script.
        static string Args(params string[] values)
        {
            var line = new StringBuilder();
            foreach (string value in values)
            {
                if (line.Length > 0) line.Append(' ');
                line.Append('"');
                int count = 0;
                foreach (char c in value)
                {
                    if (c == '\\') { count++; continue; }
                    line.Append('\\', c == '"' ? count * 2 + 1 : count);
                    line.Append(c);
                    count = 0;
                }
                line.Append('\\', count * 2).Append('"');
            }
            return line.ToString();
        }

        Map AgentApi(params string[] args)
        {
            var info = new ProcessStartInfo(program, "agentapi " + Args(args)) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardOutputEncoding = Shared.Utf8, StandardErrorEncoding = Shared.Utf8,
                WorkingDirectory = link.project };
            using (var p = Process.Start(info))
            {
                p.BeginErrorReadLine();
                var output = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(20000)) { try { p.Kill(); } catch (InvalidOperationException) {}
                    throw new TimeoutException("Antigravity 本机接口响应超时。"); }
                if (p.ExitCode == 0 && output.Wait(2000))
                {
                    // Do not surface raw errors, metadata or diagnostic output.
                    try
                    {
                        var reply = Map.Parse(output.Result);
                        if (reply.ContainsKey("response") && reply.Text("error").Length == 0)
                            return reply.Child("response");
                    }
                    catch (Exception) {}
                }
                throw new InvalidOperationException("Antigravity 本机接口未成功响应。请检查客户端权限和连接。");
            }
        }

        bool CheckProject()
        {
            Map meta;
            try { meta = AgentApi("get-conversation-metadata", thread).Child("conversationMetadata").Child("metadata"); }
            catch (TimeoutException) { return false; }
            catch (InvalidOperationException) { return false; }
            string expected = string.IsNullOrEmpty(link.ag_project) ? projectId : link.ag_project;
            if (meta.Count == 0 || string.IsNullOrEmpty(meta.Text("projectId")) ||
                (!string.IsNullOrEmpty(expected) && !Paths.Same(meta.Text("projectId"), expected)))
                throw new InvalidOperationException("未能核对 Antigravity 目标项目。请检查对话和项目 ID。");
            projectId = meta.Text("projectId");
            return true;
        }

        // Keep the foreground process under Antigravity's background terminal.
        // A detached child can be reclaimed as soon as the command exits.
        Map Listen()
        {
            bool created;
            string name = team ? "agent-room-team-" + link.team : Ipc.Name(room) + "-ag-" + link.key;
            // A pre-Auto listener may still be hosted by an older managed
            // terminal. Its mutex must not block the upgraded connector.
            using (var singleton = new Mutex(false, @"Local\" + name + "-" + Shared.Version, out created))
            {
                if (!created) throw new InvalidOperationException("此房间已有 Antigravity 连接器。");
                if (!CheckProject()) throw new InvalidOperationException("无法连接 Antigravity 本机服务。请在管理对话中重新连接。");
                long checkedAt = Shared.Now;
                int failures = 0;
                while (true)
                {
                    // Retry transient outages without claiming work or
                    // inheriting another conversation's binding.
                    if (!team && !File.Exists(room.FileAt(Catalog.MetaFile))) break;
                    var active = team ? CodexLink.Default() : CodexLink.Load(room);
                    if (active == null || active.ag_thread != thread || active.ag_project != link.ag_project ||
                        (team ? active.team != link.team : active.key != link.key)) break;
                    if (Shared.Now - checkedAt > 45000)
                    {
                        if (!CheckProject())
                        {
                            if (++failures >= 5) throw new InvalidOperationException("Antigravity 本机服务已断开，请在管理对话中重新连接。");
                            Thread.Sleep(2500 * failures);
                            continue;
                        }
                        failures = 0;
                        checkedAt = Shared.Now;
                    }
                    foreach (var member in team ? CodexLink.TeamRooms(link) : new[] { room })
                    {
                        if (!File.Exists(member.FileAt("roomd.pid"))) continue;
                        try
                        {
                            var local = team ? CodexLink.Load(member) : active;
                            if (local != null && local.ag_thread == thread && local.ag_project == link.ag_project &&
                                local.team == link.team) Dispatch(member, local);
                        }
                        // A stopped or restarting room must not disconnect other rooms.
                        catch (TimeoutException) { }
                        catch (IOException) { }
                        catch (InvalidOperationException) { }
                    }
                    Thread.Sleep(2200);
                }
                return new Map { { "connected", false } };
            }
        }

        void Dispatch(Room destination, CodexLink local)
        {
            // A native send may take longer than the heartbeat lease. Keep
            // checking in with every room, but never dequeue a second send.
            bool busy = sending;
            var req = Message(busy ? "ag.heartbeat" : "ag.take");
            req["binding"] = local.key;
            req["version"] = Shared.Version;
            req["listener"] = instance;
            req["auto"] = !string.IsNullOrWhiteSpace(Shared.Env("ANTIGRAVITY_CSRF_TOKEN"));
            req["observe"] = true;
            var response = Ipc.Call(destination, req, 2500);
            if (busy || response.Flag("standby")) return;
            var work = response.Child("dispatch");
            if (work.Count == 0)
            {
                ReportActivity(destination, local, response);
                return;
            }
            sending = true;
            ThreadPool.QueueUserWorkItem(_ => {
                try { Send(destination, local, work); }
                catch (Exception ex)
                {
                    var failed = Message("ag.failed");
                    failed["binding"] = local.key;
                    failed["code"] = work.Text("code");
                    if (ex is AutoPresetException) failed["reason"] = "auto";
                    else if (ex is ArgumentException && work.Text("mode") == "new") failed["reason"] = "model";
                    try { Ipc.Call(destination, failed); }
                    catch (Exception) { } // The room may have restarted or already consumed the receipt.
                }
                finally { sending = false; }
            });
        }

        void Send(Room destination, CodexLink local, Map work)
        {
            string title = "--title=" + work.Text("title");
            if (work.Text("mode") == "new")
            {
                string model = GeminiModel.LaunchId(MemberId.Parse(work.Text("profile")));
                if (work.Text("review", "auto") == "auto")
                {
                    string target = CreateAutoConversation(work.Text("title"), model);
                    RegisterTarget(destination, local, work, target);
                    AgentApi("send-message", title, target, work.Text("prompt"));
                }
                else
                {
                    var created = AgentApi("new-conversation", "--model=" + model, title, work.Text("prompt"));
                    Guid id;
                    if (Guid.TryParseExact(created.Text("conversationId", created.Text("cascadeId")), "D", out id))
                        RegisterTarget(destination, local, work, id.ToString());
                }
            }
            else
            {
                Guid target;
                if (!Guid.TryParseExact(work.Text("target"), "D", out target) || target == Guid.Empty)
                    throw new ArgumentException("无效的目标对话。");
                AgentApi("send-message", title, target.ToString(), work.Text("prompt"));
            }
        }
    }
}
