using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // A work directory expresses task intent. It is never a client permission,
        // an invitation target, a claim on a file or an instruction to run a shell.
        internal const int MaxWorkDirectories = 12;

        void InitializeWorkDirectories()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_workdirs(
                scope TEXT PRIMARY KEY,reader TEXT NOT NULL,settings TEXT NOT NULL)");
        }

        static string ServerScope(string identity)
        {
            return "host-" + Shared.Digest("workdirs/server/" + identity);
        }

        string MachineScope(Map actor)
        {
            string key = actor.Text("workspace");
            if (!CodexWorkspace.IsRemote(key)) return "local";
            string machine = bridge.Machine(key, actor.Text("target", actor.Text("id")));
            if (machine != "") return ServerScope(machine);
            // A legacy Desktop route cannot establish that identically labelled
            // hosts are the same. Its source id covers the host AND project.
            if (CodexWorkspace.IsControl(key))
            {
                var parts = key.Split(':');
                return ServerScope(parts.Length == 3 ? "desktop:" + parts[1] : key);
            }
            return ServerScope("ssh:" + (actor.Text("host") != "" ? actor.Text("host") : ExecutionHost(actor)));
        }

        string MemberScope(Map actor)
        {
            return "member-" + Shared.Digest(MachineScope(actor) + "/" + TaskContact(actor));
        }

        static string[] WorkPaths(Map setting)
        {
            object raw;
            if (!setting.TryGetValue("paths", out raw) || !(raw is IList))
                throw new ArgumentException("请提交完整的工作目录列表。");
            var values = (IList)raw;
            if (values.Count > MaxWorkDirectories || values.Cast<object>().Any(item => !(item is string)))
                throw new ArgumentException("每组最多设置 " + MaxWorkDirectories + " 个工作目录。");
            return values.Cast<string>().ToArray();
        }

        static Map ReadWorkSetting(Map row, bool member)
        {
            return row != null ? Map.Parse(row.Text("settings")) : new Map {
                { "version", "0" }, { "mode", member ? "inherit" : "native" }, { "paths", new string[0] }
            };
        }

        Map WorkSetting(string scope)
        {
            return ReadWorkSetting(db.One("SELECT settings FROM room_workdirs WHERE scope=?", scope),
                scope.StartsWith("member-", StringComparison.Ordinal));
        }

        string[] EffectiveWorkPaths(Map actor)
        {
            var choice = WorkSetting(MemberScope(actor));
            return WorkPaths(choice.Text("mode") == "inherit" ? WorkSetting(MachineScope(actor)) : choice);
        }

        string WorkBinding(Map actor, string[] paths)
        {
            string access = ProjectAccess(actor, paths);
            // Keep pre-upgrade inbox entries valid when no access was granted.
            return Shared.Digest(MemberScope(actor) + "\n" + Shared.Json(paths) +
                (access == "" ? "" : "\nuser-write/" + access));
        }

        void RequireWorkBinding(Map actor, string[] paths, string expected)
        {
            if (expected != WorkBinding(actor, paths))
                throw new InvalidOperationException("执行者的工作目录已变化或写入授权已更新，尚未派发。请核对最新设置后再发送。");
        }

        // A one-off card grant can only target the unchanged native cwd of
        // a local conversation created by this room. Adding a directory alone
        // is never consent to write to it.
        string EditablePrimary(Map actor, string[] paths)
        {
            if (paths.Length == 0 || actor.Number("created_here") != 1 || actor.Text("client") != "codex" ||
                CodexWorkspace.IsRemote(actor.Text("workspace"))) return "";
            return Workspace(link, actor.Text("workspace")).Matches(paths[0]) ? paths[0] : "";
        }

        static bool LocalCodex(Map actor)
        {
            return actor.Text("client") == "codex" && !CodexWorkspace.IsRemote(actor.Text("workspace"));
        }

        // This permission is separate from directory preferences. Scope it to
        // the room, one native membership, the saved selection and its version.
        // Even changing inherited paths away and back invalidates the approval.
        string ProjectSeal(Map actor, Map member, string[] paths)
        {
            string inherited = member.Text("mode") == "inherit" ? WorkSetting("local").Text("version") : "";
            return Shared.Digest(string.Join("\n", "user-write", BoardIdentity, MemberScope(actor),
                Workspace(link, actor.Text("workspace")).Root, member.Text("version"), inherited, Shared.Json(paths)));
        }

        string ProjectAccess(Map actor, string[] paths)
        {
            if (!LocalCodex(actor) || paths.Length == 0) return "";
            var member = WorkSetting(MemberScope(actor));
            string seal = member.Text("user_write_seal");
            return seal != "" && seal == ProjectSeal(actor, member, paths) ? seal : "";
        }

        static void CheckProjectRoot(string root)
        {
            if (NormalizeWorkPath(root, false) != root || Paths.Contains(root, Paths.User) ||
                Paths.Contains(root, Paths.Root) || Paths.Contains(Paths.Root, root) ||
                root.Split('\\').Any(p => new[] { ".agentpet", ".git", ".agents", ".codex", ".aws", ".ssh" }
                    .Contains(p, StringComparer.OrdinalIgnoreCase)))
                throw new ArgumentException("请选择具体的本机项目目录，不能授权用户主目录、房间数据或受保护目录。");
            foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData })
            {
                string path = Environment.GetFolderPath(special);
                if (path != "" && Paths.Contains(path, root))
                    throw new ArgumentException("不能将系统目录作为项目写入范围。");
            }
        }

        Map SetProjectAccess(Map input, bool files)
        {
            string id = input.Text("id");
            var actor = Speakers().FirstOrDefault(a => LocalCodex(a) && MemberScope(a) == id);
            if (actor == null) throw new InvalidOperationException("请重新选择本房间的本机 Codex 成员。");
            var member = WorkSetting(id);
            var paths = EffectiveWorkPaths(actor);
            object enable;
            if (!input.TryGetValue("enabled", out enable) || !(enable is bool) ||
                input.Text("version") != member.Text("version") || paths.Length == 0 ||
                input.Text("primary") != paths[0] || input.Text("machine_version") != WorkSetting("local").Text("version"))
                throw new InvalidOperationException("目录或授权已变化，请重新核对该成员的主目录。");
            RequireWorkBinding(actor, paths, input.Text("binding"));
            if (files && ProjectAccess(actor, paths) == "")
                throw new InvalidOperationException("请先为此成员启用主目录写入。");
            if ((bool)enable) CheckProjectRoot(paths[0]);
            SftpRoute route = null;
            if (files && (bool)enable)
            {
                route = SftpRoute.From(input.Child("route"), paths[0]);
                if (route.Partner != "" && !Speakers().Any(m => CodexWorkspace.IsRemote(m.Text("workspace")) &&
                    MemberScope(m) == route.Partner))
                    throw new InvalidOperationException("交接成员已有变化，请重新选择。");
            }
            member["version"] = Guid.NewGuid().ToString("N");
            member.Remove("sftp_grant");
            if ((bool)enable || files) member["user_write_seal"] = ProjectSeal(actor, member, paths);
            else member.Remove("user_write_seal");
            if (route != null) member["sftp_grant"] = route.Seal(member.Text("user_write_seal"));
            db.Query("INSERT OR REPLACE INTO room_workdirs(scope,reader,settings) VALUES(?,?,?)",
                id, actor.Text("reader"), Shared.Json(member));
            revision++;
            return new Map { { "user_write", (bool)enable || files }, { "sftp_enabled", route != null } };
        }

        void AttachProjectAccess(Discussion session)
        {
            if (session.Mode != "direct" || session.RetryOf != 0) return;
            var actor = session.Speaker;
            var paths = session.WorkDirectories[TaskContact(actor)];
            string access = ProjectAccess(actor, paths);
            if (access == "") return;
            CheckProjectRoot(paths[0]);
            session.WriteRoot = paths[0];
            session.ProjectGrant = access;
            AttachReception(session, access, paths[0]);
        }

        void CheckWriteAccess(Discussion session)
        {
            var actor = session.Speaker;
            var paths = EffectiveWorkPaths(actor);
            if (session.Mode != "direct" || !CurrentMember(actor) || session.RetryOf != 0 ||
                db.One("SELECT 1 FROM messages WHERE id=? AND agent='web'", session.Topic) == null)
                throw new InvalidOperationException("只有用户直接派发的工作可以使用项目写入授权。");
            if (session.ProjectGrant != null)
            {
                if (paths.Length == 0 || session.WriteRoot != paths[0] ||
                    ProjectAccess(actor, paths) != session.ProjectGrant)
                    throw new InvalidOperationException("项目写入授权已撤销或目录已变化，未启动新回合。请核对后重新发送。");
                CheckProjectRoot(session.WriteRoot);
            }
            else if (!session.FromCard || session.TaskId == 0 ||
                !Paths.Same(EditablePrimary(actor, paths), session.WriteRoot))
                throw new InvalidOperationException("工作目录已变化，请重新核对任务的写入范围。");
        }

        // Only the authenticated local board sees the full settings. Use names
        // for display and opaque, service-derived keys for both reads and edits.
        Map WorkspaceSettings()
        {
            var saved = db.Query("SELECT scope,settings FROM room_workdirs").ToDictionary(r => r.Text("scope"));
            var machines = new Dictionary<string, Map>();
            var members = new List<Map>();
            Action<string, string> add = (id, label) => {
                if (machines.ContainsKey(id)) return;
                Map row;
                saved.TryGetValue(id, out row);
                var group = ReadWorkSetting(row, false);
                group["id"] = id;
                group["remote"] = id != "local";
                group["label"] = label;
                if (id == "local" && link != null) group["project"] = link.project;
                machines.Add(id, group);
            };
            add("local", "本机");
            if (link != null && Allows(DirectoryRights))
                foreach (var server in bridge.WorkspaceMachines())
                    add(ServerScope(server.Key), server.Value);

            foreach (var actor in Speakers())
            {
                string machine = MachineScope(actor), id = MemberScope(actor);
                if (!machines.ContainsKey(machine)) add(machine, ExecutionHost(actor));
                Map row;
                saved.TryGetValue(id, out row);
                var item = ReadWorkSetting(row, true);
                item["id"] = id;
                item["machine"] = machine;
                item["name"] = names.Display(actor.Text("reader"));
                item["client"] = actor.Text("client");
                item["project"] = ExecutionProject(actor);
                var effective = WorkPaths(item.Text("mode") == "inherit" ? machines[machine] : item);
                item.Remove("user_write_seal");
                item.Remove("sftp_grant");
                item["binding"] = WorkBinding(actor, effective);
                string access = ProjectAccess(actor, effective);
                bool authorized = access != "";
                if (authorized && row != null)
                {
                    var raw = Map.Parse(row.Text("settings")).Text("sftp_grant");
                    var route = SftpRoute.Unseal(raw, access);
                    if (route != null) item["sftp"] = route;
                    else if (raw != "") item["sftp_expired"] = true;
                }
                item["can_write_user"] = LocalCodex(actor) && effective.Length > 0;
                item["user_write"] = authorized;
                item["can_write_task"] = !authorized && EditablePrimary(actor, effective) != "";
                item["can_contact"] = CanUseWorkbench(actor);
                item["workbenches"] = WorkbenchList(actor, true);
                // Only advertise an actual native path when the binding tells
                // us what it is. An Antigravity project ID is not a path.
                if (actor.Text("client") == "codex" && machine == "local")
                    item["cwd"] = Workspace(link, actor.Text("workspace")).Root;
                members.Add(item);
            }
            return new Map { { "limit", MaxWorkDirectories },
                { "machines", machines.Values.OrderBy(m => m.Flag("remote")).ThenBy(m => m.Text("label")).ToList() },
                { "members", members } };
        }

        static string NormalizeWorkPath(string input, bool remote)
        {
            if (string.IsNullOrWhiteSpace(input) || input.Length > 1024 || input.Any(char.IsControl) ||
                Regex.IsMatch(input, @"[\u2028-\u202E\u2066-\u2069]"))
                throw new ArgumentException("目录不能为空、包含控制字符或超过 1024 个字符。");
            string path = input.Trim();
            if (remote)
            {
                if (!path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
                    path.Contains("\\"))
                    throw new ArgumentException("远程目录请填写 Linux 绝对路径，例如 /srv/project。");
                var parts = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || parts.Any(p => p == "." || p == ".."))
                    throw new ArgumentException("请选择具体的远程目录，不要使用根目录、. 或 ..。");
                // Never probe POSIX paths on Windows or expand variables through a shell.
                return "/" + string.Join("/", parts);
            }

            path = path.Replace('/', '\\');
            if (!Regex.IsMatch(path, @"\A[A-Za-z]:\\"))
                throw new ArgumentException(@"本机目录请填写 Windows 绝对路径，例如 D:\Projects\app。");
            var segments = path.Substring(3).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || segments.Any(part => part.EndsWith(".", StringComparison.Ordinal) ||
                part.EndsWith(" ", StringComparison.Ordinal) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new ArgumentException("请选择具体的本机文件夹，不要使用磁盘根目录、相对路径或通配符。");
            try
            {
                string root = Paths.Full(path);
                var drive = new DriveInfo(root.Substring(0, 3));
                if (drive.DriveType == DriveType.Network || drive.DriveType == DriveType.Unknown ||
                    drive.DriveType == DriveType.NoRootDirectory)
                    throw new ArgumentException("请选择本机磁盘上的目录。跨机器传输请由成员通过已有可信连接直接办理。");
                if (!Directory.Exists(root)) throw new ArgumentException("本机文件夹不存在或不可访问，请检查路径。");
                Paths.NoLinks(root);
                return root;
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is UnauthorizedAccessException || error is NotSupportedException ||
                    error is System.Security.SecurityException)) throw;
                throw new ArgumentException("请选择可访问的本机真实目录。遇到符号链接或目录联接时，请选择实际目标。");
            }
        }

        Map SaveWorkDirectories(Map input)
        {
            string id = input.Text("id"), mode = input.Text("mode");
            var snapshot = WorkspaceSettings();
            var target = snapshot.Rows("machines").Concat(snapshot.Rows("members")).FirstOrDefault(r => r.Text("id") == id);
            if (target == null) throw new InvalidOperationException("该成员或机器已有变化，请重新打开工作目录。");
            if (target.Text("version") != input.Text("version"))
                throw new InvalidOperationException("工作目录已在其他窗口更新，请重新打开后再修改。");
            bool personal = target.Text("machine") != "";
            bool remote = (personal ? target.Text("machine") : id) != "local";
            if (personal && input.Text("machine_version") != snapshot.Rows("machines")
                .First(m => m.Text("id") == target.Text("machine")).Text("version"))
                throw new InvalidOperationException("共享目录已有变化，请重新打开并核对。");
            var paths = WorkPaths(input);
            if (mode != "custom" && mode != "native" && !(personal && mode == "inherit") ||
                (mode == "custom") != (paths.Length > 0))
                throw new ArgumentException("请添加工作目录，或选择沿用原对话。");
            var unique = new HashSet<string>(remote ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < paths.Length; i++)
            {
                try { paths[i] = NormalizeWorkPath(paths[i], remote); }
                catch (ArgumentException ex) { throw new ArgumentException("第 " + (i + 1) + " 个目录：" + ex.Message); }
                if (!unique.Add(paths[i])) throw new ArgumentException("第 " + (i + 1) + " 个目录重复了。");
            }
            if (paths.Sum(path => path.Length) > 4096)
                throw new ArgumentException("工作目录合计不能超过 4096 个字符。");
            if (target.Text("mode") == mode && WorkPaths(target).SequenceEqual(paths)) return new Map();
            string reader = personal ? names.Login(target.Text("name")) : "";
            var value = new Map { { "mode", mode }, { "paths", paths }, { "version", Guid.NewGuid().ToString("N") } };
            db.Query("INSERT OR REPLACE INTO room_workdirs(scope,reader,settings) VALUES(?,?,?)", id, reader, Shared.Json(value));
            // A new member must not be created from a stale invitation preview.
            if (id == "local") ProjectCatalogChanged();
            else revision++;
            return new Map();
        }

        string[] NewCodexDirectories(Map job)
        {
            var setting = WorkSetting("local");
            if (job.Text("workdir_version") != setting.Text("version"))
                throw new InvalidOperationException("创建前本机工作目录已有变化，请核对后重新邀请。");
            var paths = WorkPaths(setting);
            foreach (string path in paths)
                if (NormalizeWorkPath(path, false) != path)
                    throw new InvalidOperationException("本机工作目录已变化，请重新核对后再新建 Codex 成员。");
            return paths;
        }

        Map WorkDirectoryContext(Discussion session)
        {
            var actor = session.Speaker;
            var paths = session.WorkDirectories[TaskContact(actor)];
            // Report exact overlap without forwarding *another* participant's
            // paths. A shared name on a different machine is not a match.
            string machine = MachineScope(actor);
            var comparer = machine == "local" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var shared = new List<Map>();
            if (paths.Length > 0)
                foreach (var peer in Endpoints(session))
                {
                    if (peer.Text("reader") == actor.Text("reader") || MachineScope(peer) != machine) continue;
                    string[] other;
                    if (!session.WorkDirectories.TryGetValue(TaskContact(peer), out other)) continue;
                    var common = Enumerable.Range(1, paths.Length).Where(i => other.Contains(paths[i - 1], comparer)).ToArray();
                    if (common.Length > 0) shared.Add(new Map {
                        { "agent", names.Display(peer.Text("reader")) }, { "indices", common }
                    });
                }
            var context = new Map {
                { "primary", paths.FirstOrDefault() ?? "" }, { "additional", paths.Skip(1).ToArray() },
                { "shared", shared }
            };
            if (session.WriteRoot != null) context["edit"] = "用户已授权本次工作在 primary 内编辑。按需直接使用原生文件工具，路径以 primary 为准。附加目录未扩权，敏感操作仍遵守客户端审批。";
            return context;
        }

        const string WorkDirectoryRules =
            "board.workspace.primary 是本机默认工作目录，additional 也是工作目录，shared 标明同机重合项（1 为主目录）。" +
            "目录外可按需要和已有权限访问，修改须有任务依据。目录不扩权，不绕过审批。";
    }
}
