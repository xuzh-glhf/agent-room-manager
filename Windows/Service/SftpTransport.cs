using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    // Never run a shell, evaluate a user's ssh_config, accept a new host key,
    // take a host from a tool call, or put a remote name on the command line.
    internal static class SftpTransport
    {
        static string Run(string binary, string args, string cwd, string batch, Func<bool> valid, int maximum)
        {
            string program = Path.Combine(Environment.SystemDirectory, "OpenSSH", binary);
            if (!File.Exists(program)) throw new InvalidOperationException("Windows OpenSSH 客户端未安装。");
            var info = new ProcessStartInfo(program, args) {
                WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Shared.Utf8, StandardErrorEncoding = Shared.Utf8
            };
            info.EnvironmentVariables.Remove("SSH_ASKPASS");
            info.EnvironmentVariables.Remove("SSH_ASKPASS_REQUIRE");
            var output = new StringBuilder();
            var errors = new StringBuilder();
            using (var process = new Process { StartInfo = info })
            {
                process.OutputDataReceived += (sender,e) => { if (e.Data != null && output.Length < 16384) output.AppendLine(e.Data); };
                process.ErrorDataReceived += (sender,e) => { if (e.Data != null && errors.Length < 8192) errors.AppendLine(e.Data); };
                process.Start();
                try
                {
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    var watch = Stopwatch.StartNew();
                    if (batch != null)
                    {
                        byte[] bytes = Shared.Utf8.GetBytes(batch + "\nbye\n");
                        process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    }
                    process.StandardInput.Close();
                    while (!process.WaitForExit(200))
                    {
                        if (!valid()) throw new InvalidOperationException("传输已取消或权限已变化。");
                        if (watch.ElapsedMilliseconds > (maximum > 0 ? 85000 : 15000))
                            throw new InvalidOperationException("SFTP 超时。请检查主机可达性或文件大小。");
                        if (maximum > 0)
                        {
                            var partial = new FileInfo(Path.Combine(cwd, "received.part"));
                            if (partial.Exists && partial.Length > maximum)
                                throw new InvalidOperationException("实际文件超出声明大小，已停止接收。");
                        }
                    }
                    process.WaitForExit();
                    if (process.ExitCode != 0)
                    {
                        string error = errors.ToString();
                        if (batch == null) throw new InvalidOperationException("本机 known_hosts 中没有该主机的信任记录。");
                        if (Regex.IsMatch(error, "host key|identification has changed", RegexOptions.IgnoreCase))
                            throw new InvalidOperationException("SFTP 主机密钥验证未通过。请核对原主机指纹。");
                        if (Regex.IsMatch(error, "publickey|identity file|no such identity", RegexOptions.IgnoreCase))
                            throw new InvalidOperationException("SFTP 无法用当前 Windows 用户的 SSH 密钥登录。");
                        if (Regex.IsMatch(error, "no such file|not found|permission denied|couldn't stat|not a directory", RegexOptions.IgnoreCase))
                            throw new InvalidOperationException("SFTP 无法读取指定源目录或文件，请核对路径和读取权限。");
                        throw new InvalidOperationException("SFTP 连接或读取失败，请核对服务器和端口。");
                    }
                    return output.ToString();
                }
                finally
                {
                    if (!process.HasExited) try { process.Kill(); process.WaitForExit(3000); } catch (InvalidOperationException) {}
                }
            }
        }

        public static string KnownKey(SftpRoute route)
        {
            string lookup = route.Port == 22 ? route.Address : "[" + route.Address + "]:" + route.Port;
            string known = Path.Combine(Paths.User, ".ssh", "known_hosts");
            Paths.NoLinks(known);
            if (!File.Exists(known)) throw new InvalidOperationException("未找到本机 Windows OpenSSH 的 known_hosts。");
            string records = Run("ssh-keygen.exe", "-F " + lookup + " -f \"" + known + "\"",
                Environment.SystemDirectory, null, () => true, 0);
            string match = null;
            foreach (string line in records.Split('\n'))
            {
                var cols = Regex.Split(line.Trim(), @"\s+");
                if (cols[0] == "@revoked") throw new InvalidOperationException("该主机有已吊销的密钥记录，请先核实。");
                if (cols.Length < 3 || cols[1] != "ssh-ed25519" || !Regex.IsMatch(cols[2], @"\A[A-Za-z0-9+/]{68}\z")) continue;
                using (var sha = SHA256.Create())
                    if ("SHA256:" + Convert.ToBase64String(sha.ComputeHash(Convert.FromBase64String(cols[2]))).TrimEnd('=') == route.Fingerprint)
                        match = cols[2];
            }
            if (match == null) throw new InvalidOperationException("本机 known_hosts 与已授权的 ED25519 主机指纹不一致。");
            return match;
        }

        public static void Download(SftpRoute route, SftpRoute.Request file, string staging, Func<bool> valid)
        {
            string key = KnownKey(route);
            string args = "-q -b - -F no_config -o UserKnownHostsFile=pinned_hosts -o HostKeyAlias=agent-room-pinned " +
                "-o GlobalKnownHostsFile=none -o StrictHostKeyChecking=yes -o UpdateHostKeys=no -o HostKeyAlgorithms=ssh-ed25519 " +
                "-o BatchMode=yes -o IdentitiesOnly=yes -o IdentityFile=~/.ssh/id_ed25519 -o PreferredAuthentications=publickey " +
                "-o ClearAllForwardings=yes -o ForwardAgent=no -o PermitLocalCommand=no -o ProxyCommand=none " +
                "-o ConnectTimeout=10 -o ConnectionAttempts=1 -o ServerAliveInterval=10 -o ServerAliveCountMax=2 " +
                "-P " + route.Port + " " + route.Login + "@" + route.Address;
            File.WriteAllText(Path.Combine(staging, "no_config"), "", Shared.Utf8);
            File.WriteAllText(Path.Combine(staging, "pinned_hosts"), "agent-room-pinned ssh-ed25519 " + key + "\n", Shared.Utf8);
            if (!valid()) throw new InvalidOperationException("传输已取消。");
            // cd + pwd canonicalizes the directory on the server. Refuse a link
            // to a different source, a non-regular file or an unexpected size.
            var lines = Run("sftp.exe", args, staging, "cd \"" + file.Folder + "\"\npwd\nls -ln \"" + file.Leaf + "\"",
                valid, 0).Split('\n').Select(x => x.TrimEnd('\r')).ToArray();
            if (!lines.Contains("Remote working directory: " + file.Folder))
                throw new InvalidOperationException("远端目录的真实路径与授权不符，不跟随软链接。");
            if (!lines.Any(x => Regex.IsMatch(x, @"\A-\S+\s+\S+\s+\S+\s+\S+\s+" + file.Bytes +
                @"\s+.*\s+" + Regex.Escape(file.Leaf) + @"\z")))
                throw new InvalidOperationException("远端文件类型、文件名或字节数与请求不一致。");
            if (!valid()) throw new InvalidOperationException("传输已取消。");
            Run("sftp.exe", args, staging, "get \"" + file.Folder + "/" + file.Leaf + "\" received.part", valid, file.Bytes);
        }
    }
}
