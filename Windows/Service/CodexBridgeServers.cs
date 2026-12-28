using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class CodexBridge
    {
        // Legacy rooms pin a static thread list. Machine pairings are opt-in,
        // protected for the current Windows user and independent of room data.
        const string Prefix = "desktop:bridge:";
        readonly Dictionary<string, Peer> machines = new Dictionary<string, Peer>();
        static readonly Regex AutomaticKey = new Regex(
            @"\Adesktop:bridge:([A-F0-9]{64}):([a-f0-9]{64})(?::([a-f0-9-]{36}))?\z");

        static HashSet<string> InvalidThreads(Map data, string[] mismatched)
        {
            object invalid;
            var ids = new HashSet<string>(mismatched, StringComparer.OrdinalIgnoreCase);
            if (data.TryGetValue("invalid", out invalid) && invalid is System.Collections.IList)
                ids.UnionWith(((System.Collections.IList)invalid).OfType<string>());
            return ids;
        }

        static X509Certificate2 Certificate(string thumbprint)
        {
            using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
            {
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                var certificate = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false)
                    .Cast<X509Certificate2>().Single();
                if (!certificate.HasPrivateKey || !ValidDate(certificate)) throw new InvalidDataException();
                return certificate;
            }
        }

        static Peer ReadPeer(Map item, X509Certificate2 certificate)
        {
            var peer = new Peer { Pin = item.Text("sha256").ToUpperInvariant(), Certificate = certificate };
            if (peer.Pin.Length != 64 || peer.Pin.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException();
            IPAddress address;
            int port = item.Number("port");
            if (!IPAddress.TryParse(item.Text("address"), out address) || !PrivateAddress(address) ||
                port < 1024 || port > 65535) throw new InvalidDataException();
            peer.Endpoint = new IPEndPoint(address, port);
            peer.Key = Shared.Digest(peer.Pin);
            return peer;
        }

        void LoadPeers(Room room)
        {
            string path = room.FileAt("codex-bridge.json");
            if (File.Exists(path))
            {
                Paths.NoLinks(path);
                var config = Map.Parse(Shared.Read(path, 128 * 1024));
                if (config.Number("version") != 1 || config.Text("room_id") != room.id)
                    throw new InvalidDataException();
                var certificate = Certificate(config.Text("certificate"));
                foreach (var item in config.Rows("workers"))
                {
                    var peer = ReadPeer(item, certificate);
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
            }
            string folder = Path.Combine(Path.GetDirectoryName(Paths.Registry), "connections", "codex-servers");
            if (!Directory.Exists(folder)) return;
            Paths.NoLinks(folder);
            var purpose = Shared.Utf8.GetBytes("AgentRoom.CodexServer.v1");
            foreach (string file in Directory.EnumerateFiles(folder, "*.dat"))
            {
                Paths.NoLinks(file);
                var bytes = Convert.FromBase64String(Shared.Read(file, 16384));
                var item = Map.Parse(Shared.Utf8.GetString(ProtectedData.Unprotect(bytes, purpose, DataProtectionScope.CurrentUser)));
                string server = item.Text("server"), hostId = item.Text("hostId");
                if (item.Number("version") != 1 || !Regex.IsMatch(server, @"\A[a-f0-9]{32}\z") ||
                    (hostId != "" && !CodexRemoteIndex.IsControlHost(hostId)) ||
                    !Paths.Same(Path.GetFileNameWithoutExtension(file), item.Text("sha256")) || machines.Count >= 32)
                    throw new InvalidDataException();
                var shared = ReadPeer(item, Certificate(item.Text("certificate")));
                Peer peer;
                if (peers.TryGetValue(shared.Pin, out peer))
                {
                    if (server != roomId || peer.Certificate.Thumbprint != shared.Certificate.Thumbprint)
                        throw new InvalidDataException();
                    peer.Endpoint = shared.Endpoint;
                }
                else
                {
                    peer = shared;
                    peers.Add(peer.Pin, peer);
                }
                if (hostId != "" && machines.Values.Any(p => p.HostId == hostId)) throw new InvalidDataException();
                peer.Server = server;
                peer.HostId = hostId;
                peer.Label = CodexRemoteIndex.Clean(item.Text("name"), 100);
                machines.Add(peer.Key, peer);
            }
        }

        public static bool Automatic(string workspace)
        {
            // Never fall back to Desktop, even when a pairing is removed.
            return workspace != null && workspace.StartsWith(Prefix, StringComparison.Ordinal);
        }

        Peer Find(string workspace, string thread)
        {
            Peer peer;
            if (!Automatic(workspace)) return routes.TryGetValue(thread, out peer) ? peer : null;
            var match = AutomaticKey.Match(workspace);
            return match.Success && machines.TryGetValue(match.Groups[1].Value, out peer) ? peer : null;
        }

        public static string Enrollment(string workspace)
        {
            if (!Automatic(workspace)) return "";
            var match = AutomaticKey.Match(workspace);
            Guid id;
            if (!Guid.TryParseExact(match.Groups[3].Value, "D", out id) || id == Guid.Empty)
                throw new InvalidOperationException("缺少原邀请的远程登记号。");
            return id.ToString();
        }

        public string Machine(string workspace, string thread)
        {
            var peer = Find(workspace, thread);
            return peer == null ? "" : peer.Key;
        }

        public string MachineLabel(string workspace, string thread)
        {
            var peer = Find(workspace, thread);
            return peer == null || peer.Server == null ? "" : ServerName(peer);
        }

        public List<Map> Servers()
        {
            return machines.Values.Select(p => new Map {
                { "name", ServerName(p) }, { "status", p.Started == 0 ? "idle" : p.Status },
                { "version", p.Version }, { "automatic", p.CanEnroll && Volatile.Read(ref p.Live) != null }
            }).ToList();
        }

        // A display name can change, and two servers may have the same name.
        // Keep the account's paired identity on the service side.
        public IEnumerable<KeyValuePair<string, string>> WorkspaceMachines()
        {
            foreach (var peer in machines.Values)
                yield return new KeyValuePair<string, string>(peer.Key, ServerName(peer));
        }

        public static string Stamp(string workspace)
        {
            return AutomaticKey.Match(workspace).Groups[2].Value;
        }

        // Only called on an authorized, service-owned catalog selection. An
        // accepted membership persists this route in the existing room DB.
        public string NewInvitation(Map selected)
        {
            string key = selected.Text("workspace");
            var peer = Find(key, "");
            if (peer == null || !selected.Flag("bridge") || !selected.Flag("control") ||
                AutomaticKey.Match(key).Groups[3].Success || !CodexRemoteIndex.ValidId(selected.Text("project_id")))
                throw new InvalidOperationException("请从最新的监听器目录选择目标。");
            if (stopped || Error != null || Volatile.Read(ref peer.Live) == null || !peer.CanEnroll)
                throw new InvalidOperationException("所选服务器的监听器未就绪，请刷新列表。");
            return key + ":" + Guid.NewGuid().ToString("D");
        }
    }
}
