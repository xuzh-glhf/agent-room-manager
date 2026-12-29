using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace AgentRoom
{
    // Deliberately tiny, loopback-only HTTP/1.1 endpoint. One request per
    // connection, no arbitrary file paths, forwarding or daemon controls.
    internal sealed class Board : IDisposable
    {
        static readonly string[] Allowed = { "board", "tail", "message", "search", "post", "task.add", "task.claim", "task.update", "task.dispatch", "task.sync", "task.context", "decision.add", "decision.review",
            "invite.catalog", "invite.add", "invite.verify", "request.cancel", "admin.upgrade", "room.settings", "card.group", "usage.read",
            "request.retry.preview", "request.retry", "command.review",
            "workbench.link", "workbench.unlink", "workbench.check",
            "admin.policy", "admin.confirm", "admin.directory", "member.alias", "workspaces.save", "workspaces.pick", "workspaces.access", "workspaces.sftp",
            "board.archive", "board.preview", "board.sync", "board.review", "mention.read" };
        readonly string session = Shared.Secret();
        readonly Action<string> log;
        readonly SemaphoreSlim slots = new SemaphoreSlim(32);
        readonly TcpListener listener;
        readonly string authority;
        readonly Dictionary<string, byte[]> assets = new Dictionary<string, byte[]>();
        volatile bool closed;
        RoomStore store;
        public int Port { get; private set; }

        public Board(int preferred, Action<string> log)
        {
            this.log = log;
            for (int port = preferred; port <= Math.Min(65535, preferred + 30); ++port)
            {
                var candidate = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                try
                {
                    candidate.Start(64);
                    listener = candidate;
                    Port = port;
                    authority = "127.0.0.1:" + port;
                    return;
                }
                catch (SocketException) { candidate.Stop(); }
            }
            log("未找到可用的看板端口。命令行和 MCP 仍可使用。");
        }

        public void Start(RoomStore store)
        {
            this.store = store;
            if (listener == null) return;
            assets["/"] = Shared.Utf8.GetBytes(Shared.Resource("board.html").Replace("{{session}}", session)
                .Replace("{{identity}}", store.BoardIdentity).Replace("{{version}}", Shared.Version));
            assets["/markdown-libs.js"] = Shared.Utf8.GetBytes(Shared.Resource("markdown-it.min.js") + "\n;\n" +
                Shared.Resource("katex.min.js"));
            assets["/board.js"] = Shared.Utf8.GetBytes(Shared.Resource("files.js") + "\n" +
                Shared.Resource("markdown.js") + "\n" + Shared.Resource("aliases.js") + "\n" + Shared.Resource("workflow.js") + "\n" + Shared.Resource("tasks.js") + "\n" + Shared.Resource("board-sync.js") + "\n" + Shared.Resource("workspaces.js") + "\n" + Shared.Resource("sound.js") + "\n" + Shared.Resource("board.js") + "\n" + Shared.Resource("invite.js"));
            assets["/highlight.js"] = Shared.Utf8.GetBytes("self.Prism={manual:true,disableWorkerMessageHandler:true};\n" +
                Shared.Resource("prism.min.js") + "\n;\n" + Shared.Resource("highlight.js"));
            assets["/board.css"] = Shared.Utf8.GetBytes(Shared.Resource("board.css") + "\n" + Shared.Resource("markdown.css"));
            assets["/markdown-notices.txt"] = Shared.Utf8.GetBytes(Shared.Resource("NOTICES.txt"));
            using (var stream = typeof(Board).Assembly.GetManifestResourceStream("icon.png"))
            using (var reader = new BinaryReader(stream)) assets["/icon.png"] = reader.ReadBytes((int)stream.Length);
            var acceptor = new Thread(Accept) { IsBackground = true, Name = "Agent Room board" };
            acceptor.Start();
        }

        void Accept()
        {
            while (!closed)
            {
                try
                {
                    var client = listener.AcceptTcpClient();
                    if (slots.Wait(0)) ThreadPool.QueueUserWorkItem(_ => Handle(client));
                    else client.Close();
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex)
                {
                    if (!closed) { log(ex.Message); Thread.Sleep(100); }
                }
            }
        }

        void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 8000;
                    using (var stream = client.GetStream())
                    using (var input = new BufferedStream(stream, 8192))
                    {
                        try { Route(input, stream); }
                        catch (InvalidDataException) { Error(stream, 400, "请求格式不正确。"); }
                        catch (ArgumentException ex) { Error(stream, 400, ex.Message); }
                        catch (InvalidOperationException ex) { Error(stream, 409, ex.Message); }
                    }
                }
                catch (IOException) {}
                catch (SocketException) {}
                catch (ObjectDisposedException) {}
                catch (Exception ex) { log("看板请求失败：" + ex.Message); }
                finally { slots.Release(); }
            }
        }

        void Route(Stream input, Stream output)
        {
            var header = new StringBuilder();
            while (header.Length < 16384)
            {
                int ch = input.ReadByte();
                if (ch < 0) return;
                if (ch > 127 || ch == 0) throw new InvalidDataException();
                header.Append((char)ch);
                int n = header.Length;
                if (n >= 4 && ch == 10 && header[n-2] == 13 && header[n-3] == 10 && header[n-4] == 13) break;
            }
            if (header.Length >= 16384) throw new InvalidDataException();
            string[] lines = header.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) throw new InvalidDataException();
            string[] parts = lines[0].Split(' ');
            if (parts.Length != 3 || parts[2] != "HTTP/1.1") throw new InvalidDataException();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines.Skip(1))
            {
                int i = line.IndexOf(':');
                if (i < 1) throw new InvalidDataException();
                string field = line.Substring(0, i).Trim();
                if (headers.ContainsKey(field)) throw new InvalidDataException();
                headers[field] = line.Substring(i + 1).Trim();
            }
            if (headers.ContainsKey("Transfer-Encoding")) throw new InvalidDataException();
            string path = parts[1];
            bool upload = parts[0] == "POST" && path == "/api/upload";
            string size;
            int length = 0;
            if (headers.TryGetValue("Content-Length", out size) &&
                (!int.TryParse(size, out length) || length < 0 || length > (upload ? RoomStore.MaxUploadBytes + 65540 : 65536)))
                throw new InvalidDataException();
            byte[] bytes = upload ? null : new BinaryReader(input, Shared.Utf8, true).ReadBytes(length);
            if (!upload && bytes.Length != length) throw new InvalidDataException();
            string host, origin, site;
            if (!headers.TryGetValue("Host", out host) || host != authority ||
                headers.TryGetValue("Origin", out origin) && origin != "http://" + authority ||
                headers.TryGetValue("Sec-Fetch-Site", out site) && site != "same-origin" && site != "none")
            { Error(output, 403, "仅允许从本机房间看板访问。"); return; }
            if (parts[0] == "GET")
            {
                if (path.StartsWith("/preview/", StringComparison.Ordinal) || path.StartsWith("/download/", StringComparison.Ordinal))
                {
                    string token;
                    if ((!headers.TryGetValue("Sec-Fetch-Site", out site) || site != "same-origin") &&
                        (!headers.TryGetValue("X-Room-Session", out token) || token != session))
                    { Error(output, 403, "请在当前房间打开附件。"); return; }
                    bool preview = path.StartsWith("/preview/", StringComparison.Ordinal);
                    string id = path.Substring(preview ? 9 : 10);
                    Guid parsed;
                    if (!Guid.TryParseExact(id, "N", out parsed)) throw new InvalidDataException();
                    SendFile(output, store.Attachment(parsed.ToString("N")), preview);
                    return;
                }
                if (assets.ContainsKey(path))
                {
                    string type = path == "/" ? "text/html" : path.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" :
                        path == "/board.css" ? "text/css" : path == "/markdown-notices.txt" ? "text/plain" : "image/png";
                    Send(output, 200, type, assets[path]); return;
                }
                if (path == "/api/readme")
                {
                    string token;
                    if (headers.TryGetValue("X-Room-Session", out token) && token != session)
                    { Error(output, 403, "房间已变更，请从管理器重新打开。"); return; }
                    var guide = store.Execute(new Map { { "op", "readme" } });
                    guide["ok"] = true;
                    Json(output, 200, guide); return;
                }
            }
            if (parts[0] == "POST" && (path == "/api" || upload))
            {
                string token, type;
                if (!headers.TryGetValue("X-Room-Session", out token) || token != session ||
                    !headers.TryGetValue("Origin", out origin) || origin != "http://" + authority)
                { Error(output, 403, "房间已重启或看板已变更，请从管理器重新打开。"); return; }
                if (length == 0 || !headers.TryGetValue("Content-Type", out type) || type.Split(';')[0].Trim() != (upload ? "application/octet-stream" : "application/json"))
                    throw new InvalidDataException();
                if (upload)
                {
                    var posted = store.Upload(input, length);
                    posted["ok"] = true;
                    Json(output, 200, posted);
                    return;
                }
                Map request = Map.Parse(new UTF8Encoding(false, true).GetString(bytes));
                if (!Allowed.Contains(request.Text("op"))) { Error(output, 403, "看板不支持此操作。"); return; }
                // The native picker is interactive. Never wait for it while holding the room database lock.
                var result = request.Text("op") == "workspaces.pick" ? WorkspacePicker.Pick() : store.Execute(request, true);
                result["ok"] = true;
                Json(output, 200, result);
                return;
            }
            Error(output, 404, "地址不存在。");
        }

        static void Error(Stream output, int code, string message)
        {
            Json(output, code, new { ok = false, error = message });
        }

        static void Json(Stream output, int code, object data)
        {
            Send(output, code, "application/json", Shared.Utf8.GetBytes(Shared.Json(data)));
        }

        static void SendFile(Stream output, Map file, bool preview)
        {
            string mime = file.Text("mime");
            if (preview && !mime.StartsWith("image/", StringComparison.Ordinal))
            { Error(output, 400, "仅图片可预览。"); return; }
            string path = file.Text("path");
            Paths.NoLinks(path);
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length != file.Number("size")) throw new InvalidDataException();
                string disposition = (preview ? "inline" : "attachment") + "; filename*=UTF-8''" + Uri.EscapeDataString(file.Text("name"));
                byte[] header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: " +
                    (preview ? mime : "application/octet-stream") + "\r\nContent-Disposition: " + disposition +
                    "\r\nContent-Length: " + input.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\n" +
                    "X-Content-Type-Options: nosniff\r\nCross-Origin-Resource-Policy: same-origin\r\n" +
                    "Content-Security-Policy: default-src 'none'; sandbox\r\n\r\n");
                output.Write(header, 0, header.Length);
                input.CopyTo(output);
            }
        }

        static void Send(Stream output, int code, string type, byte[] data)
        {
            byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 " + code + (code == 200 ? " OK" : " Error") +
                "\r\nContent-Type: " + type + (type == "image/png" ? "" : "; charset=utf-8") +
                "\r\nContent-Length: " + data.Length + "\r\nConnection: close\r\nCache-Control: no-store" +
                "\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nCross-Origin-Resource-Policy: same-origin" +
                "\r\nContent-Security-Policy: default-src 'self'; img-src 'self' blob:; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'none'\r\n\r\n");
            output.Write(headers, 0, headers.Length);
            output.Write(data, 0, data.Length);
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            if (listener != null) listener.Stop();
        }
    }
}
