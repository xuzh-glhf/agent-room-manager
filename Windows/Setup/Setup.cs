using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace AgentRoom
{
    // Per-user setup. Only the three embedded files and one shortcut belong to us.
    internal static class Setup
    {
        static readonly string[] Payload = { "room.exe", "RoomManager.exe", "README.md" };
        const string Product = "Agent Room for Windows";

        [STAThread]
        public static int Main(string[] args)
        {
            bool quiet = args.Length == 1 && args[0] == "--no-launch";
            try
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (local.Length == 0 || desktop.Length == 0) throw new IOException("找不到当前用户的应用目录或桌面。");
                var folder = Path.Combine(local, @"Programs\AgentRoom-Windows");
                Install(folder, desktop);
                if (!quiet)
                    Process.Start(new ProcessStartInfo(Path.Combine(folder, "RoomManager.exe"))
                        { WorkingDirectory = folder, UseShellExecute = false });
                return 0;
            }
            catch (Exception ex)
            {
                if (!quiet) MessageBox.Show(ex.Message, "Agent Room · 安装或启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        internal static void Install(string folder, string desktop)
        {
            var target = Path.Combine(folder, "RoomManager.exe");
            var link = Path.Combine(desktop, "Agent Room.lnk");
            using (new Gate(folder))
            {
                Paths.NoLinks(folder);
                Directory.CreateDirectory(desktop);
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                bool updateLink = File.Exists(link);
                if (updateLink)
                {
                    dynamic current = shell.CreateShortcut(link);
                    if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0 ||
                        !Paths.Same((string)current.TargetPath, target) || !string.IsNullOrEmpty((string)current.Arguments))
                        throw new IOException("桌面已有其他同名快捷方式，请将它改名后再安装。\n" + link);
                }
                foreach (var name in Payload)
                {
                    var path = Path.Combine(folder, name);
                    Paths.NoLinks(path);
                    if (Directory.Exists(path) || (File.Exists(path) &&
                        (name == "README.md" ? !File.Exists(target) : FileVersionInfo.GetVersionInfo(path).ProductName != Product)))
                        throw new IOException("安装目录中有同名文件，请先检查并备份。\n" + path);
                }

                Directory.CreateDirectory(folder);
                // Stage replacements beside the destination so an interrupted update
                // never exposes partially written binaries or a broken shortcut.
                var rollback = new Stack<Action>();
                var cleanup = new List<string>();
                var backups = new List<string>();
                string stamp = Guid.NewGuid().ToString("N");
                try
                {
                    foreach (var name in Payload)
                    {
                        var path = Path.Combine(folder, name);
                        var stage = path + "." + stamp;
                        using (var data = typeof(Setup).Assembly.GetManifestResourceStream(name))
                        using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write))
                        {
                            cleanup.Add(stage);
                            data.CopyTo(file);
                        }
                        if (File.Exists(path))
                        {
                            if (File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(stage))) continue;
                            string backup = stage + ".old";
                            File.Replace(stage, path, backup);
                            rollback.Push(() => File.Replace(backup, path, null));
                            backups.Add(backup);
                        }
                        else
                        {
                            File.Move(stage, path);
                            rollback.Push(() => File.Delete(path));
                        }
                    }
                    var tempLink = Path.Combine(desktop, ".agent-room-" + stamp + ".lnk");
                    cleanup.Add(tempLink);
                    dynamic shortcut = shell.CreateShortcut(tempLink);
                    shortcut.TargetPath = target;
                    shortcut.WorkingDirectory = folder;
                    shortcut.IconLocation = target + ",0";
                    shortcut.Description = Product;
                    shortcut.WindowStyle = 1;
                    shortcut.Save();
                    if (updateLink) File.Replace(tempLink, link, null);
                    else File.Move(tempLink, link);
                    cleanup.AddRange(backups);
                }
                catch
                {
                    while (rollback.Count != 0) rollback.Pop()();
                    throw;
                }
                finally
                {
                    foreach (var path in cleanup)
                    {
                        try { File.Delete(path); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }
        }
    }
}
