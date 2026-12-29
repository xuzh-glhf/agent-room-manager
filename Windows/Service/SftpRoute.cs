using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    // A persistent, owner-selected route, never a command supplied by a model.
    // Only the verified member, source roots and receiving folder survive a turn.
    internal sealed class SftpRoute
    {
        public const int FileLimit = 256 * 1024 * 1024;
        public const int CallLimit = 6;
        public string Address, Login, Fingerprint, Inbox, Partner, Primary;
        public int Port;
        public string[] Sources;

        public Map Settings()
        {
            return new Map { { "address", Address }, { "port", Port }, { "login", Login },
                { "fingerprint", Fingerprint }, { "inbox", Inbox }, { "sources", Sources }, { "partner", Partner } };
        }

        public Map Instructions()
        {
            return new Map { { "sources", Sources }, { "inbox", Inbox }, { "max_bytes", FileLimit },
                { "extensions", "zip,gz,png,jpg,jpeg,webp,pdf,csv,json,jsonl,txt,md" } };
        }

        // Restrict both the OpenSSH batch language and Windows device/stream
        // paths. No escaping, globs, hidden directories or drive-relative paths.
        static bool Safe(string path)
        {
            return path.Length > 0 && path.Length <= 220 && path.IsNormalized() &&
                Regex.IsMatch(path, @"\A[\p{L}\p{M}\p{N} _.,+()\-/]+\z") &&
                path.Split('/').All(p => p.Length > 0 && p == p.Trim() && !p.EndsWith(".") &&
                    !p.StartsWith(".") && !p.StartsWith("-") &&
                    !Regex.IsMatch(p, @"\A(?:con|nul|prn|aux|com[0-9¹²³]|lpt[0-9¹²³]) *(?:\.|\z)",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        }

        public static SftpRoute From(Map data, string root)
        {
            var config = new SftpRoute {
                Primary = root, Address = data.Text("address"), Port = data.Number("port"),
                Login = data.Text("login"), Fingerprint = data.Text("fingerprint"),
                Partner = data.Text("partner"), Inbox = data.Text("inbox")
            };
            IPAddress ip;
            if (!IPAddress.TryParse(config.Address, out ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                ip.ToString() != config.Address || config.Port < 1 || config.Port > 65535 ||
                !Regex.IsMatch(config.Login, @"\A[a-zA-Z_][a-zA-Z0-9_-]{0,63}\z"))
                throw new ArgumentException("请检查 SFTP 的 IPv4 地址、端口和远端用户名。");
            if (!Regex.IsMatch(config.Fingerprint, @"\ASHA256:[a-zA-Z0-9+/]{43}\z"))
                throw new ArgumentException("请填写已核实的 ED25519 主机指纹，格式为 SHA256:…");
            object raw;
            var sources = data.TryGetValue("sources", out raw) ? raw as IList : null;
            if (sources == null || sources.Count < 1 || sources.Count > 4 ||
                !sources.Cast<object>().All(x => x is string && ((string)x).StartsWith("/") && Safe(((string)x).Substring(1))))
                throw new ArgumentException("请填写 1–4 个远端真实绝对目录，不能用软链接、通配符或隐藏目录。");
            config.Sources = sources.Cast<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (!Safe(config.Inbox) || config.Inbox.Contains("/"))
                throw new ArgumentException("接收目录必须是主目录下的一个普通子文件夹。");
            config.LocalDirectory("");
            return config;
        }

        public string LocalDirectory(string suffix)
        {
            var dir = Path.GetFullPath(Path.Combine(Primary, Inbox, suffix.Replace('/', '\\')));
            if (!Paths.Contains(Primary, dir) || dir.Length > 235)
                throw new ArgumentException("接收路径过长或超出工作目录。");
            Paths.NoLinks(dir);
            return dir;
        }

        public string Seal(string scope)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Shared.Utf8.GetBytes(Shared.Json(Settings())),
                Shared.Utf8.GetBytes(scope), DataProtectionScope.CurrentUser));
        }

        public static Map Unseal(string data, string scope)
        {
            if (data == "" || scope == "") return null;
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(data),
                    Shared.Utf8.GetBytes(scope), DataProtectionScope.CurrentUser);
                return Map.Parse(Shared.Utf8.GetString(bytes));
            }
            catch (FormatException) { return null; }
            catch (CryptographicException) { return null; }
        }

        internal sealed class Request
        {
            public string Folder, Leaf, Destination, Digest;
            public int Bytes;
        }

        public Request Parse(Map args)
        {
            string file = args.Text("file"), to = args.Text("destination"), hash = args.Text("sha256");
            int source = args.Number("source") - 1, length = args.Number("bytes");
            if (args.Count != 5 || args.Keys.Any(k => k != "source" && k != "file" && k != "destination" &&
                k != "sha256" && k != "bytes") || !(args["source"] is int) || !(args["bytes"] is int) ||
                !(args["file"] is string) || !(args["destination"] is string) || !(args["sha256"] is string) ||
                source < 0 || source >= Sources.Length || length < 1 || length > FileLimit ||
                !Regex.IsMatch(hash, @"\A[a-fA-F0-9]{64}\z"))
                throw new ArgumentException("请提供来源序号、相对路径、准确字节数（大于 0 且不超过 256 MiB）和 SHA-256。");
            if (!Safe(file) || !Safe(to) || Path.GetFileName(file) != Path.GetFileName(to) ||
                !Instructions().Text("extensions").Split(',').Contains(Path.GetExtension(to).TrimStart('.'), StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("仅可接收允许的文件类型，文件名须一致。路径用 / 分隔，不得包含绝对路径、隐藏文件、通配符或 ..。");
            int split = file.LastIndexOf('/');
            var result = new Request { Folder = Sources[source] + (split < 0 ? "" : "/" + file.Substring(0, split)),
                Leaf = file.Substring(split + 1), Destination = to, Bytes = length, Digest = hash.ToLowerInvariant() };
            if (Path.Combine(LocalDirectory(""), to).Length > 245)
                throw new ArgumentException("接收目录和文件名过长。");
            return result;
        }
    }
}
