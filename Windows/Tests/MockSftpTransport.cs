using System;
using System.IO;
using System.Threading;

namespace AgentRoom
{
    // Compiled only into test-bridge. No network or SSH client.
    internal static class SftpTransport
    {
        public static void KnownKey(SftpRoute route)
        {
            if (route.Address != "192.0.2.1" || route.Fingerprint != "SHA256:" + new string('A', 43))
                throw new InvalidOperationException("主机指纹不一致。");
        }

        public static void Download(SftpRoute route, SftpRoute.Request file, string staging, Func<bool> valid)
        {
            KnownKey(route);
            if (!file.Folder.StartsWith("/shared/")) throw new InvalidOperationException("文件不在夹具范围。");
            string gate = Path.Combine(route.Primary, "hold.flag");
            while (File.Exists(gate))
            {
                if (!valid()) throw new InvalidOperationException("取消");
                Thread.Sleep(50);
            }
            File.WriteAllBytes(Path.Combine(staging, "received.part"), Shared.Utf8.GetBytes("fixture"));
        }
    }
}
