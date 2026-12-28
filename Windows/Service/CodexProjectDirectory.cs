using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AgentRoom
{
    // A project can exist without a usable thread. Presentation keys identify
    // sidebar groups; workspace keys are reserved for real, verified routes.
    internal sealed class CodexProjectDirectory
    {
        public readonly Map State;
        readonly Dictionary<string,Map> desktop = new Dictionary<string,Map>();
        readonly Dictionary<string,string> claims = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        readonly string onlyHost;
        Map index = new Map();
        string warning = "";
        Map collected;
        bool synced;
        readonly long originalRevision;
        public bool HasDesktop { get { return desktop.Count != 0; } }
        public bool MissingTitles
        {
            get
            {
                var existing = new HashSet<string>(index.Rows("projects")
                    .Select(p => CodexRemoteIndex.Key(p.Text("hostId"), p.Text("projectId"))));
                return desktop.Keys.Any(key => !existing.Contains(key));
            }
        }

        public CodexProjectDirectory(bool remote, string onlyHost)
        {
            this.onlyHost = onlyHost;
            State = new Map();
            try
            {
                string home = Paths.Full(Shared.Env("CODEX_HOME", Path.Combine(Paths.User, ".codex")));
                string sqlite = Path.Combine(home, ".codex-global-state.sqlite");
                string legacy = Path.Combine(home, ".codex-global-state.json");
                if (File.Exists(sqlite))
                {
                    Paths.NoLinks(sqlite);
                    State = Database.ReadCodexProjects(sqlite, remote);
                }
                else if (File.Exists(legacy))
                {
                    Paths.NoLinks(legacy);
                    var old = Map.Parse(Shared.Read(legacy, Shared.MaxBytes));
                    foreach (string key in new[] { "local-projects", "remote-projects", "thread-project-assignments" })
                        if ((remote || key != "remote-projects") && old.ContainsKey(key)) State[key] = old[key];
                }
            }
            catch (Exception) { warning = "Codex 项目清单暂不可读，请稍后刷新"; }

            if (!remote) return;
            foreach (var row in State.Rows("remote-projects"))
            {
                string host = row.Text("hostId"), project = row.Text("id"), root = row.Text("remotePath");
                if (!CodexRemoteIndex.IsControlHost(host) || !CodexRemoteIndex.ValidId(project)) continue;
                string key = CodexRemoteIndex.Key(host, project);
                string name = CodexRemoteIndex.Clean(row.Text("label"), 160);
                if (name == "") name = CodexRemoteIndex.Clean(root.TrimEnd('/').Split('/').Last(), 160);
                string label = "Remote Control · " + host.Substring(Math.Max("remote-control:".Length, host.Length - 8));
                desktop[key] = new Map { { "project_key", key }, { "remote", true }, { "desktop", true },
                    { "project", name == "" ? "未命名远程项目" : name }, { "host", label },
                    { "root", CodexRemoteIndex.Clean(root, 1024) } };
            }
            if (!HasDesktop) return;
            originalRevision = CodexRemoteIndex.Revision;
            index = CodexRemoteIndex.Load();
            foreach (var pair in State.Child("thread-project-assignments"))
            {
                var value = pair.Value as IDictionary<string, object>;
                if (value == null) continue;
                var item = new Map(value);
                string key = SourceKey(item);
                if (item.Text("projectKind") == "remote" && desktop.ContainsKey(key)) Claim(claims, pair.Key, key);
                else if (item.Text("projectKind") == "local" || CodexRemoteIndex.IsControlHost(item.Text("hostId")))
                    claims[pair.Key] = "";
            }
        }

        public static string SourceKey(Map row)
        {
            return CodexRemoteIndex.Key(row.Text("hostId"), row.Text("projectId"));
        }

        public List<Map> Sources()
        {
            return State.Rows("remote-projects").Where(p => CodexRemoteIndex.IsControlHost(p.Text("hostId")) &&
                CodexRemoteIndex.ValidId(p.Text("id"))).Select(p => new Map { { "hostId", p.Text("hostId") },
                    { "projectId", p.Text("id") } }).ToList();
        }

        public bool Owns(Map thread)
        {
            string assigned;
            Guid id;
            return Guid.TryParseExact(thread.Text("id"), "D", out id) && id != Guid.Empty &&
                claims.TryGetValue(id.ToString(), out assigned) && assigned == SourceKey(thread);
        }

        // Labels are presentation data. The listener verifies the live target.
        public string BridgeProject(string host, string project, string id)
        {
            if (!CodexRemoteIndex.IsControlHost(host)) return "";
            string direct = CodexRemoteIndex.Key(host, project), assigned;
            if (desktop.ContainsKey(direct)) return direct;
            if (claims.TryGetValue(id, out assigned) && desktop.ContainsKey(assigned) &&
                Sources().Any(p => p.Text("hostId") == host && SourceKey(p) == assigned)) return assigned;
            return "";
        }

        public DesktopTarget ResolveTarget(string workspace, string id, string profile, bool invitation)
        {
            // After acceptance the channel is pinned to its host, project
            // and thread. Renaming a conversation does not move that channel.
            var source = Sources().FirstOrDefault(p => workspace.StartsWith(SourceKey(p) + ":", StringComparison.Ordinal));
            if (source == null) throw new InvalidOperationException("远程项目已更改或暂不可读，请在 Codex 恢复原连接。");
            var target = new Map(source) { { "id", id } };
            if (!Owns(target))
                throw new InvalidOperationException("Codex 已无法确认此对话仍在原主机和项目中。请刷新远程目录。");
            if (invitation)
            {
                var saved = index.Rows("threads").FirstOrDefault(t => t.Text("id") == id && SourceKey(t) == SourceKey(source));
                if (saved == null || DesktopTarget.WorkspaceKey(saved) != workspace ||
                    saved.Text("model") + "-" + saved.Text("reasoningEffort") != profile)
                    throw new InvalidOperationException("对话、标题或模型已变化，请刷新远程目录后重新选择。");
                target = saved;
            }
            return new DesktopTarget(target, profile, invitation);
        }

        public void Refresh(CodexConnection rpc, string admin)
        {
            if (!HasDesktop || onlyHost != null) return;
            try
            {
                collected = CodexRemoteIndex.Collect(rpc, admin, new HashSet<string>(desktop.Keys));
            }
            catch (Exception)
            {
                warning = "当前连接未能从 Codex 桌面版同步标题";
            }
        }

        // Commit only after the room rechecks its binding and permission
        // generation. A newer import from a different room takes precedence.
        public void PublishTitles()
        {
            if (!HasDesktop) return;
            try
            {
                if (originalRevision == CodexRemoteIndex.Revision)
                {
                    if (collected == null) return;
                    CodexRemoteIndex.Save(collected, originalRevision);
                    synced = true;
                }
                index = CodexRemoteIndex.Load();
            }
            catch (Exception) { warning = "未能保存远程目录，已保留上次标题"; }
        }

        // A repeated ID on two hosts must not silently move a conversation.
        static void Claim(Dictionary<string,string> map, string id, string key)
        {
            if (id == "" || key == "") return;
            string other;
            map[id] = map.TryGetValue(id, out other) && other != key ? "" : key;
        }

        static string ServerKey(Map row)
        {
            string project = row.Text("project_id");
            if (project == "") return row.Text("workspace", "current");
            return "server:" + Shared.Digest((row.Flag("remote") ? "ssh:" + row.Text("host") : "local") + "\n" + project);
        }

        public Map Merge(CodexLink pinned, IEnumerable<Map> projects, IEnumerable<Map> connected)
        {
            var groups = new Dictionary<string,Map>();
            var titles = new List<Map>();
            var control = new List<Map>();
            var linked = new Dictionary<string,string>();
            var live = connected.ToList();
            var liveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var byId = new Dictionary<string,string>(claims, StringComparer.OrdinalIgnoreCase);
            var seenHosts = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var current = CodexWorkspace.Local(pinned, pinned.project);
            foreach (var p in index.Rows("projects"))
            {
                Map project;
                string label = p.Text("hostDisplayName");
                if (label != "" && desktop.TryGetValue(CodexRemoteIndex.Key(p.Text("hostId"), p.Text("projectId")), out project))
                    project["host"] = label;
            }
            foreach (var pair in desktop)
                if (onlyHost == null || Paths.Same(onlyHost, pair.Value.Text("host"))) groups[pair.Key] = pair.Value;
            // A saved title alone must never relabel a live session. Confirm
            // ownership from current Codex assignments, or an exact live
            // project ID and an unambiguous thread on the same project.
            var indexed = index.Rows("threads").ToList();
            var verified = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in indexed)
            {
                string key = CodexRemoteIndex.Key(row.Text("hostId"), row.Text("projectId"));
                if (desktop.ContainsKey(key)) Claim(verified, row.Text("id") + "\n" + row.Text("projectId"), key);
            }
            foreach (var row in live.Where(t => t.Flag("remote")))
            {
                string id = row.Text("id"), verifiedKey;
                Claim(seenHosts, id, row.Text("host"));
                if (verified.TryGetValue(id + "\n" + row.Text("project_id"), out verifiedKey)) Claim(byId, id, verifiedKey);
            }
            foreach (var pair in seenHosts) if (pair.Value == "") byId[pair.Key] = "";
            foreach (var row in live)
            {
                if (!row.Flag("remote")) continue;
                string key, id = row.Text("id");
                if (!byId.TryGetValue(id, out key) || string.IsNullOrEmpty(key)) continue;
                liveIds.Add(key + "\n" + id);
                if (row.Text("project_id") != "") Claim(linked, ServerKey(row), key);
            }
            // Group live rows by server project. Project identity is stable
            // even when an individual thread uses a subdirectory or worktree.
            var currentIds = new HashSet<string>(live.Where(t => t.Text("workspace") == "" && t.Text("project_id") != "")
                .Select(ServerKey));
            foreach (var row in live.Concat(projects))
            {
                bool thread = row.ContainsKey("workspace");
                string key = ServerKey(row);
                if (!row.Flag("remote") && ((thread && row.Text("workspace") == "") || currentIds.Contains(key) ||
                    (!thread && currentIds.Count == 0 && current.Matches(row.Text("root"))))) key = "current";
                string mapped;
                if (row.Flag("remote"))
                {
                    // Bind only on exact thread UUID evidence from a live host.
                    // Never infer a host from a duplicate label or directory.
                    if (!byId.TryGetValue(row.Text("id"), out mapped))
                        linked.TryGetValue(key, out mapped);
                    if (!string.IsNullOrEmpty(mapped))
                    {
                        key = mapped;
                        var match = desktop[key];
                        row["project"] = match["project"];
                        row["host_display"] = match["host"];
                        groups[key] = match;
                    }
                }
                if (key == "") key = "current";
                row["project_key"] = key;
                if (!groups.ContainsKey(key))
                    groups[key] = new Map { { "project_key", key }, { "project", row.Text("project") },
                        { "root", row.Text("root") }, { "host", row.Text("host") }, { "remote", row.Flag("remote") } };
                if (thread) groups[key]["available"] = groups[key].Number("available") + 1;
            }
            foreach (var row in indexed)
            {
                Map project;
                string key = CodexRemoteIndex.Key(row.Text("hostId"), row.Text("projectId"));
                string id = row.Text("id");
                string assigned;
                if (!groups.TryGetValue(key, out project) ||
                    (claims.TryGetValue(id, out assigned) && assigned != key) ||
                    Paths.Same(id, pinned.thread) || Paths.Same(id, pinned.ag_thread)) continue;
                string model = row.Text("model"), effort = row.Text("reasoningEffort");
                var entry = new Map(project) { { "id", id },
                    { "title", row.Text("title") == "" ? "未命名对话 · " + id.Substring(0, 8) : row.Text("title") },
                    { "profile", model == "" || effort == "" ? "" : model + "-" + effort } };
                if (entry.Text("profile") != "" && Owns(row))
                {
                    entry["workspace"] = DesktopTarget.WorkspaceKey(row);
                    entry["control"] = true;
                    entry["model"] = model;
                    entry["effort"] = effort;
                    control.Add(entry);
                    if (!liveIds.Contains(key + "\n" + id)) project["available"] = project.Number("available") + 1;
                }
                else if (!liveIds.Contains(key + "\n" + id))
                {
                    entry["directory_only"] = true;
                    titles.Add(entry);
                }
            }
            return new Map { { "projects", groups.Values.ToList() }, { "directory_threads", titles }, { "control_threads", control },
                { "remote_count", groups.Values.Count(g => g.Flag("remote")) },
                { "desktop_count", groups.Values.Count(g => g.Flag("desktop")) },
                { "directory_at", index.Text("observed") }, { "directory_synced", synced },
                { "directory_warning", warning } };
        }
    }
}
