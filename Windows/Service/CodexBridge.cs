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
    internal sealed partial class CodexBridge : IDisposable
    {
        sealed class Peer
        {
            public string Pin;
            public X509Certificate2 Certificate;
            public string Server, HostId, Label, Key;
            public volatile string Host = "";
            public volatile bool CanEnroll;
            public int Started;
            public volatile HashSet<string> Invalid = new HashSet<string>();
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
        public string Error { get; private set; }

        public CodexBridge(Room room, Action change, IEnumerable<string> workspaces)
        {
            changed = change;
            roomId = room.id;
            try
            {
                LoadPeers(room);
                // New rooms connect lazily on an authorized catalog request.
                // Accepted channels reconnect without first opening a picker.
                foreach (var peer in peers.Values.Where(p => p.Projects.Count > 0)) Start(peer);
                foreach (string key in workspaces.Where(Automatic))
                {
                    var peer = Find(key, "");
                    if (peer != null) Start(peer);
                }
            }
            catch (Exception)
            {
                Error = "远程监听器配置或证书无效，请重新核对本房间的配对。";
            }
        }

        void Start(Peer peer)
        {
            if (stopped || Interlocked.Exchange(ref peer.Started, 1) != 0) return;
            new Thread(() => Connect(peer)) { IsBackground = true, Name = "Agent Room Codex bridge" }.Start();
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
                    tls.AuthenticateAsServer(peer.Certificate, true, SslProtocols.Tls12, false);
                    if (!tls.IsMutuallyAuthenticated || tls.RemoteCertificate == null ||
                        Pin(tls.RemoteCertificate) != peer.Pin) return;
                    client.SendTimeout = client.ReceiveTimeout = 35000;
                    status = "binding";
                    conn = new Connection(client, tls);
                    var greet = new Map { { "op", "hello" }, { "version", 1 }, { "room", roomId } };
                    if (peer.Server != null)
                    {
                        greet["server"] = peer.Server;
                        greet["enroll"] = 1;
                    }
                    var hello = conn.Call(greet);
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
                    if (hello.Text("state") != "ready" || hello.Number("version") != 1 || hello.Text("room") != roomId) return;
                    bool automatic = peer.Server != null && hello.Number("enroll") == 1 && hello.Text("server") == peer.Server;
                    var fixedThreads = hello.Child("threads");
                    if (!automatic && (fixedThreads.Count != peer.Projects.Count ||
                        peer.Projects.Any(p => fixedThreads.Text(p.Key) != p.Value))) return;
                    if (stopped) return;
                    peer.CanEnroll = automatic;
                    if (peer.Projects.Count == 0 && !peer.CanEnroll) { status = "enrollment"; return; }
                    peer.Host = CodexRemoteIndex.Clean(hello.Text("host"), 100);
                    var mismatched = peer.Projects.Where(p => fixedThreads.Text(p.Key) != p.Value).Select(p => p.Key).ToArray();
                    peer.Invalid = InvalidThreads(hello, mismatched);
                    status = "unreachable";
                    Version worker;
                    peer.Version = System.Version.TryParse(hello.Text("worker"), out worker) ? worker.ToString() : "";
                    Interlocked.Exchange(ref peer.Live, conn);
                    SetStatus(peer, "online");
                    while (!stop.WaitOne(8000) && Volatile.Read(ref peer.Live) == conn)
                    {
                        Map pong;
                        lock (conn) pong = conn.Call(new Map { { "op", "ping" } });
                        if (pong.Text("state") != "ready") break;
                        if (pong.ContainsKey("invalid")) { peer.Invalid = InvalidThreads(pong, mismatched); changed(); }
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

        public bool Paired(string workspace, string thread)
        {
            return Automatic(workspace) || routes.ContainsKey(thread);
        }

        public string Status(string workspace, string thread)
        {
            var peer = Find(workspace, thread);
            if (peer == null) return Automatic(workspace) ? "unregistered" : "";
            if (Volatile.Read(ref peer.Live) != null)
            {
                if (Automatic(workspace)) return peer.CanEnroll ? "online" : "enrollment";
                return peer.Invalid.Contains(thread) ? "binding" : "online";
            }
            return peer.Status == "online" ? "connecting" : peer.Status;
        }

        public string WorkerVersion(string workspace, string thread)
        {
            var peer = Find(workspace, thread);
            return peer != null && Volatile.Read(ref peer.Live) != null ? peer.Version : "";
        }

        public bool Online(string workspace, string thread)
        {
            return !stopped && Error == null && Status(workspace, thread) == "online";
        }

        // Set dispatched before the first byte of a send. If its acknowledgement
        // is lost, only poll the original request ID, even across reconnections.
        public Map Exchange(string workspace, Map req, Func<bool> current, ref bool dispatched)
        {
            if (Error != null) throw new InvalidOperationException(Error);
            string thread = req.Text("thread");
            var peer = Find(workspace, thread);
            if (peer == null || (!Automatic(workspace) && req.Text("project") != peer.Projects[thread]))
                throw new InvalidOperationException("该会话未与原项目的远程监听器配对。");
            if (Automatic(workspace) && req.Text("enrollment") != Enrollment(workspace))
                throw new InvalidOperationException("远程登记与原邀请不一致。");
            Start(peer);
            var conn = Volatile.Read(ref peer.Live);
            if (conn == null || stopped) return null;
            lock (conn)
            {
                if (stopped || conn != Volatile.Read(ref peer.Live) || !current()) return null;
                if (Automatic(workspace) ? !peer.CanEnroll : peer.Invalid.Contains(thread)) return null;
                if (req.Text("op") == "send" || req.Text("op") == "invite")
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
