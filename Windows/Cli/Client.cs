using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace AgentRoom
{
    internal static class Client
    {
        internal static string Token(Room room, string agent)
        {
            Paths.CheckName(agent, true);
            if (Paths.Same(agent, "web")) throw new ArgumentException("web 是看板专用用户名。");
            string path = room.FileAt(Path.Combine("agents", agent + ".token"));
            Paths.NoLinks(path);
            using (new Gate(path))
            {
                if (!File.Exists(path))
                {
                    var acl = new FileSecurity();
                    acl.SetAccessRuleProtection(true, false);
                    using (var identity = WindowsIdentity.GetCurrent())
                        acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
                    using (var stream = new FileStream(path, FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                        4096, FileOptions.None, acl))
                    using (var writer = new StreamWriter(stream, Shared.Utf8)) writer.WriteLine(Shared.Secret());
                }
                return Shared.Read(path, 512).Trim();
            }
        }

        static int? RequestedPort()
        {
            string raw = Shared.Env("ROOM_PORT");
            int port;
            if (raw.Length == 0) return null;
            if (!int.TryParse(raw, out port)) throw new ArgumentException("ROOM_PORT 需为整数。");
            return Paths.CheckPort(port);
        }

        public static Map Start(Room room)
        {
            string source = Shared.Env("ROOM_CHAT_SRC");
            return Lifecycle.Start(room, RequestedPort(), source.Length > 0 ? Paths.Full(source) : null);
        }

        public static Map Invoke(Map input, string agent)
        {
            string op = input.Text("op");
            bool identify = op != "tail" && op != "search" && op != "status" && op != "attachment" && op != "message" && !op.EndsWith(".list") ||
                (op == "task.list" || op == "decision.list" || op == "message" || op == "tail" || op == "search") &&
                !string.IsNullOrEmpty(agent);
            if (identify) agent = MemberId.Parse(agent).Name;
            var room = Catalog.Load(Paths.Current);
            Map status = Lifecycle.Probe(room) ?? Start(room);
            if (op == "status") return status;
            if (!room.Ready) room = Catalog.Load(room.Home);
            if (identify)
            {
                input["agent"] = agent;
                input["token"] = Token(room, new MemberNames(room).Login(agent));
                // A session can opt in to reporting its own status while it
                // processes room work. The worker checks the accepted invite.
                if (op == "ask" || op == "discuss" || op == "peers" || op == "answers" || input.Flag("thinking") || (op == "presence" && input.Text("activity") == "thinking"))
                {
                    Guid current;
                    if (Guid.TryParseExact(Shared.Env("ANTIGRAVITY_CONVERSATION_ID", Shared.Env("CODEX_THREAD_ID")), "D", out current))
                        input["source_thread"] = current.ToString();
                }
            }
            if (op != "wait") return Ipc.Call(room, input);
            input["op"] = "read";
            int timeout = input.Number("timeout", 60);
            if (timeout < 0 || timeout > 86400) throw new ArgumentException("等待时间需在 0–86400 秒之间。");
            var timer = Stopwatch.StartNew();
            while (true)
            {
                Map response = Ipc.Call(room, input);
                if (((ICollection)response["messages"]).Count > 0) return response;
                int left = timeout * 1000 - (int)timer.ElapsedMilliseconds;
                if (left <= 0) { response["timed_out"] = true; return response; }
                Thread.Sleep(Math.Min(500, left));
            }
        }
    }
}
