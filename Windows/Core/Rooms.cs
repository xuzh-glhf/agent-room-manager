using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace AgentRoom
{
    internal sealed class Room
    {
        public string format { get; set; }
        public string id { get; set; }
        public string name { get; set; }
        public int port { get; set; }
        public string chat_src { get; set; }
        public double created_at { get; set; }
        public string launcher { get; set; }
        [ScriptIgnore] public string Home { get; set; }
        [ScriptIgnore] public bool Main { get { return Paths.Same(Home, Paths.Main); } }
        [ScriptIgnore] public bool Ready { get { return !string.IsNullOrEmpty(id); } }
        [ScriptIgnore] public string Error { get; set; }

        public string FileAt(string leaf) { return Path.Combine(Home, leaf); }

        public void RequireValid()
        {
            if (!string.IsNullOrEmpty(Error)) throw new InvalidOperationException(Error);
            if (!Ready) throw new InvalidOperationException("请先创建或启动这个房间。");
        }
    }

    internal sealed class RegistryEntry
    {
        public string name { get; set; }
        public string path { get; set; }
    }

    internal static class Paths
    {
        public static readonly string User = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static string Main { get { return Full(Shared.Env("ROOM_MANAGER_DEFAULT_HOME", Path.Combine(User, @".agentpet\room"))); } }
        public static string Root { get { return Full(Shared.Env("ROOM_MANAGER_ROOMS_ROOT", Path.Combine(User, @".agentpet\rooms"))); } }
        public static string Registry
        {
            get { return Full(Shared.Env("ROOM_MANAGER_REGISTRY", Path.Combine(Path.GetDirectoryName(Root), @"room-manager\registry.json"))); }
        }
        public static string Cli
        {
            get { return Full(Shared.Env("ROOM_MANAGER_CLI", Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "room.exe"))); }
        }
        public static string Current { get { return Full(Shared.Env("ROOM_HOME", Main)); } }

        public static string Full(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请指定路径。");
            path = path.Trim().Replace('/', '\\');
            if (path.StartsWith(@"~\")) path = Path.Combine(User, path.Substring(2));
            if (path.StartsWith(@"\\") || path.Length > 2 && path.IndexOf(':', 2) >= 0)
                throw new ArgumentException("请选择本地磁盘上的普通路径。");
            string full = Path.GetFullPath(path);
            return full.Length > 3 ? full.TrimEnd('\\') : full;
        }

        public static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        public static bool Contains(string parent, string child)
        {
            return Same(parent, child) || child.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        public static void NoLinks(string path)
        {
            for (var info = new DirectoryInfo(path); info != null; info = info.Parent)
            {
                if ((info.Exists || File.Exists(info.FullName)) &&
                    (File.GetAttributes(info.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("房间路径不能经过符号链接或目录联接：" + info.FullName);
            }
        }

        public static void Validate(string path, bool allowMain)
        {
            string main = Main, root = Root;
            if (Same(path, Path.GetPathRoot(path)) || Contains(path, root) || Contains(path, User) ||
                Contains(path, Registry) || Contains(path, Full(AppDomain.CurrentDomain.BaseDirectory)) ||
                (!allowMain || !Same(path, main)) && (Contains(path, main) || Contains(main, path)))
                throw new ArgumentException("主房间、房间根目录和受保护的目录不能作为普通房间：" + path);
            foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData })
            {
                string value = Environment.GetFolderPath(special);
                if (value.Length > 0 && (Contains(value, path) || Contains(path, value)))
                    throw new ArgumentException("不能使用系统目录：" + path);
            }
            foreach (var special in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments,
                     Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic,
                     Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
            {
                string value = Environment.GetFolderPath(special);
                if (value.Length > 0 && Contains(path, value))
                    throw new ArgumentException("请在此目录下为房间新建专用子目录：" + path);
            }
            if (Same(path, Path.Combine(User, "Downloads")))
                throw new ArgumentException("请在下载目录下为房间新建专用子目录。");
            NoLinks(path);
            if (Contains(root, path) && !Same(Path.GetDirectoryName(path), root))
                throw new ArgumentException("房间根目录下只允许放置一级房间。");
            for (var info = Directory.GetParent(path); info != null; info = info.Parent)
                if (File.Exists(Path.Combine(info.FullName, Catalog.MetaFile)))
                    throw new ArgumentException("房间不能放在已有房间内部。");
        }

        public static void CheckName(string name, bool agent = false)
        {
            if (string.IsNullOrWhiteSpace(name) ||
                !Regex.IsMatch(name, agent ? @"\A[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*\z" : @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,39}\z") ||
                (agent && name.Length > MemberId.MaxLength) ||
                name.EndsWith(".") || Regex.IsMatch(name, @"\A(CON|AUX|PRN|NUL|COM[0-9]|LPT[0-9])(\.|\z)", RegexOptions.IgnoreCase))
                throw new ArgumentException(agent ? "用户名无效。请使用模型与版本和强度，避免 Windows 保留名。"
                    : "房间名需以英文字母或数字开头，允许 . _ -，限 40 位，不能以点结尾或使用 Windows 保留名。");
        }

        public static int CheckPort(int port)
        {
            if (port < 1024 || port > 65535) throw new ArgumentException("端口需为 1024–65535 之间的整数。");
            return port;
        }

        public static int Suggest(IEnumerable<int> reserved)
        {
            var used = new HashSet<int>(reserved);
            for (int port = 8750; port <= 65535; ++port)
            {
                if (used.Contains(port)) continue;
                var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                try { listener.Start(); return port; }
                catch (SocketException) {}
                finally { listener.Stop(); }
            }
            throw new IOException("没有可用端口。");
        }
    }

    internal static class Catalog
    {
        public const string MetaFile = "room-manager.json";
        const string Format = "agent-room-windows/1";

        static string RemovedMain
        {
            get { return Path.Combine(Path.GetDirectoryName(Paths.Registry),
                "removed-" + Shared.Digest(Paths.Main.ToUpperInvariant()) + ".flag"); }
        }

        static void MarkMainRemoved()
        {
            Paths.NoLinks(RemovedMain);
            Directory.CreateDirectory(Path.GetDirectoryName(RemovedMain));
            Shared.Write(RemovedMain, "main");
        }

        static List<RegistryEntry> Registry()
        {
            Paths.NoLinks(Paths.Registry);
            if (!File.Exists(Paths.Registry)) return new List<RegistryEntry>();
            try
            {
                var result = Shared.Serializer().Deserialize<List<RegistryEntry>>(Shared.Read(Paths.Registry));
                if (result == null || result.Any(e => e == null || string.IsNullOrWhiteSpace(e.path) ||
                    string.IsNullOrWhiteSpace(e.name) || !Path.IsPathRooted(e.path))) throw new FormatException();
                foreach (var entry in result) entry.path = Paths.Full(entry.path);
                return result;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("自定义房间登记表无法读取，原文件已保留：" + Paths.Registry, ex);
            }
        }

        static void Register(Room room, bool remove)
        {
            if (room.Main || Paths.Same(Path.GetDirectoryName(room.Home), Paths.Root)) return;
            using (new Gate(Paths.Registry))
            {
                var entries = Registry();
                entries.RemoveAll(e => Paths.Same(Paths.Full(e.path), room.Home));
                if (!remove) entries.Add(new RegistryEntry { name = room.name, path = room.Home });
                Directory.CreateDirectory(Path.GetDirectoryName(Paths.Registry));
                Shared.Write(Paths.Registry, Shared.Json(entries));
            }
        }

        public static Room Load(string path)
        {
            path = Paths.Full(path);
            bool main = Paths.Same(path, Paths.Main);
            Paths.Validate(path, main);
            var file = Path.Combine(path, MetaFile);
            if (!File.Exists(file))
            {
                if (main && !File.Exists(path) && (!Directory.Exists(path) || !Directory.EnumerateFileSystemEntries(path).Any()))
                {
                    if (File.Exists(RemovedMain)) throw new InvalidOperationException("main 已移除。如需恢复，请新建名为 main 的房间。");
                    return new Room { name = "main", Home = path, port = 8749 };
                }
                throw new InvalidDataException("目录中没有 Windows 版房间配置，已保留原文件：" + path);
            }
            Paths.NoLinks(file);
            var room = Shared.Serializer().Deserialize<Room>(Shared.Read(file));
            Guid id;
            if (room == null || room.format != Format || !Guid.TryParseExact(room.id, "N", out id))
                throw new InvalidDataException("无法识别该房间的数据版本，未改动原目录：" + path);
            Paths.CheckName(room.name);
            Paths.CheckPort(room.port);
            room.Home = path;
            return room;
        }

        public static List<Room> Discover(Action<string> warning = null)
        {
            var entries = new List<RegistryEntry>();
            if (!File.Exists(RemovedMain) || File.Exists(Path.Combine(Paths.Main, MetaFile)))
                entries.Add(new RegistryEntry { name = "main", path = Paths.Main });
            if (Directory.Exists(Paths.Root))
            {
                foreach (string dir in Directory.EnumerateDirectories(Paths.Root).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    if (!Path.GetFileName(dir).StartsWith(".") && File.Exists(Path.Combine(dir, MetaFile)))
                        entries.Add(new RegistryEntry { name = Path.GetFileName(dir), path = dir });
            }
            try { entries.AddRange(Registry().Where(e => Directory.Exists(e.path))); }
            catch (Exception ex)
            {
                // The GUI can still display the main room and normal rooms.
                // Mutating operations require an intact registry.
                if (warning == null) throw;
                warning(ex.Message);
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rooms = new List<Room>();
            foreach (var entry in entries)
            {
                string path = Paths.Full(entry.path);
                if (!seen.Add(path)) continue;
                try { rooms.Add(Load(path)); }
                catch (Exception ex) { rooms.Add(new Room { Home = path, name = entry.name, Error = ex.Message }); }
            }
            return rooms;
        }

        public static Room Create(string name, int port, string custom, string chat)
        {
            name = name.Trim();
            Paths.CheckName(name);
            bool main = Paths.Same(name, "main");
            bool external = !string.IsNullOrWhiteSpace(custom);
            string path = Paths.Full(external ? custom : main ? Paths.Main : Path.Combine(Paths.Root, name));
            if (main && !Paths.Same(path, Paths.Main)) throw new ArgumentException("请使用 main 的默认目录。");
            Paths.Validate(path, main);
            using (new Gate(path))
            {
                if (!main && !external && Directory.Exists(path)) throw new IOException("目录已存在，请更换名称：" + path);
                return Initialize(path, main ? "main" : name, port, chat);
            }
        }

        // Called with the room's lifecycle mutex held.
        internal static Room Initialize(string path, string name, int port, string chat)
        {
            Paths.Validate(path, Paths.Same(path, Paths.Main));
            Paths.CheckName(name);
            Paths.CheckPort(port);
            if (File.Exists(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                throw new IOException("请选择空目录或尚不存在的目录：" + path);
            string source = string.IsNullOrWhiteSpace(chat) ? null : Paths.Full(chat);
            if (source != null && !File.Exists(source)) throw new FileNotFoundException("聊天源文件不存在：" + source);
            var room = new Room { format = Format, name = name, id = Guid.NewGuid().ToString("N"), Home = path,
                port = port, chat_src = source, created_at = Shared.Now / 1000.0, launcher = Paths.Cli };
            bool existed = Directory.Exists(path);
            var written = new List<string>();
            Directory.CreateDirectory(path);
            try
            {
                Paths.NoLinks(path);
                Shared.Write(room.FileAt(MetaFile), Shared.Json(room), false);
                written.Add(room.FileAt(MetaFile));
                RoomDocs.Ensure(room, written);
                CodexLink.Inherit(room, written);
                Register(room, false);
            }
            catch
            {
                // Never recursively remove a directory, even on failed creation.
                foreach (var file in written) if (File.Exists(file)) File.Delete(file);
                if (!existed && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path, false);
                throw;
            }
            return room;
        }

        public static void Recycle(Room selected, Action<string> sendToBin)
        {
            Paths.Validate(selected.Home, selected.Main);
            if (!selected.Main || !string.IsNullOrEmpty(selected.Error)) selected.RequireValid();
            using (new Gate(selected.Home))
            {
                Room current = Load(selected.Home);
                var known = Discover();
                if (current.id != selected.id || !known.Any(r => r.id == current.id && Paths.Same(r.Home, current.Home)))
                    throw new IOException("房间已改变或未登记，请刷新后重试。");
                if (current.Main && !current.Ready) { MarkMainRemoved(); return; }
                if (!current.Ready) throw new IOException("未识别的房间目录。");
                if (known.Any(r => !Paths.Same(r.Home, current.Home) && Paths.Contains(current.Home, r.Home)))
                    throw new IOException("该目录还包含其他房间，已取消删除。");
                Lifecycle.StopLocked(current);
                Paths.Validate(current.Home, current.Main);
                if (Load(current.Home).id != current.id) throw new IOException("目录已变化，已取消删除。");
                if (current.Main) MarkMainRemoved();
                sendToBin(current.Home);
                if (Directory.Exists(current.Home)) throw new IOException("移动已取消，原始数据仍在原处。");
                Register(current, true);
                CodexLink.Save(current, null);
            }
        }
    }
}
