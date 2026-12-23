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

        void CheckProject()
        {
            var meta = AgentApi("get-conversation-metadata", thread).Child("conversationMetadata").Child("metadata");
            if (meta.Count == 0 || (!string.IsNullOrEmpty(link.ag_project) && !Paths.Same(meta.Text("projectId"), link.ag_project)))
                throw new InvalidOperationException("未能核对 Antigravity 目标项目。请检查对话和项目 ID。");
            projectId = meta.Text("projectId");
        }

        // Keep the foreground process under Antigravity's background terminal.
        // A detached child can be reclaimed as soon as the command exits.
        Map Listen()
        {
            bool created;
            string name = team ? "agent-room-team-" + link.team : Ipc.Name(room) + "-ag-" + link.key;
            // A pre-Auto listener may still be hosted by an older managed
            // terminal. Its mutex must not block the upgraded connector.
            using (var singleton = new Mutex(false, @"Local\" + name + "-auto", out created))
            {
                if (!created) throw new InvalidOperationException("此房间已有 Antigravity 连接器。");
                CheckProject();
                long checkedAt = Shared.Now;
                bool wait = false;
                while (true)
                {
                    // On disconnect, unbind, room stop or project change, exit.
                    // No model runs while the local event is idle.
                    if (Shared.Now - checkedAt > 90000)
                    {
                        CheckProject();
                        checkedAt = Shared.Now;
                    }
                    if (!team) wait = !Dispatch(room, link, wait);
                    else
                    {
                        var active = CodexLink.Default();
                        if (active == null || active.team != link.team) return new Map { { "connected", false } };
                        foreach (var member in CodexLink.TeamRooms(link))
                        {
                            if (!File.Exists(member.FileAt("roomd.pid"))) continue;
                            try
                            {
                                var local = CodexLink.Load(member);
                                if (local != null && local.team == link.team) Dispatch(member, local, false);
                            }
                            // A stopped room must not disconnect other rooms.
                            catch (TimeoutException) { }
                            catch (IOException) { }
                            catch (InvalidOperationException) { }
                        }
                        Thread.Sleep(2200);
                    }
                }
            }
        }

        bool Dispatch(Room destination, CodexLink local, bool wait)
        {
            var req = Message("ag.take");
            req["binding"] = local.key;
            req["wait"] = wait;
            req["auto"] = true;
            req["observe"] = true;
            var response = Ipc.Call(destination, req, 10500);
            var work = response.Child("dispatch");
            if (work.Count == 0)
            {
                ReportActivity(destination, local, response);
                return false;
            }
            try { Send(destination, local, work); }
            catch (Exception ex)
            {
                var failed = Message("ag.failed");
                failed["binding"] = local.key;
                failed["code"] = work.Text("code");
                if (ex is AutoPresetException) failed["reason"] = "auto";
                try { Ipc.Call(destination, failed); }
                catch (InvalidOperationException) { }
                CheckProject();
            }
            return true;
        }

        void Send(Room destination, CodexLink local, Map work)
        {
            string title = "--title=" + work.Text("title");
            if (work.Text("mode") == "new")
            {
                var member = MemberId.Parse(work.Text("profile"));
                string model = member.Model;
                if (model == "gemini-hydrogen") model = "gemini-4-hydrogen";
                model += "-" + member.Effort;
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
