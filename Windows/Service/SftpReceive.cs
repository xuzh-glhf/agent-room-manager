using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace AgentRoom
{
    internal static class SftpReceive
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
            FileMode mode, uint flags, IntPtr template);

        // Pin each existing ancestor against rename/delete while staging and
        // publishing. Never follow a junction created by a concurrent editor.
        static void PinFolder(string path, List<SafeFileHandle> locks)
        {
            var parent = Directory.GetParent(path);
            if (parent == null) return;
            PinFolder(parent.FullName, locks);
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            var handle = CreateFile(path, 0, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open,
                0x02000000 | 0x00200000, IntPtr.Zero); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
            locks.Add(handle);
            if (handle.IsInvalid || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("接收目录被占用、已变化或包含链接。");
        }

        static void Verify(string path, SftpRoute.Request request)
        {
            Paths.NoLinks(path);
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = SHA256.Create())
                if (input.Length != request.Bytes ||
                    BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "").ToLowerInvariant() != request.Digest)
                    throw new InvalidOperationException("文件大小或 SHA-256 不一致，未写入或覆盖目标。");
        }

        static void Cleanup(string path)
        {
            try { File.Delete(path); }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
        }

        // Download away from any model-writable folder. Publication happens
        // under the room lock, but network I/O, copying and hashing never do.
        public static bool Pull(string home, SftpRoute route, SftpRoute.Request request, Func<bool> valid, Action<Action> commit)
        {
            string relative = request.Destination.Replace('/', '\\');
            string dir = route.LocalDirectory(Path.GetDirectoryName(relative) ?? "");
            string destination = Path.Combine(dir, request.Leaf);
            Paths.NoLinks(destination);
            if (File.Exists(destination))
            {
                Verify(destination, request);
                commit(() => {});
                return false;
            }
            if (Directory.Exists(destination)) throw new InvalidOperationException("目标已是目录。");
            string staging = Path.Combine(home, ".sftp-" + Guid.NewGuid().ToString("N"));
            string part = Path.Combine(staging, "received.part");
            var locks = new List<SafeFileHandle>();
            try
            {
                Paths.NoLinks(staging);
                Directory.CreateDirectory(staging);
                SftpTransport.Download(route, request, staging, valid);
                Verify(part, request);
                commit(() => PinFolder(dir, locks));
                string temp = Path.Combine(dir, ".ar-" + Guid.NewGuid().ToString("N").Substring(0, 12));
                bool created = false;
                try
                {
                    using (var copy = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        created = true;
                        using (var from = File.OpenRead(part)) from.CopyTo(copy);
                        copy.Flush(true);
                        copy.Position = 0;
                        using (var hash = SHA256.Create())
                            if (copy.Length != request.Bytes ||
                                BitConverter.ToString(hash.ComputeHash(copy)).Replace("-", "").ToLowerInvariant() != request.Digest)
                                throw new InvalidOperationException("接收目录中的副本校验失败。");
                    }
                    commit(() => {
                        Paths.NoLinks(dir);
                        File.Move(temp, destination); // atomic, same directory, no overwrite
                        created = false;
                    });
                    return true;
                }
                finally { if (created) Cleanup(temp); }
            }
            finally
            {
                for (int i = locks.Count - 1; i >= 0; --i) locks[i].Dispose();
                Cleanup(part);
                Cleanup(Path.Combine(staging, "pinned_hosts"));
                Cleanup(Path.Combine(staging, "no_config"));
                try { Directory.Delete(staging, false); }
                catch (IOException) {}
                catch (UnauthorizedAccessException) {}
            }
        }
    }
}
