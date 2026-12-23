using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentRoom
{
    // A tool call needs both the configured role and a per-stage capability.
    // A project may share an MCP server across unrelated conversations, so
    // neither the list of pending jobs nor a default "latest" is exposed.
    internal static class AdminMcp
    {
        public static void Connected(string role, bool team)
        {
            ThreadPool.QueueUserWorkItem(_ => {
                while (true)
                {
                    try
                    {
                        var link = team ? CodexLink.Default() : CodexLink.Load(Catalog.Load(Paths.Current));
                        if (link != null)
                        {
                            var rooms = team ? CodexLink.TeamRooms(link) : new[] { Catalog.Load(Paths.Current) };
                            foreach (var room in rooms)
                            {
                                if (!File.Exists(room.FileAt("roomd.pid"))) continue;
                                try
                                {
                                    var local = CodexLink.Load(room);
                                    if (local != null)
                                        Ipc.Call(room, new Map { { "op", "admin.hello" }, { "role", role }, { "binding", local.key } }, 1000);
                                }
                                catch (Exception) { } // Other rooms must keep their heartbeat.
                            }
                            if (role == "antigravity" && link.HasDelegate &&
                                Paths.Same(Shared.Env("ANTIGRAVITY_CONVERSATION_ID"), link.ag_thread) &&
                                Shared.Env("ANTIGRAVITY_LS_ADDRESS").Length > 0)
                                AntigravityClient.Run(new Arguments(team ? new[] { "ag", "listen", "--team" } : new[] { "ag", "listen" }));
                        }
                    }
                    catch (Exception) { } // Clients may outlive a restarted worker.
                    Thread.Sleep(9000);
                }
            });
        }

        public static string Role(string role)
        {
            if (role != "codex" && role != "antigravity")
                throw new ArgumentException("--admin 仅支持 codex 或 antigravity。");
            return role;
        }

        public static Map Invoke(string role, bool team, Map args)
        {
            string ticket = args.Text("ticket");
            if (!Regex.IsMatch(ticket, team ? @"\A[0-9a-f]{64}\z" : @"\A[0-9a-f]{32}\z"))
                throw new ArgumentException("需要本次唤醒的取件码。");
            Room room;
            if (team)
            {
                string roomId = ticket.Substring(0, 32);
                room = CodexLink.TeamRooms(CodexLink.Default()).SingleOrDefault(r => r.id == roomId);
                if (room == null) throw new InvalidOperationException("此房间未关联当前管理组。");
                ticket = ticket.Substring(32);
            }
            else room = Catalog.Load(Paths.Current);
            var link = CodexLink.Load(room);
            if (link == null || (role == "antigravity" && !link.HasDelegate))
                throw new InvalidOperationException("请先绑定对应的管理对话。");
            var req = new Map { { "op", "admin.mcp" }, { "role", Role(role) },
                { "tool", args.Text("op") }, { "binding", link.key }, { "code", ticket }, { "input", args } };
            var result = Ipc.Call(room, req);
            return result.Child("data");
        }
    }
}
