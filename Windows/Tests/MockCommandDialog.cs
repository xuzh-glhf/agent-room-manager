using System;
using System.IO;
using System.Threading;

namespace AgentRoom
{
    // Test-only stand-in for the local user. No program is launched.
    internal static class NativeCommandDialog
    {
        public static bool Confirm(string title, string directory, string command, Func<bool> expired)
        {
            if (command != "sftp.exe -h" || Path.GetFileName(directory) != "另一个项目") return false;
            string choice = Path.Combine(directory, "test-decision.txt");
            File.WriteAllText(Path.Combine(directory, "dialog-open.flag"), title);
            for (int i = 0; i < 100 && !expired(); i++)
            {
                if (File.Exists(choice)) return File.ReadAllText(choice) == "yes" && !expired();
                Thread.Sleep(100);
            }
            return false;
        }
    }
}
