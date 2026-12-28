using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class CodexBridge
    {
        public bool HasMachines { get { return machines.Count != 0; } }
        public bool CoversHost(string hostId)
        {
            return hostId != "" && machines.Values.Any(p => p.HostId == hostId);
        }

        public bool IsKnownProject(string workspace, CodexProjectDirectory directory)
        {
            return directory.Sources().Any(p => CoversHost(p.Text("hostId")) &&
                (workspace == CodexProjectDirectory.SourceKey(p) ||
                 workspace.StartsWith(CodexProjectDirectory.SourceKey(p) + ":", StringComparison.Ordinal)));
        }

        static string ServerName(Peer peer)
        {
            return peer.Label != "" ? peer.Label : peer.Host != "" ? peer.Host : "监听器 " + peer.Key.Substring(0, 8);
        }

        // No draft, message, title query, filesystem path or caller-supplied RPC
        // name is sent to a server. Each page is a fixed metadata-only operation.
        List<Map> Pages(Peer peer, Connection conn, string operation, Func<bool> allowed)
        {
            var rows = new List<Map>();
            var cursors = new HashSet<string>();
            string cursor = "";
            do
            {
                if (!cursors.Add(cursor) || cursors.Count > 128 || cursor.Length > 4096 || !allowed())
                    throw new InvalidDataException();
                Map page;
                lock (conn)
                {
                    if (stopped || conn != Volatile.Read(ref peer.Live) || !peer.CanEnroll)
                        throw new InvalidOperationException();
                    try { page = conn.Call(new Map { { "op", operation }, { "cursor", cursor } }); }
                    catch { conn.Dispose(); throw; }
                }
                if (page.Text("state") != "catalog" || !(page.ContainsKey("rows") && page["rows"] is System.Collections.IList))
                    throw new InvalidDataException();
                rows.AddRange(page.Rows("rows"));
                if (rows.Count > 10000) throw new InvalidDataException();
                cursor = page.Text("cursor");
            } while (cursor.Length != 0);
            return rows;
        }

        // Ignore old Desktop entries for paired hosts, including when offline.
        // A title match on its own can never establish a server identity.
        public void AddCatalog(Map result, CodexLink pinned, CodexProjectDirectory directory, string onlyHost,
            List<string> errors, Func<bool> allowed, bool preview)
        {
            if (!HasMachines || onlyHost == "") return;
            var groups = result.Rows("projects").ToDictionary(p => p.Text("project_key"));
            var managed = new HashSet<string>(directory.Sources().Where(p => CoversHost(p.Text("hostId")))
                .Select(CodexProjectDirectory.SourceKey));
            foreach (var item in groups.Where(pair => managed.Contains(pair.Key)))
                item.Value["bridge_managed"] = true;
            var direct = new List<Map>();
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!preview && Error == null)
            {
                // Start all eligible connections before waiting for the first.
                var selected = machines.Values.Where(p => onlyHost == null || p.Label == "" ||
                    Paths.Same(onlyHost, p.Label) || Paths.Same(onlyHost, p.Host)).ToList();
                if (!allowed()) throw new InvalidOperationException("远程邀请权限已变更。");
                foreach (var peer in selected) Start(peer);
                long deadline = Shared.Now + 5000;
                foreach (var peer in selected)
                {
                    if (!allowed()) throw new InvalidOperationException("远程邀请权限已变更。");
                    while (!stopped && Volatile.Read(ref peer.Live) == null && peer.Status == "connecting" &&
                        Shared.Now < deadline) Thread.Sleep(60);
                    var conn = Volatile.Read(ref peer.Live);
                    string host = ServerName(peer);
                    if (onlyHost != null && !Paths.Same(onlyHost, host) && !Paths.Same(onlyHost, peer.Host)) continue;
                    if (conn == null || !peer.CanEnroll)
                    {
                        errors.Add(host + (conn == null ? "（监听器未连接）" : "（请升级监听器并启用自动登记）"));
                        continue;
                    }
                    try
                    {
                        var names = Pages(peer, conn, "projects", allowed).Where(p => CodexRemoteIndex.ValidId(p.Text("id")))
                            .ToDictionary(p => p.Text("id"), p => CodexRemoteIndex.Clean(p.Text("name"), 160));
                        var threads = Pages(peer, conn, "threads", allowed);
                        var seen = new HashSet<Guid>();
                        foreach (var row in threads)
                        {
                            Guid id;
                            string project = row.Text("project"), stamp = row.Text("stamp");
                            if (!CodexRemoteIndex.ValidId(project) || !Regex.IsMatch(stamp, @"\A[a-f0-9]{64}\z") ||
                                !Guid.TryParseExact(row.Text("id"), "D", out id) || id == Guid.Empty ||
                                !seen.Add(id) || Paths.Same(id.ToString(), pinned.thread) || Paths.Same(id.ToString(), pinned.ag_thread)) continue;
                            MemberId member;
                            try { member = MemberId.Create(row.Text("model"), row.Text("effort")); }
                            catch (ArgumentException) { continue; }
                            string title = CodexRemoteIndex.Clean(row.Text("title"), 240);
                            string projectName;
                            names.TryGetValue(project, out projectName);
                            string key = directory.BridgeProject(peer.HostId, project, id.ToString());
                            Map group;
                            if (key == "") key = "listener:" + Shared.Digest(peer.Key + "\n" + project);
                            if (!groups.TryGetValue(key, out group))
                            {
                                if (string.IsNullOrWhiteSpace(projectName)) projectName = CodexRemoteIndex.Clean(row.Text("folder"), 160);
                                group = new Map { { "project_key", key }, { "remote", true }, { "root", "" },
                                    { "project", string.IsNullOrEmpty(projectName) ? "未命名远程项目" : projectName } };
                                groups.Add(key, group);
                            }
                            group["bridge_managed"] = true;
                            group["host"] = host;
                            group["host_display"] = host;
                            var entry = new Map(group) {
                                { "id", id.ToString() }, { "title", title == "" ? "未命名对话 · " + id.ToString().Substring(0, 8) : title },
                                { "workspace", Prefix + peer.Key + ":" + stamp }, { "project_id", project },
                                { "profile", member.Name }, { "model", member.Model }, { "effort", member.Effort },
                                { "control", true }, { "bridge", true }
                            };
                            direct.Add(entry);
                            live.Add(id.ToString());
                        }
                    }
                    catch (Exception) { errors.Add(host + "（无法读取监听器目录，请刷新列表）"); }
                }
            }
            else if (!preview && Error != null) errors.Add(Error);
            foreach (var key in new[] { "control_threads", "directory_threads" })
                result[key] = result.Rows(key).Where(t => !managed.Contains(t.Text("project_key")) &&
                    !live.Contains(t.Text("id"))).ToList();
            direct.AddRange(result.Rows("control_threads"));
            result["control_threads"] = direct;
            result["projects"] = groups.Values.ToList();
            result["remote_count"] = groups.Values.Count(g => g.Flag("remote"));
            result["desktop_count"] = groups.Values.Count(g => g.Flag("desktop") && !g.Flag("bridge_managed"));
        }
    }
}
