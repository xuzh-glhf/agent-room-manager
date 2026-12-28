using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    // The local admin always uses its original project. A saved conversation
    // can carry a different, pinned workspace for its entire lifetime.
    internal sealed class CodexWorkspace
    {
        public string Key, Root, Name, Host, ProjectId;
        public static bool IsControl(string key)
        {
            return key != null && key.StartsWith("desktop:", StringComparison.Ordinal);
        }

        public static bool IsRemote(string key)
        {
            return IsControl(key) || (key != null && key.StartsWith("ssh:", StringComparison.Ordinal));
        }

        public bool Control { get { return IsControl(Key); } }
        public bool Remote { get { return Control || !string.IsNullOrEmpty(Host); } }

        static string LocalPath(string cwd)
        {
            if (cwd != null && cwd.StartsWith(@"\\?\", StringComparison.Ordinal) && Regex.IsMatch(cwd.Substring(4), @"^[A-Za-z]:[\\/]"))
                return cwd.Substring(4);
            return cwd;
        }

        public static CodexWorkspace Local(CodexLink link, string cwd)
        {
            cwd = LocalPath(cwd);
            if (string.IsNullOrWhiteSpace(cwd) || !Regex.IsMatch(cwd, @"^[A-Za-z]:[\\/]"))
                throw new ArgumentException("该对话没有本机项目路径。");
            string root = Paths.Full(cwd);
            string name = Path.GetFileName(root);
            return new CodexWorkspace { Key = Paths.Same(root, link.project) ? "" : "local:" + root,
                Root = root, Name = name == "" ? root : name, Host = "" };
        }

        public bool Matches(string cwd)
        {
            if (Remote) return string.Equals(Root, cwd, StringComparison.Ordinal);
            cwd = LocalPath(cwd);
            try { return Regex.IsMatch(cwd, @"^[A-Za-z]:[\\/]") && Paths.Same(Root, Paths.Full(cwd)); }
            catch (ArgumentException) { return false; }
        }

        public static CodexWorkspace Stored(Map row)
        {
            if (row == null) throw new InvalidOperationException("此项目没有授权或已解除关联。");
            return new CodexWorkspace { Key = row.Text("id"), Root = row.Text("root"),
                Name = row.Text("name"), Host = row.Text("host"), ProjectId = row.Text("project_id") };
        }

        public static IEnumerable<string> SshHosts()
        {
            // Accept exact, named aliases from the user's OpenSSH configuration.
            // No wildcards, pasted command lines, dynamic hosts, or SSH secrets.
            string file = Path.Combine(Paths.User, ".ssh", "config");
            if (!File.Exists(file)) return new string[0];
            var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadLines(file))
            {
                var match = Regex.Match(line, @"^\s*Host(?:\s*=\s*|\s+)([^#]+)", RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                foreach (string host in Regex.Split(match.Groups[1].Value.Trim(), @"\s+"))
                    if (Regex.IsMatch(host, @"^[A-Za-z0-9][A-Za-z0-9_.-]{0,99}$")) list.Add(host);
            }
            return list.OrderBy(x => x).ToArray();
        }

        public static void RequireHost(string host)
        {
            if (!SshHosts().Contains(host, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择本机 OpenSSH 配置中已有的主机别名。");
        }
    }

    internal sealed partial class RoomStore
    {
        void InitializeProjects()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_projects (
                id TEXT PRIMARY KEY,name TEXT NOT NULL,host TEXT NOT NULL,root TEXT NOT NULL,project_id TEXT NOT NULL)");
            if (!db.Query("PRAGMA table_info(room_projects)").Any(c => c.Text("name") == "suggestion"))
                db.Query("ALTER TABLE room_projects ADD COLUMN suggestion TEXT");
            if (!db.Query("PRAGMA table_info(room_channels)").Any(c => c.Text("name") == "workspace"))
                db.Query("ALTER TABLE room_channels ADD COLUMN workspace TEXT NOT NULL DEFAULT ''");
            if (!db.Query("PRAGMA table_info(room_jobs)").Any(c => c.Text("name") == "workspace"))
                db.Query("ALTER TABLE room_jobs ADD COLUMN workspace TEXT NOT NULL DEFAULT ''");
        }

        CodexWorkspace Workspace(CodexLink pinned, string key)
        {
            if (string.IsNullOrEmpty(key)) return CodexWorkspace.Local(pinned, pinned.project);
            if (key.StartsWith("local:", StringComparison.Ordinal)) return CodexWorkspace.Local(pinned, key.Substring(6));
            lock (sync)
            {
                if (closed || pinned != link) throw new InvalidOperationException("管理员连接已变化。");
                return CodexWorkspace.Stored(db.One("SELECT * FROM room_projects WHERE id=?", key));
            }
        }

        // Only store a project when it is part of an actual invitation.
        // The room gets no remote login data, private key or shell command.
        string PinProject(Map selected, string profile)
        {
            string workspace = selected.Text("workspace");
            bool remote = CodexWorkspace.IsRemote(workspace);
            if (!remote && !workspace.StartsWith("project:", StringComparison.Ordinal)) return workspace;
            if (!Allows(OtherProjects | InviteMembers | (remote ? RemoteProjects : 0)))
                throw new InvalidOperationException("本房间未允许该跨项目邀请。");
            if (CodexBridge.Automatic(workspace))
            {
                workspace = bridge.NewInvitation(selected);
                string title = MemberId.Parse(profile).Instance == "" ? "" : selected.Text("title");
                db.Query(@"INSERT INTO room_projects(id,name,host,root,project_id,suggestion) VALUES(?,?,?,?,?,?)",
                    workspace, selected["project"], selected["host"], "", selected["project_id"],
                    title.Length <= 24 && !title.StartsWith("未命名对话") ? title : "");
                return workspace;
            }
            if (CodexWorkspace.IsControl(workspace))
            {
                if (bridge.HasMachines && bridge.IsKnownProject(workspace, new CodexProjectDirectory(true, null)))
                    throw new InvalidOperationException("此主机已接入监听器。请刷新后从监听器目录邀请。");
                // Reconstruct the tuple from the current desktop directory.
                // No host ID, shell alias or project root comes from the form.
                var target = DesktopTarget.Resolve(selected.Text("workspace"), selected.Text("id"), selected.Text("profile"), true);
                db.Query(@"INSERT OR REPLACE INTO room_projects(id,name,host,root,project_id) VALUES(?,?,?,?,?)",
                    selected["workspace"], selected["project"], selected["host"], "", target.ProjectId);
                return workspace;
            }
            if (remote) CodexWorkspace.RequireHost(selected.Text("host"));
            db.Query(@"INSERT OR REPLACE INTO room_projects(id,name,host,root,project_id) VALUES(?,?,?,?,?)",
                selected["workspace"], selected["project"], selected["host"], selected["root"], selected["project_id"]);
            return workspace;
        }

        string ProjectLabel(Map actor)
        {
            string key = actor.Text("workspace");
            if (key == "") return "";
            if (key.StartsWith("local:", StringComparison.Ordinal)) return Path.GetFileName(key.Substring(6));
            if (key.StartsWith("ag:", StringComparison.Ordinal)) return "Antigravity · " + Short(key.Substring(3), 8);
            var row = db.One("SELECT name FROM room_projects WHERE id=?", key);
            return row == null ? "" : row.Text("name");
        }

        int projectGeneration;
        void ProjectCatalogChanged()
        {
            projectGeneration++;
            ClearCatalog();
            InvalidateAdminReviews("项目、工作目录或管理权限已变更，请重新提交。");
            revision++;
        }
    }
}
