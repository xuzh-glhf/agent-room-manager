using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    // These messages are safe to show on the board. Never return an executable
    // path, the contents of a binding or the native exception to the browser.
    internal sealed class CodexLaunchException : InvalidOperationException
    {
        public CodexLaunchException(string message) : base(message) {}
    }

    internal static class CodexProgram
    {
        const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
        const string RelativeCli = @"app\resources\codex.exe";
        const int InsufficientBuffer = 122;
        static readonly Regex PackageName = new Regex(
            @"\AOpenAI\.Codex_(?<version>\d+\.\d+\.\d+\.\d+)_(?:x64|arm64|x86|neutral)__2p2nqsd0c76g0\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetPackagesByPackageFamily(string family, ref uint count,
            [Out] IntPtr[] names, ref uint length, IntPtr buffer);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder path);

        // Old room files and inherited defaults contain a versioned path.
        // Recognize it without checking whether the old directory still exists.
        // Other CLI installations stay pinned, even when temporarily missing.
        public static bool FromStore(string configured)
        {
            if (Paths.Same(configured, "auto")) return true;
            if (string.IsNullOrEmpty(configured) ||
                !configured.EndsWith(@"\" + RelativeCli, StringComparison.OrdinalIgnoreCase)) return false;
            string root = configured.Substring(0, configured.Length - RelativeCli.Length - 1);
            return PackageName.IsMatch(Path.GetFileName(root)) &&
                Paths.Same(Path.GetFileName(Path.GetDirectoryName(root)), "WindowsApps");
        }

        // Ask Windows for the current user's registered package, not a
        // directory scan (which can include stale versions or other users).
        static string StoreExecutable()
        {
            uint count = 0, length = 0;
            int result = GetPackagesByPackageFamily(Family, ref count, null, ref length, IntPtr.Zero);
            // A Store update can change the list between sizing and reading.
            for (int attempt = 0; attempt < 3 && result == InsufficientBuffer; attempt++)
            {
                if (count == 0 || count > 1024 || length == 0 || length > 1024 * 1024) break;
                var names = new IntPtr[count];
                // The returned pointers refer to this buffer until we finish
                // converting the names. It must not move during GC.
                IntPtr buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
                try
                {
                    result = GetPackagesByPackageFamily(Family, ref count, names, ref length, buffer);
                    if (result != 0) continue;
                    string selected = null;
                    Version latest = null;
                    for (int i = 0; i < count; ++i)
                    {
                        string name = Marshal.PtrToStringUni(names[i]);
                        var package = PackageName.Match(name ?? "");
                        Version version;
                        if (!package.Success || !Version.TryParse(package.Groups["version"].Value, out version) ||
                            (latest != null && version <= latest)) continue;
                        var path = new StringBuilder(32768);
                        uint size = (uint)path.Capacity;
                        if (GetPackagePathByFullName(name, ref size, path) != 0) continue;
                        string directory = path.ToString().TrimEnd('\\');
                        if (!Path.IsPathRooted(directory) || !Paths.Same(Path.GetFileName(directory), name)) continue;
                        string candidate = Path.Combine(directory, RelativeCli);
                        if (!File.Exists(candidate)) continue;
                        latest = version;
                        selected = candidate;
                    }
                    if (selected != null) return selected;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            if (result != 0)
                throw new CodexLaunchException("Windows 无法查询当前用户的 Codex 安装包（错误 " + result + "）。请稍后重新核对。");
            if (count == 0)
                throw new CodexLaunchException("当前 Windows 用户没有已注册的 Codex 桌面版。请确认安装或等待更新完成，再重新核对。");
            throw new CodexLaunchException("已找到 Codex 安装包，但暂时无法访问随附的 codex.exe。请等待更新完成后重新核对。");
        }

        public static string Resolve(string configured)
        {
            if (FromStore(configured)) return StoreExecutable();
            if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathRooted(configured) ||
                !Paths.Same(Path.GetFileName(configured), "codex.exe"))
                throw new CodexLaunchException("请用 --codex auto 选择 Windows 桌面版，或指定本机 codex.exe 的完整路径。");
            if (!File.Exists(configured))
                throw new CodexLaunchException("找不到手动指定的 codex.exe。请检查原安装路径，或改用 --codex auto 绑定 Windows 桌面版。");
            return configured;
        }

        public static Process Start(string configured, ProcessStartInfo info)
        {
            bool needsPath = string.IsNullOrWhiteSpace(info.EnvironmentVariables["PATH"]);
            for (int attempt = 0; ; attempt++)
            {
                info.FileName = Resolve(configured);
                if (needsPath) info.EnvironmentVariables["PATH"] = Environment.SystemDirectory + ";" + Path.GetDirectoryName(info.FileName);
                try { return Process.Start(info); }
                catch (Win32Exception ex)
                {
                    // Retry only a failed CreateProcess during package rollover.
                    // No RPC, prompt, or invitation has been written yet.
                    if (attempt == 0 && FromStore(configured) && (ex.NativeErrorCode == 2 || ex.NativeErrorCode == 3))
                        continue;
                    throw new CodexLaunchException("Windows 未能启动 Codex（错误 " + ex.NativeErrorCode + "）。请核对程序安装和运行权限。");
                }
            }
        }
    }
}
