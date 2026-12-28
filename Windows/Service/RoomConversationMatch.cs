using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        static string ConversationLabel(Map target)
        {
            string project = target.Text("project");
            return (target.Flag("remote") ? "远程 " + target.Text("host_display", target.Text("host")) + " · " : "") +
                (project == "" ? "" : project + " / ") + "「" + Short(target.Text("title"), 85) + "」";
        }

        // Search only the authorized directory, using the fields supplied by RoomAdmin.
        List<Map> MatchExisting(Map catalog, string project, string host, string id, string title,
            bool remote, bool local, string selectedClient, string note)
        {
            if (!Allows(InviteMembers)) throw new InvalidOperationException("邀请成员已关闭，请在成员页的管理权限中开启。");
            if (remote && !Allows(OtherProjects | RemoteProjects))
                throw new InvalidOperationException("远程邀请已关闭，请在成员页的管理权限中开启。");
            var candidates = new List<Map>();
            foreach (string client in new[] { "codex", "antigravity" })
            {
                if (selectedClient != "" && selectedClient != client) continue;
                var rows = catalog.Rows(client + "_threads");
                if (client == "codex") rows = rows.Concat(catalog.Rows("other_threads")).Concat(catalog.Rows("directory_threads"));
                foreach (var thread in rows)
                {
                    if (remote && !thread.Flag("remote")) continue;
                    if (catalog.Flag("includes_ssh") && !thread.Text("workspace").StartsWith("ssh:", StringComparison.Ordinal)) continue;
                    if (host != null && !Paths.Same(host, thread.Text("host")) && !Paths.Same(host, thread.Text("host_display"))) continue;
                    if (project != null && !Paths.Same(thread.Text("project"), project) &&
                        !Paths.Same(thread.Text("root"), project)) continue;
                    thread["op"] = "invite";
                    thread["mode"] = "existing";
                    thread["client"] = client;
                    thread["target"] = thread.Text("id");
                    candidates.Add(thread);
                }
            }
            if (local && !remote) candidates = candidates.Where(c => !c.Flag("remote")).ToList();
            // Prefer the latest explicit title after a clarification. Never
            // resolve a short substring over an exact title.
            var matches = new List<Map>();
            if (id != "") matches = candidates.Where(c => Paths.Same(c.Text("id"), id) &&
                (title == "" || Paths.Same(c.Text("title"), title))).ToList();
            else if (title != "") matches = candidates.Where(c => Paths.Same(title, c.Text("title"))).ToList();
            // A newly created remote conversation may not yet have a cached
            // title. Pin a single *project* now, then resolve a unique exact
            // title from that host after submission, never on a keystroke.
            if (project != null && !local && !catalog.Flag("includes_ssh") && Allows(DirectoryRights) &&
                (id != "" || title != "") && matches.All(m => m.Flag("directory_only")) && selectedClient != "antigravity")
            {
                var projects = catalog.Rows("projects").Where(p =>
                    (!remote || p.Flag("remote")) && (host == null || Paths.Same(host, p.Text("host"))) &&
                    (Paths.Same(p.Text("project"), project) || Paths.Same(p.Text("root"), project))).ToList();
                if (projects.Count == 1 && (projects[0].Flag("desktop") || projects[0].Flag("bridge_managed")))
                {
                    var group = projects[0];
                    if (group.Flag("bridge_managed"))
                        throw new InvalidOperationException("监听器目录里没有对应的可邀请对话。请核对服务器状态及对话标题，未通过桌面版转发。");
                    var query = new Map { { "op", "invite" }, { "mode", "existing" }, { "client", "codex" },
                        { "remote", true }, { "lookup", true }, { "workspace", group.Text("project_key") },
                        { "project", group.Text("project") }, { "host", group.Text("host") },
                        { "title", title }, { "target", id }, { "note", note } };
                    return new List<Map> { query };
                }
                if (projects.Count > 1 && projects.Any(p => p.Flag("desktop") || p.Flag("bridge_managed")))
                    throw new InvalidOperationException("多个主机有同名项目，请补充主机名，或在成员页选择对应项目。");
            }
            if (matches.Count == 0 && id == "" && title.Length >= 2)
            {
                matches = candidates.Where(c => c.Text("title").IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                foreach (var match in matches) match["choose"] = true;
            }
            if (matches.Count == 0 && project != null && title == "" && id == "" && candidates.Count != 0)
            {
                matches = candidates;
                foreach (var choice in matches) choice["choose"] = true;
            }
            // Cached titles take part in disambiguation, never in plans. A
            // disconnected exact match must not select a different live chat.
            bool offline = matches.RemoveAll(m => m.Flag("directory_only")) != 0;
            if (offline && matches.Count == 0)
                throw new InvalidOperationException("Codex 远程目录中有匹配的对话，尚缺当前项目归属或模型信息。请在成员页同步远程目录再邀请，无需提供对话 ID。");
            if (matches.Count == 0)
            {
                if (project == null && !remote && title == "" && id == "") return null;
                string reason = catalog.Text("project_errors");
                if (!Allows(OtherProjects)) reason = "本房间的跨项目邀请已关闭。";
                if (catalog.Flag("includes_ssh") && reason == "")
                    reason = "未在指定 SSH 主机中找到目标。通过 Codex 桌面版邀请时，可直接指定远程项目和对话标题。";
                else if (!catalog.Flag("includes_ssh") && remote && project != null && catalog.Rows("projects").Any(p => p.Flag("desktop") &&
                    (Paths.Same(p.Text("project"), project) || Paths.Same(p.Text("root"), project))))
                    reason = "已找到这个 Codex 远程项目，请刷新成员页的对话目录并核对该主机的连接。";
                else if (remote && catalog.Number("remote_count") == 0 && reason == "")
                    reason = "没有发现匹配的 Codex 远程项目。请确认桌面版已连接目标主机。";
                throw new InvalidOperationException("没有找到匹配的已保存对话。" +
                    (reason == "" ? "请核对项目名、对话标题和客户端在线状态。" : reason));
            }
            foreach (var match in matches)
            {
                match["note"] = note;
                if (offline || (catalog.Text("project_errors") != "" && host == null && !local && id == ""))
                    match["choose"] = true;
            }
            return matches;
        }
    }
}
