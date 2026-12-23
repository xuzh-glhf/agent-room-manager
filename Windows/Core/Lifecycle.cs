using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace AgentRoom
{
    // Local named pipes replace room.sock. Never act on a PID or port from disk.
    internal static class Ipc
    {
        public static string Name(Room room)
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return "agent-room-" + Shared.Digest(identity.User.Value + "|" + room.Home.ToUpperInvariant() + "|" + room.id);
        }

        // A bounded length-prefixed frame supports multi-line messages and Unicode paths.
        public static Map Read(Stream stream)
        {
            var reader = new BinaryReader(stream, Shared.Utf8, true);
            int length = reader.ReadInt32();
            if (length <= 0 || length > Shared.MaxBytes) throw new InvalidDataException("房间数据长度无效。");
            byte[] data = reader.ReadBytes(length);
            if (data.Length != length) throw new EndOfStreamException("房间连接提前关闭。");
            return Map.Parse(Shared.Utf8.GetString(data));
        }

        public static void Write(Stream stream, Map data)
        {
            var bytes = Shared.Utf8.GetBytes(Shared.Json(data));
            if (bytes.Length > Shared.MaxBytes) throw new InvalidDataException("返回内容过长，请减少读取条数。");
            var writer = new BinaryWriter(stream, Shared.Utf8, true);
            writer.Write(bytes.Length);
            writer.Write(bytes);
            writer.Flush();
        }

        public static Map Call(Room room, Map request, int timeout = 5000)
        {
            room.RequireValid();
            using (var pipe = new NamedPipeClientStream(".", Name(room), PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                pipe.Connect(Math.Min(timeout, 1500));
                request["room_id"] = room.id;
                var exchange = Task.Run(() => { Write(pipe, request); return Read(pipe); });
                if (Task.WaitAny(new Task[] { exchange }, timeout) == -1)
                    throw new TimeoutException("房间服务未响应，请稍后重试。");
                var response = exchange.GetAwaiter().GetResult();
                if (response.Text("room_id") != room.id) throw new IOException("房间身份不匹配。");
                if (!response.Flag("ok")) throw new InvalidOperationException(response.Text("error", "操作失败。"));
                return response;
            }
        }
    }

    internal static class Lifecycle
    {
        public static Map Probe(Room room)
        {
            if (!room.Ready || !File.Exists(room.FileAt("roomd.pid"))) return null;
            try { return Ipc.Call(room, new Map { { "op", "status" } }, 650); }
            catch (TimeoutException) { return null; }
            catch (IOException) { return null; }
        }

        static bool Locked(Room room)
        {
            string path = room.FileAt(".roomd.lock");
            if (!File.Exists(path)) return false;
            try
            {
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) return false;
            }
            catch (IOException) { return true; }
        }

        public static Map Start(Room room, int? port = null, string source = null)
        {
            using (new Gate(room.Home))
            {
                var current = Catalog.Load(room.Home);
                if (!current.Ready) current = Catalog.Initialize(current.Home, "main", port ?? current.port, source);
                if (room.Ready && room.id != current.id) throw new IOException("房间已变化，请刷新后重试。");
                RoomDocs.Ensure(current);
                var status = Probe(current);
                if (status != null) return status;
                if (Locked(current)) throw new IOException("房间正在启动或停止，请稍后重试。");
                if (!File.Exists(Paths.Cli)) throw new FileNotFoundException("未找到配套的 room.exe：" + Paths.Cli);
                string log = current.FileAt("roomd.log");
                using (var child = WorkerProcess.Start(current, port ?? current.port, source ?? current.chat_src))
                {
                    var timer = Stopwatch.StartNew();
                    while (timer.ElapsedMilliseconds < 12000)
                    {
                        status = Probe(current);
                        if (status != null) return status;
                        if (child.WaitOne(90)) throw new IOException("房间服务启动失败，请查看 " + log);
                    }
                }
                throw new TimeoutException("启动超时，请检查 " + log);
            }
        }

        public static void Stop(Room room)
        {
            using (new Gate(room.Home))
            {
                Room current = Catalog.Load(room.Home);
                if (!current.Ready) return;
                if (room.id != current.id) throw new IOException("房间已变化，请重新选择。");
                StopLocked(current);
            }
        }

        internal static void StopLocked(Room room)
        {
            var status = Probe(room);
            if (status == null)
            {
                if (Locked(room)) throw new IOException("服务未响应，已保留房间数据。");
                return;
            }
            Ipc.Call(room, new Map { { "op", "stop" } });
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 7000)
            {
                if (!Locked(room) && !File.Exists(room.FileAt("roomd.pid"))) return;
                Thread.Sleep(60);
            }
            throw new TimeoutException("服务尚未完全退出，已保留房间数据。");
        }
    }
}
