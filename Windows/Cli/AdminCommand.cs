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
                case "test": return Ipc.Call(room, new Map { { "op", "admin.test" } });
                case "status":
                    if (Lifecycle.Probe(room) != null) return Ipc.Call(room, new Map { { "op", "admin.status" } });
                    return OfflineSummary(CodexLink.Load(room));
                default: throw new ArgumentException("admin 支持 bind、status、test、unbind。");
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

        static Map OfflineSummary(CodexLink link)
        {
            return new Map { { "running", false }, { "admin", link == null ? new Map { { "bound", false } } : link.Summary() } };
        }
    }
}
