using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace AgentRoom
{
    // Windows connects only to paired private addresses. The worker always
    // initiates mutual TLS on the established stream. Neither the web board
    // nor a general-purpose Codex RPC interface is exposed on the network.
    internal sealed class CodexBridge : IDisposable
    {
        sealed class Peer
        {
            public string Pin;
            public IPEndPoint Endpoint;
            public volatile string Status = "connecting";
            public volatile string Version = "";
            public readonly Dictionary<string, string> Projects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Connection Live;
        }

        sealed class Connection : IDisposable
        {
            public readonly TcpClient Socket;
            readonly SslStream stream;
            public Connection(TcpClient client, SslStream tls) { Socket = client; stream = tls; }

            byte[] Read(int n)
            {
                if (n < 1 || n > 2 * 1024 * 1024) throw new InvalidDataException();
                var buffer = new byte[n];
                for (int pos = 0; pos < n; )
                {
                    int got = stream.Read(buffer, pos, n - pos);
                    if (got == 0) throw new EndOfStreamException();
                    pos += got;
                }
                return buffer;
            }

            // The caller holds the connection lock for exactly one exchange.
            public Map Call(Map req)
            {
                string nonce = Guid.NewGuid().ToString("N");
                req["nonce"] = nonce;
                byte[] body = Shared.Utf8.GetBytes(Shared.Json(req));
                if (body.Length > 2 * 1024 * 1024)
                    throw new InvalidOperationException("远程请求过大，请缩短本次消息。");
                byte[] prefix = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(body.Length));
                stream.Write(prefix, 0, prefix.Length);
                stream.Write(body, 0, body.Length);
                stream.Flush();
                int len = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(Read(4), 0));
                Map reply;
                try { reply = Map.Parse(new System.Text.UTF8Encoding(false, true).GetString(Read(len))); }
                catch (Exception) { throw new InvalidDataException(); }
                if (reply.Text("nonce") != nonce || reply.Text("state") == "")
                    throw new InvalidDataException();
                return reply;
            }

            public void Dispose() { Socket.Close(); }
        }

        readonly Dictionary<string, Peer> routes = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Peer> peers = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly string roomId;
        readonly Action changed;
        volatile bool stopped;
        X509Certificate2 certificate;
        public string Error { get; private set; }

        public CodexBridge(Room room, Action change)
        {
            changed = change;
            roomId = room.id;
            string path = room.FileAt("codex-bridge.json");
            if (!File.Exists(path)) return;
            try
            {
                Paths.NoLinks(path);
                var config = Map.Parse(Shared.Read(path, 128 * 1024));
                if (config.Number("version") != 1 || config.Text("room_id") != room.id)
                    throw new InvalidDataException();
                foreach (var item in config.Rows("workers"))
                {
                    var peer = new Peer { Pin = item.Text("sha256").ToUpperInvariant() };
                    if (peer.Pin.Length != 64 || peer.Pin.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException();
                    IPAddress address;
                    int port = item.Number("port");
                    if (!IPAddress.TryParse(item.Text("address"), out address) || !PrivateAddress(address) ||
                        port < 1024 || port > 65535) throw new InvalidDataException();
                    peer.Endpoint = new IPEndPoint(address, port);
                    foreach (var row in item.Rows("threads"))
                    {
                        string id = Guid.ParseExact(row.Text("id"), "D").ToString();
                        if (id == Guid.Empty.ToString() || !CodexRemoteIndex.ValidId(row.Text("project")))
                            throw new InvalidDataException();
                        peer.Projects.Add(id, row.Text("project"));
                        routes.Add(id, peer);
                    }
                    if (peer.Projects.Count == 0) throw new InvalidDataException();
                    peers.Add(peer.Pin, peer);
                }
                if (peers.Count == 0 || peers.Count > 16) throw new InvalidDataException();
                using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
                {
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    certificate = store.Certificates.Find(X509FindType.FindByThumbprint, config.Text("certificate"), false)
                        .Cast<X509Certificate2>().Single();
                }
                if (!certificate.HasPrivateKey || !ValidDate(certificate)) throw new InvalidDataException();
                foreach (var peer in peers.Values)
                    new Thread(() => Connect(peer)) { IsBackground = true, Name = "Agent Room Codex bridge" }.Start();
            }
            catch (Exception)
            {
                Error = "远程监听器配置或证书无效，请重新核对本房间的配对。";
            }
        }

        static bool PrivateAddress(IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            return b.Length == 4 && (IPAddress.IsLoopback(address) || b[0] == 10 ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) ||
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127));
        }

        static bool ValidDate(X509Certificate2 cert)
        {
            return cert.NotBefore <= DateTime.Now && cert.NotAfter > DateTime.Now;
        }

        static string Pin(X509Certificate cert)
        {
            using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(cert.GetRawCertData())).Replace("-", "");
        }

        void SetStatus(Peer peer, string state)
        {
            if (peer.Status == state) return;
            peer.Status = state;
            changed();
        }

        void Connect(Peer peer)
        {
            int seconds = 1;
            while (!stopped)
            {
                using (var client = new TcpClient(AddressFamily.InterNetwork))
                {
                    try
                    {
                        var attempt = client.BeginConnect(peer.Endpoint.Address, peer.Endpoint.Port, null, null);
                        using (var handle = attempt.AsyncWaitHandle)
                        {
                            if (WaitHandle.WaitAny(new WaitHandle[] { stop, handle }, 8000) != 1)
                                throw new TimeoutException();
                            client.EndConnect(attempt);
                        }
                        long start = Shared.Now;
                        Serve(peer, client);
                        if (Shared.Now - start > 30000) seconds = 1;
                    }
                    catch (Exception) { if (!stopped) SetStatus(peer, "unreachable"); }
                }
                if (stop.WaitOne(seconds * 1000)) break;
                seconds = Math.Min(15, seconds * 2);
            }
        }

        void Serve(Peer peer, TcpClient client)
        {
            Connection conn = null;
            string status = "tls";
            try
            {
                client.NoDelay = true;
                client.SendTimeout = client.ReceiveTimeout = 10000;
                using (var tls = new SslStream(client.GetStream(), false, (sender, cert, chain, errors) => {
                    if (cert == null || peer.Pin != Pin(cert)) return false;
                    using (var remote = new X509Certificate2(cert)) return ValidDate(remote);
                }))
                {
                    // Exact pins on both ends. No global certificate overrides.
                    tls.AuthenticateAsServer(certificate, true, SslProtocols.Tls12, false);
                    if (!tls.IsMutuallyAuthenticated || tls.RemoteCertificate == null ||
                        Pin(tls.RemoteCertificate) != peer.Pin) return;
                    client.SendTimeout = client.ReceiveTimeout = 35000;
                    status = "binding";
                    conn = new Connection(client, tls);
                    var hello = conn.Call(new Map { { "op", "hello" }, { "version", 1 }, { "room", roomId } });
                    if (hello.Text("state") == "daemon")
                    {
                        switch (hello.Text("stage"))
                        {
                            case "socket": status = "socket"; break;
                            case "upgrade": status = "upgrade"; break;
                            case "initialize": status = "initialize"; break;
                            case "thread/read": status = "thread"; break;
                            default: status = "daemon"; break;
                        }
                        return;
                    }
                    if (hello.Text("state") != "ready" || hello.Number("version") != 1 ||
                        hello.Text("room") != roomId || !peer.Projects.OrderBy(p => p.Key)
                            .SequenceEqual(hello.Child("threads").OrderBy(p => p.Key)
                                .Select(p => new KeyValuePair<string, string>(p.Key, p.Value as string)))) return;
                    if (stopped) return;
                    status = "unreachable";
                    Version worker;
                    peer.Version = System.Version.TryParse(hello.Text("worker"), out worker) ? worker.ToString() : "";
                    Interlocked.Exchange(ref peer.Live, conn);
                    SetStatus(peer, "online");
                    while (!stop.WaitOne(8000) && Volatile.Read(ref peer.Live) == conn)
                    {
                        lock (conn) if (conn.Call(new Map { { "op", "ping" } }).Text("state") != "ready") break;
                    }
                }
            }
            catch (Exception) { } // A dropped client reconnects. Never log request contents.
            finally
            {
                client.Close();
                Interlocked.CompareExchange(ref peer.Live, null, conn);
                if (!stopped) SetStatus(peer, status);
            }
        }

        public bool Paired(string thread) { return routes.ContainsKey(thread); }
        public string Status(string thread) { return Paired(thread) ? routes[thread].Status : ""; }
        public string WorkerVersion(string thread) { return Online(thread) ? routes[thread].Version : ""; }
        public bool Online(string thread)
        {
            Peer peer;
            return !stopped && Error == null && routes.TryGetValue(thread, out peer) && Volatile.Read(ref peer.Live) != null;
        }

        // Set dispatched before the first byte of a send. If its acknowledgement
        // is lost, only poll the original request ID, even across reconnections.
        public Map Exchange(Map req, Func<bool> current, ref bool dispatched)
        {
            if (Error != null) throw new InvalidOperationException(Error);
            Peer peer;
            string thread = req.Text("thread");
            if (!routes.TryGetValue(thread, out peer) || req.Text("project") != peer.Projects[thread])
                throw new InvalidOperationException("该会话未与原项目的远程监听器配对。");
            var conn = Volatile.Read(ref peer.Live);
            if (conn == null || stopped) return null;
            lock (conn)
            {
                if (stopped || conn != Volatile.Read(ref peer.Live) || !current()) return null;
                if (req.Text("op") == "send")
                {
                    if (dispatched) throw new InvalidOperationException("同一派发请求不能重复发送。");
                    dispatched = true;
                }
                try { return conn.Call(req); }
                catch (Exception e)
                {
                    if (e is InvalidOperationException && !(e is ObjectDisposedException)) throw;
                    conn.Dispose();
                    if (Interlocked.CompareExchange(ref peer.Live, null, conn) == conn) changed();
                    return null;
                }
            }
        }

        public void Dispose()
        {
            stopped = true;
            stop.Set();
            foreach (var peer in peers.Values)
            {
                var conn = Interlocked.Exchange(ref peer.Live, null);
                if (conn != null) conn.Dispose();
            }
        }
    }
}
