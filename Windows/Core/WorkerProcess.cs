using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentRoom
{
    // A background room must not keep its parent CLI/MCP client's pipes open.
    // CreateProcessW with bInheritHandles=false also isolates concurrent launches.
    internal static class WorkerProcess
    {
        [StructLayout(LayoutKind.Sequential)]
        struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
            public short ShowWindow, ReservedSize;
            public IntPtr ReservedData, Input, Output, Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        static extern bool CreateProcessW(string app, StringBuilder command, IntPtr processAttributes,
            IntPtr threadAttributes, bool inheritHandles, uint flags, byte[] environment, string directory,
            ref StartupInfo startup, out ProcessInfo result);

        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

        public static System.Threading.WaitHandle Start(Room room, int port, string chat)
        {
            string cli = Paths.Cli;
            var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in new[] { "SystemRoot", "windir", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA",
                "APPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "SystemDrive", "OS", "ComSpec" })
            {
                string value = Environment.GetEnvironmentVariable(key);
                if (value != null) env[key] = value;
            }
            env["ROOM_MANAGER_DEFAULT_HOME"] = Paths.Main;
            env["ROOM_MANAGER_ROOMS_ROOT"] = Paths.Root;
            env["ROOM_MANAGER_REGISTRY"] = Paths.Registry;
            env["ROOM_MANAGER_CLI"] = cli;
            env["ROOM_HOME"] = room.Home;
            env["ROOM_PORT"] = Paths.CheckPort(port).ToString();
            env["ROOM_CHAT_SRC"] = chat ?? "";
            env["ROOM_INSTANCE_ID"] = room.id;
            var block = Encoding.Unicode.GetBytes(string.Join("\0", env.Select(e => e.Key + "=" + e.Value)) + "\0\0");
            var startup = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)) };
            var command = new StringBuilder("\"" + cli + "\" __serve");
            const uint NoWindow = 0x08000000, UnicodeEnvironment = 0x400;
            ProcessInfo result;
            if (!CreateProcessW(cli, command, IntPtr.Zero, IntPtr.Zero, false, NoWindow | UnicodeEnvironment,
                block, Path.GetDirectoryName(cli), ref startup, out result))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(result.Thread);
            return new ProcessWaitHandle(result.Process);
        }

        sealed class ProcessWaitHandle : System.Threading.WaitHandle
        {
            public ProcessWaitHandle(IntPtr handle) { SafeWaitHandle = new SafeWaitHandle(handle, true); }
        }
    }
}
