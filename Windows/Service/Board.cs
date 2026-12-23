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
    // connection, no URL-to-file mapping, no forwarding and no daemon controls.
    internal sealed class Board : IDisposable
    {
        static readonly string[] Allowed = { "board", "tail", "search", "post", "task.add", "task.claim", "task.update", "decision.add",
            "invite.catalog", "invite.add", "request.cancel" };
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
            assets["/"] = Shared.Utf8.GetBytes(Shared.Resource("board.html").Replace("{{session}}", session));
            assets["/board.js"] = Shared.Utf8.GetBytes(Shared.Resource("board.js") + "\n" + Shared.Resource("invite.js"));
            assets["/board.css"] = Shared.Utf8.GetBytes(Shared.Resource("board.css"));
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
            // Drain a bounded request before replying, even when access will be
            // denied. Closing with unread TCP data can discard the HTTP error.
            string size;
            int length = 0;
            if (headers.TryGetValue("Content-Length", out size) &&
                (!int.TryParse(size, out length) || length < 0 || length > 65536))
                throw new InvalidDataException();
            byte[] bytes = new BinaryReader(input, Shared.Utf8, true).ReadBytes(length);
            if (bytes.Length != length) throw new InvalidDataException();
            string host, origin, site;
            if (!headers.TryGetValue("Host", out host) || host != authority ||
                headers.TryGetValue("Origin", out origin) && origin != "http://" + authority ||
                headers.TryGetValue("Sec-Fetch-Site", out site) && site != "same-origin" && site != "none")
            { Error(output, 403, "仅允许从本机房间看板访问。"); return; }
            string path = parts[1];
            if (parts[0] == "GET")
            {
                if (assets.ContainsKey(path))
                {
                    string type = path == "/" ? "text/html" : path == "/board.js" ? "text/javascript" :
                        path == "/board.css" ? "text/css" : "image/png";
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
            if (parts[0] == "POST" && path == "/api")
            {
                string token, type;
                if (!headers.TryGetValue("X-Room-Session", out token) || token != session ||
                    !headers.TryGetValue("Origin", out origin) || origin != "http://" + authority)
                { Error(output, 403, "房间已重启或看板已变更，请从管理器重新打开。"); return; }
                if (length == 0 || !headers.TryGetValue("Content-Type", out type) || type.Split(';')[0].Trim() != "application/json")
                    throw new InvalidDataException();
                Map request = Map.Parse(new UTF8Encoding(false, true).GetString(bytes));
                if (!Allowed.Contains(request.Text("op"))) { Error(output, 403, "看板不支持此操作。"); return; }
                var result = store.Execute(request, true);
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

        static void Send(Stream output, int code, string type, byte[] data)
        {
            byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 " + code + (code == 200 ? " OK" : " Error") +
                "\r\nContent-Type: " + type + (type == "image/png" ? "" : "; charset=utf-8") +
                "\r\nContent-Length: " + data.Length + "\r\nConnection: close\r\nCache-Control: no-store" +
                "\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nCross-Origin-Resource-Policy: same-origin" +
                "\r\nContent-Security-Policy: default-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'none'\r\n\r\n");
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
