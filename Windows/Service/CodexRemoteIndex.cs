using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    // A desktop project is not a connection. Only live, independently
    // validated app-server rows can authorize an invitation. This index is
    // local to the Windows user, outside room data and release artifacts.
    internal static class CodexRemoteIndex
    {
        static readonly byte[] Purpose = Shared.Utf8.GetBytes("AgentRoom.CodexDirectory.v1");
        static string Location
        {
            get { return Path.Combine(Path.GetDirectoryName(Paths.Registry), "connections", "codex-directory.dat"); }
        }

        public static long Revision
        {
            get
            {
                try { return File.Exists(Location) ? File.GetLastWriteTimeUtc(Location).Ticks : 0; }
                catch (Exception) { return 0; }
            }
        }

        public static bool IsControlHost(string host)
        {
            return Regex.IsMatch(host ?? "", @"\Aremote-control:[A-Za-z0-9_.-]{1,192}\z");
        }

        public static string Key(string host, string project)
        {
            return "desktop:" + Shared.Digest(host + "\n" + project);
        }

        // Keep only the identifiers and presentation fields needed by the
        // picker. In particular, never persist summaries, turns or outputs.
        static Map Sanitize(Map input)
        {
            var projects = new Dictionary<string,Map>(StringComparer.Ordinal);
            var rows = new List<Map>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in input.Rows("projects"))
            {
                string host = p.Text("hostId"), project = p.Text("projectId");
                if (!IsControlHost(host) || !ValidId(project) || p.Text("projectKind", "remote") != "remote") continue;
                string key = Key(host, project);
                projects[key] = new Map { { "hostId", host }, { "projectId", project },
                    { "hostDisplayName", Clean(p.Text("hostDisplayName"), 100) } };
            }
            foreach (var t in input.Rows("threads"))
            {
                string host = t.Text("hostId"), project = t.Text("projectId");
                Guid thread;
                if (!IsControlHost(host) || !ValidId(project) || !projects.ContainsKey(Key(host, project)) ||
                    !Guid.TryParseExact(t.Text("id"), "D", out thread) || thread == Guid.Empty ||
                    t.Flag("archived") || t.Flag("ephemeral") || !ids.Add(host + "\n" + thread)) continue;
                var row = new Map { { "hostId", host }, { "projectId", project }, { "id", thread.ToString() },
                    { "title", Clean(t.Text("title"), 240) } };
                try
                {
                    var member = MemberId.Create(t.Text("model"), t.Text("reasoningEffort"));
                    row["model"] = member.Model;
                    row["reasoningEffort"] = member.Effort;
                }
                catch (ArgumentException) { } // Display the title without guessing a model.
                rows.Add(row);
            }
            return new Map { { "projects", projects.Values.ToList() }, { "threads", rows } };
        }

        public static string Clean(string value, int limit)
        {
            value = Regex.Replace(value, @"[\p{Cc}\p{Cf}]+", " ").Trim();
            if (value.Length <= limit) return value;
            return value.Substring(0, char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit);
        }

        public static bool ValidId(string value)
        {
            return Regex.IsMatch(value ?? "", @"\A[A-Za-z0-9._:-]{1,160}\z");
        }

        public static Map Load()
        {
            try
            {
                string file = Location;
                if (!File.Exists(file)) return new Map();
                Paths.NoLinks(file);
                var bytes = Convert.FromBase64String(Shared.Read(file, Shared.MaxBytes));
                var stored = Map.Parse(Shared.Utf8.GetString(ProtectedData.Unprotect(bytes, Purpose, DataProtectionScope.CurrentUser)));
                long observed;
                if (stored.Number("format") != 1 || !long.TryParse(stored.Text("observed"), out observed) ||
                    observed <= 0 || observed > Shared.Now + 60000) return new Map();
                var clean = Sanitize(stored);
                clean["observed"] = observed;
                return clean;
            }
            catch (Exception) { return new Map(); } // Missing/unreadable index never hides a project.
        }

        // The desktop tool can be absent in a standalone app-server. A
        // signed-in desktop session can also provide an inventory via stdin.
        public static Map Import()
        {
            if (!Console.IsInputRedirected) throw new ArgumentException("请通过标准输入提供 UTF-8 项目和对话目录。");
            Map input;
            try
            {
                using (var stream = Console.OpenStandardInput())
                using (var data = new MemoryStream())
                {
                    var bytes = new byte[8192];
                    int n;
                    while ((n = stream.Read(bytes, 0, bytes.Length)) > 0)
                    {
                        if (data.Length + n > Shared.MaxBytes) throw new InvalidDataException();
                        data.Write(bytes, 0, n);
                    }
                    input = Map.Parse(Shared.Utf8.GetString(data.ToArray()).TrimStart('\uFEFF'));
                }
            }
            catch (Exception) { throw new ArgumentException("目录需要完整的 UTF-8 JSON 对象，大小不超过 16 MB。"); }
            return Save(input);
        }

        public static Map Save(Map input, long? expectedRevision = null)
        {
            if (!input.ContainsKey("projects") || !input.ContainsKey("threads") ||
                !(input["projects"] is System.Collections.IList) || !(input["threads"] is System.Collections.IList))
                throw new ArgumentException("请提供 projects 和 threads 两个数组。");
            var index = Sanitize(input);
            if (!index.Rows("projects").Any() || (input.Rows("threads").Any() && !index.Rows("threads").Any()))
                throw new ArgumentException("目录中没有可匹配的 Codex 远程项目，已保留上次目录。");
            index["observed"] = Shared.Now;
            index["format"] = 1;
            var bytes = Shared.Utf8.GetBytes(Shared.Json(index));
            if (bytes.Length > Shared.MaxBytes / 2) throw new InvalidDataException("目录过大。");
            string file = Location;
            Paths.NoLinks(file);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var encrypted = Convert.ToBase64String(ProtectedData.Protect(bytes, Purpose, DataProtectionScope.CurrentUser));
            using (new Gate(file))
            {
                if (expectedRevision.HasValue && expectedRevision.Value != Revision)
                    throw new InvalidOperationException("目录已在另一个窗口更新，已保留最新目录。");
                Shared.Write(file, encrypted);
            }
            return new Map { { "project_count", index.Rows("projects").Count() },
                { "thread_count", index.Rows("threads").Count() } };
        }

        public static Map Collect(CodexConnection rpc, string admin, HashSet<string> permitted)
        {
            var projects = rpc.DesktopDirectory(admin, null, "").Rows("projects")
                .Where(p => IsControlHost(p.Text("hostId")) && permitted.Contains(Key(p.Text("hostId"), p.Text("projectId"))))
                .ToList();
            if (projects.Count == 0 || !permitted.SetEquals(projects.Select(p => Key(p.Text("hostId"), p.Text("projectId")))))
                throw new InvalidOperationException("桌面目录不完整，已保留上次标题。");
            var threads = new List<Map>();
            foreach (string host in projects.Select(p => p.Text("hostId")).Distinct())
            {
                var cursors = new HashSet<string>();
                string cursor = "";
                do
                {
                    var page = rpc.DesktopDirectory(admin, host, cursor);
                    if (!page.ContainsKey("threads") || !(page["threads"] is System.Collections.IList) ||
                        !cursors.Add(cursor) || cursors.Count > 100)
                        throw new InvalidOperationException("远程对话列表不完整。");
                    threads.AddRange(page.Rows("threads").Where(t => t.Text("hostId") == host));
                    cursor = page.Text("nextCursor");
                } while (cursor.Length > 0);
            }
            return new Map { { "projects", projects }, { "threads", threads } };
        }
    }
}
