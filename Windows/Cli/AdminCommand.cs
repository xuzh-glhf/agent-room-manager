using System;
using System.IO;

namespace AgentRoom
{
    internal static class AdminCommand
    {
        public static Map Run(Arguments args)
        {
            string op = args.Word(1);
            if (op == "defaults")
            {
                var defaults = CodexLink.Default();
                if (args.Count == 3)
                {
                    if (defaults == null || (args.Word(2) != "on" && args.Word(2) != "off"))
                        throw new ArgumentException("请先用 admin bind --default 设置默认对话，再通过 on 或 off 开关。");
                    defaults.inherit = args.Word(2) == "on";
                    CodexLink.SetDefault(defaults);
                }
                else args.Require(2);
                return new Map { { "inherit", defaults != null && defaults.inherit },
                    { "admin", defaults == null ? new Map() : defaults.Summary() } };
            }
            args.Require(2);
            var room = Catalog.Load(Paths.Current);
            room.RequireValid();
            if (!room.Ready) throw new InvalidOperationException("请先创建房间。");
            CodexLink link = null;
            switch (op)
            {
                case "bind":
                    link = CodexLink.Verify(room, args.Get("project"), args.Get("codex"), args.Get("thread"));
                    if (args.Has("ag-thread"))
                        link.SetDelegate(args.Get("ag-thread"), args.Get("ag-profile"), args.Get("ag-title"), args.Get("ag-project"));
                    if (args.Has("ag-existing"))
                        link.RegisterExisting(args.Get("ag-existing"), args.Get("existing-profile"), args.Get("existing-title"));
                    if (args.Has("default"))
                    {
                        link.team = Shared.Digest(link.project.ToUpperInvariant() + "|" + link.thread + "|" + link.ag_thread);
                        link.inherit = true;
                    }
                    break;
                case "unbind": break;
                case "ag-profile": return SetDelegateProfile(room, args);
                case "upgrade-listener": return Ipc.Call(room, new Map { { "op", "admin.upgrade" } });
                case "verify-invite":
                    return Ipc.Call(room, new Map { { "op", "invite.verify" }, { "id", args.Int("confirm-id") } });
                case "resume-invite":
                    return Ipc.Call(room, new Map { { "op", "admin.resume" }, { "id", args.Int("confirm-id") },
                        { "target", args.Get("thread") }, { "profile", MemberId.Parse(args.Get("as")).Name } });
                case "test": return Ipc.Call(room, new Map { { "op", "admin.test" } });
                case "status":
                    if (Lifecycle.Probe(room) != null) return Ipc.Call(room, new Map { { "op", "admin.status" } });
                    return OfflineSummary(CodexLink.Load(room));
                default: throw new ArgumentException("admin 支持 bind、status、ag-profile、upgrade-listener、test、unbind。");
            }
            using (new Gate(room.Home))
            {
                Room current = Catalog.Load(room.Home);
                if (current.id != room.id) throw new IOException("房间已发生变化。");
                var status = Lifecycle.Probe(current);
                if (status != null && status.Child("ping").Text("version") != Shared.Version)
                    throw new InvalidOperationException("请先使用相同版本的 room.exe 重启房间。");
                var previous = CodexLink.Load(current);
                CodexLink.Save(current, link);
                if (link != null && link.SharedTeam)
                {
                    try { CodexLink.SetDefault(link); }
                    catch { CodexLink.Save(current, previous); throw; }
                }
                if (status != null) return Ipc.Call(current, new Map { { "op", "admin.reload" } });
                return OfflineSummary(link);
            }
        }

        // Updating the visible model must not rotate the capabilities that
        // accepted a room's existing members, or cancel pending work.
        static Map SetDelegateProfile(Room room, Arguments args)
        {
            if (string.IsNullOrWhiteSpace(args.Get("ag-profile"))) throw new ArgumentException("需要 --ag-profile。");
            string profile = GeminiModel.AdminProfile(args.Get("ag-profile"));
            using (new Gate(room.Home))
            {
                if (Catalog.Load(room.Home).id != room.id) throw new IOException("房间已变化。");
                var local = CodexLink.Load(room);
                if (local == null || !local.HasDelegate) throw new InvalidOperationException("请先绑定 Antigravity 管理对话。");
                var team = args.Has("default") ? CodexLink.Default() : null;
                if (args.Has("default") && (team == null || team.team != local.team || team.ag_thread != local.ag_thread))
                    throw new InvalidOperationException("当前房间不属于这组默认管理员。");
                var status = Lifecycle.Probe(room);
                if (status != null && status.Child("ping").Text("version") != Shared.Version)
                    throw new InvalidOperationException("请先升级房间服务，或停止房间后同步。");
                string old = local.ag_profile;
                local.ag_profile = profile;
                CodexLink.Save(room, local);
                if (team != null)
                {
                    team.ag_profile = profile;
                    try { CodexLink.SetDefault(team); }
                    catch { local.ag_profile = old; CodexLink.Save(room, local); throw; }
                }
                if (status != null) Ipc.Call(room, new Map { { "op", "admin.profile" }, { "binding", local.key } });
                return new Map { { "ag_profile", profile }, { "shared_default", team != null } };
            }
        }

        static Map OfflineSummary(CodexLink link)
        {
            return new Map { { "running", false }, { "admin", link == null ? new Map { { "bound", false } } : link.Summary() } };
        }
    }
}
