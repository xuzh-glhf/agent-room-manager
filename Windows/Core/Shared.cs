using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

[assembly: AssemblyProduct("Agent Room for Windows")]
[assembly: AssemblyMetadata("Contributors", "xuzh-glhf, Codex")]
[assembly: AssemblyVersion(AgentRoom.Shared.Version)]
[assembly: AssemblyFileVersion(AgentRoom.Shared.Version + ".0")]
[assembly: AssemblyInformationalVersion(AgentRoom.Shared.Version)]

namespace AgentRoom
{
    // The same small protocol is used by the manager, room.exe and the per-room worker.
    internal sealed class Map : Dictionary<string, object>
    {
        public Map() : base(StringComparer.Ordinal) {}
        public Map(IDictionary<string, object> src) : base(src, StringComparer.Ordinal) {}

        public string Text(string key, string fallback = "")
        {
            object value;
            return TryGetValue(key, out value) && value != null
                ? Convert.ToString(value, CultureInfo.InvariantCulture) : fallback;
        }

        public int Number(string key, int fallback = 0)
        {
            int result;
            return int.TryParse(Text(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out result)
                ? result : fallback;
        }

        public bool Flag(string key)
        {
            object value;
            return TryGetValue(key, out value) && value is bool && (bool)value;
        }

        public Map Child(string key)
        {
            object value;
            var child = TryGetValue(key, out value) ? value as IDictionary<string, object> : null;
            return child == null ? new Map() : new Map(child);
        }

        public IEnumerable<Map> Rows(string key)
        {
            object value;
            if (!TryGetValue(key, out value) || value is string || !(value is IEnumerable)) yield break;
            foreach (object row in (IEnumerable)value)
            {
                var map = row as IDictionary<string, object>;
                if (map != null) yield return new Map(map);
            }
        }

        public static Map Parse(string data)
        {
            var parsed = Shared.Serializer().Deserialize<Dictionary<string, object>>(data);
            if (parsed == null) throw new InvalidDataException("需要 JSON 对象");
            return new Map(parsed);
        }
    }

    internal static class Shared
    {
        public const string Version = "2.0.1";
        public const int MaxBytes = 16 * 1024 * 1024;
        public static readonly Encoding Utf8 = new UTF8Encoding(false);

        public static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxBytes, RecursionLimit = 30 };
        }

        public static string Json(object value) { return Serializer().Serialize(value); }
        public static long Now { get { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); } }

        public static string Digest(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(value))).Replace("-", "");
        }

        public static string Secret()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        public static string Resource(string name)
        {
            using (var stream = typeof(Shared).Assembly.GetManifestResourceStream(name))
            using (var reader = new StreamReader(stream, Utf8)) return reader.ReadToEnd();
        }

        // Write beside the destination. Readers never see a partial metadata file.
        public static void Write(string path, string content, bool replace = true)
        {
            var temp = Path.Combine(Path.GetDirectoryName(path), ".write-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(temp, content, Utf8);
                if (replace && File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public static string Read(string path, int max = 1024 * 1024)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > max) throw new InvalidDataException("文件过大：" + path);
                using (var reader = new StreamReader(stream, Utf8)) return reader.ReadToEnd();
            }
        }

        public static string Env(string name, string fallback = "")
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }
    }

    // Serialize lifecycle operations across separate GUI, CLI and MCP processes.
    internal sealed class Gate : IDisposable
    {
        private readonly Mutex mutex;
        public Gate(string path)
        {
            mutex = new Mutex(false, @"Local\AgentRoom-" + Shared.Digest(path.ToUpperInvariant()));
            try
            {
                if (mutex.WaitOne(20000)) return;
            }
            catch (AbandonedMutexException) { return; }
            mutex.Dispose();
            throw new TimeoutException("其他进程正在管理此房间，请稍后重试。");
        }

        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
