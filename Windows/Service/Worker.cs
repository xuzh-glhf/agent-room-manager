using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace AgentRoom
{
    internal sealed class Worker
    {
        readonly Room room;
        readonly ManualResetEvent stopping = new ManualResetEvent(false);
        readonly SemaphoreSlim slots = new SemaphoreSlim(32);
        readonly object logLock = new object();

        Worker(Room room) { this.room = room; }

        public static int Run()
        {
            var room = Catalog.Load(Paths.Current);
            room.RequireValid();
            if (room.id != Shared.Env("ROOM_INSTANCE_ID")) throw new IOException("请通过 daemon start 启动服务。");
            var worker = new Worker(room);
            try
            {
                using (worker.stopping)
                {
                    string path = room.FileAt(".roomd.lock");
                    Paths.NoLinks(path);
                    using (File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                        worker.Serve();
                }
                return 0;
            }
            catch (Exception ex) { worker.Log(ex.Message); throw; }
        }

        void Log(string message)
        {
            lock (logLock)
            {
                try
                {
                    var path = room.FileAt("roomd.log");
                    Paths.NoLinks(path);
                    File.AppendAllText(path, DateTimeOffset.Now.ToString("o") + " " + message + Environment.NewLine, Shared.Utf8);
                }
                catch (IOException) {}
                catch (UnauthorizedAccessException) {}
            }
        }

        void Serve()
        {
            int pid = Process.GetCurrentProcess().Id;
            int preferred = Paths.CheckPort(int.Parse(Shared.Env("ROOM_PORT")));
            string pidFile = room.FileAt("roomd.pid");
            foreach (string name in new[] { "agents", "archive", "export" })
            {
                Paths.NoLinks(room.FileAt(name));
                Directory.CreateDirectory(room.FileAt(name));
            }
            using (var board = new Board(preferred, Log))
            using (var store = new RoomStore(room, board.Port, pid))
            {
                try
                {
                    board.Start(store);
                    var archive = new ChatArchive(room, Shared.Env("ROOM_CHAT_SRC"), Log);
                    archive.Check();
                    Shared.Write(room.FileAt("roomd.port"), board.Port.ToString());
                    Shared.Write(pidFile, pid.ToString());
                    Log("已启动，PID " + pid + "，看板端口 " + board.Port);
                    store.StartInbox();
                    Listen(store, archive);
                }
                finally
                {
                    board.Dispose();
                    if (File.Exists(pidFile)) File.Delete(pidFile);
                    Log("服务已停止。");
                }
            }
        }

        void Listen(RoomStore store, ChatArchive archive)
        {
            var acl = new PipeSecurity();
            acl.SetAccessRuleProtection(true, false);
            using (var identity = WindowsIdentity.GetCurrent())
                acl.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            var next = Stopwatch.StartNew();
            while (!stopping.WaitOne(0))
            {
                var pipe = new NamedPipeServerStream(Ipc.Name(room), PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 16384, 16384, acl);
                bool assigned = false;
                try
                {
                    var connect = pipe.BeginWaitForConnection(null, null);
                    var signals = new[] { stopping, connect.AsyncWaitHandle };
                    while (true)
                    {
                        int signal = WaitHandle.WaitAny(signals, 1000);
                        if (signal == 0) return;
                        if (next.ElapsedMilliseconds >= 1000) { archive.Check(); next.Restart(); }
                        if (signal == 1) break;
                    }
                    pipe.EndWaitForConnection(connect);
                    if (!slots.Wait(0)) continue;
                    assigned = true;
                    ThreadPool.QueueUserWorkItem(_ => ServeClient(pipe, store));
                }
                finally { if (!assigned) pipe.Dispose(); }
            }
        }

        void ServeClient(NamedPipeServerStream pipe, RoomStore store)
        {
            using (pipe)
            using (var deadline = new Timer(_ => pipe.Dispose(), null, 15000, Timeout.Infinite))
            {
                try
                {
                    var req = Ipc.Read(pipe);
                    if (req.Text("room_id") != room.id) throw new IOException("房间身份不匹配。");
                    if (req.Text("op") == "sftp.pull") deadline.Change(135000, Timeout.Infinite);
                    bool stop = req.Text("op") == "stop";
                    Map response = stop ? new Map() : store.Execute(req);
                    response["room_id"] = room.id;
                    response["ok"] = true;
                    Ipc.Write(pipe, response);
                    if (stop) stopping.Set();
                }
                catch (Exception ex)
                {
                    try { Ipc.Write(pipe, new Map { { "ok", false }, { "room_id", room.id }, { "error", ex.Message } }); }
                    catch (IOException) {}
                    catch (ObjectDisposedException) {}
                }
                finally { slots.Release(); }
            }
        }
    }

    internal sealed class ChatArchive
    {
        readonly string source, folder;
        readonly Action<string> log;
        string lastSignature, lastError;
        long lastWrite = -1;
        long length = -1;

        public ChatArchive(Room room, string source, Action<string> log)
        {
            this.source = string.IsNullOrEmpty(source) ? "" : Paths.Full(source);
            folder = room.FileAt("archive");
            this.log = log;
            if (this.source.Length == 0) return;
            string last = Directory.EnumerateFiles(folder, "chat-*.md").OrderByDescending(x => x).FirstOrDefault();
            if (last != null) lastSignature = Path.GetFileNameWithoutExtension(last).Split('-').Last();
        }

        public void Check()
        {
            if (source.Length == 0) return;
            try
            {
                var info = new FileInfo(source);
                if (!info.Exists) throw new FileNotFoundException("找不到聊天源文件。");
                if (info.LastWriteTimeUtc.Ticks == lastWrite && info.Length == length) return;
                if (info.Length > 32 * 1024 * 1024) throw new IOException("聊天源文件超过 32 MiB，本次未归档。");
                byte[] data;
                using (var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                    data = reader.ReadBytes((int)info.Length);
                if (data.Length != info.Length) return;
                string signature;
                using (var hash = System.Security.Cryptography.SHA256.Create())
                    signature = BitConverter.ToString(hash.ComputeHash(data)).Replace("-", "").Substring(0, 16);
                if (signature != lastSignature)
                {
                    Paths.NoLinks(folder);
                    string name = "chat-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + signature + ".md";
                    using (var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write))
                        file.Write(data, 0, data.Length);
                    lastSignature = signature;
                }
                length = data.Length;
                lastWrite = info.LastWriteTimeUtc.Ticks;
                lastError = null;
            }
            catch (Exception ex)
            {
                if (lastError != ex.Message) log("归档失败：" + ex.Message);
                lastError = ex.Message;
            }
        }
    }
}
