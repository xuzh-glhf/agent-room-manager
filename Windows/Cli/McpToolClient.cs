using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace AgentRoom
{
    // Existing conversations may keep the tool catalog from when they opened.
    // This small stdio MCP host is a fallback for those sessions. It never
    // touches the room database or IPC. The same server checks every call.
    internal static class McpToolClient
    {
        public static Map Run(Arguments args)
        {
            string role = AdminMcp.Role(args.Get("admin"));
            string tool = args.Word(1);
            var input = new Map { { "ticket", args.Word(2) } };
            if (tool == "inbox") args.Require(3);
            else if (role == "codex" && tool == "route")
            {
                args.Require(5);
                input["route"] = args.Word(3);
                input["reply"] = args.Word(4);
                if (args.Has("actions"))
                    input["actions"] = Shared.Serializer().DeserializeObject(args.Get("actions"));
            }
            else if (role == "antigravity" && tool == "receipt")
            {
                args.Require(args.Count == 5 ? 5 : 4);
                input["decision"] = args.Word(3);
                if (args.Count == 5) input["reply"] = args.Word(4);
            }
            else throw new ArgumentException("此管理角色不支持该 MCP 工具。");
            return Call(null, role, args.Has("team"), tool, input);
        }

        // Room-owned transport. Only the local process supplies the ticket.
        // The model supplies a decision, never a command line or a room path.
        public static Map Call(Room room, string role, bool team, string tool, Map input)
        {
            string name = "room_admin_" + tool;
            var start = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "room.exe"),
                "mcp --admin " + AdminMcp.Role(role) + (team ? " --team" : "")) {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Shared.Utf8, StandardErrorEncoding = Shared.Utf8 };
            if (room != null) start.EnvironmentVariables["ROOM_HOME"] = room.Home;
            using (var child = Process.Start(start))
            {
                try
                {
                    child.BeginErrorReadLine();
                    var initialized = Request(child, 1, "initialize", new { protocolVersion = "2025-06-18",
                        clientInfo = new { name = "agent-room-stdio-client", version = Shared.Version }, capabilities = new {} });
                    if (initialized.Text("protocolVersion") != "2025-06-18" || !initialized.Child("capabilities").ContainsKey("tools"))
                        throw new InvalidOperationException("MCP 工具协商失败。");
                    Send(child, new { jsonrpc = "2.0", method = "notifications/initialized", @params = new {} });
                    if (!Request(child, 2, "tools/list", new {}).Rows("tools").Any(t => t.Text("name") == name))
                        throw new InvalidOperationException("管理端没有所需的 MCP 工具。");
                    var result = Request(child, 3, "tools/call", new { name, arguments = input });
                    var first = result.Rows("content").FirstOrDefault(m => m.Text("type") == "text");
                    if (first == null) throw new IOException("缺少 MCP 工具结果。");
                    if (result.Flag("isError")) throw new InvalidOperationException(first.Text("text"));
                    var data = Map.Parse(first.Text("text"));
                    data["mcp_tool"] = name;
                    return data;
                }
                finally
                {
                    try { child.StandardInput.Close(); if (!child.WaitForExit(1800)) child.Kill(); }
                    catch (InvalidOperationException) {}
                }
            }
        }

        static void Send(Process child, object message)
        {
            byte[] bytes = Shared.Utf8.GetBytes(Shared.Json(message) + "\n");
            Stream stream = child.StandardInput.BaseStream;
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        static Map Request(Process child, int id, string method, object payload)
        {
            Send(child, new { jsonrpc = "2.0", id, method, @params = payload });
            var line = child.StandardOutput.ReadLineAsync();
            if (!line.Wait(12000) || line.Result == null) throw new TimeoutException("MCP 管理端未响应。");
            var message = Map.Parse(line.Result);
            if (message.Number("id") != id || !message.ContainsKey("result"))
                throw new InvalidOperationException("MCP 请求失败，请检查参数和管理端版本。");
            return message.Child("result");
        }
    }
}
