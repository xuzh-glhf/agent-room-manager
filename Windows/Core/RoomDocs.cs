using System;
using System.Collections.Generic;
using System.IO;

namespace AgentRoom
{
    internal static class RoomDocs
    {
        public static string Quote(string value) { return "'" + value.Replace("'", "''") + "'"; }

        public static string ServerName(Room room)
        {
            string name = room.name.Replace('.', '_');
            if (name != room.name) name += "-" + Shared.Digest(room.name).Substring(0, 6).ToLowerInvariant();
            return "room-" + name;
        }

        public static string Mcp(Room room, string agent, bool antigravity = false)
        {
            return "{\n  \"mcpServers\": {\n    " + Shared.Json(ServerName(room)) + ": {\n      \"command\": " +
                Shared.Json(Paths.Cli) + ",\n      \"args\": [\"mcp\", \"--as\", " + Shared.Json(agent) +
                "]," + (antigravity ? "\n      \"timeoutSeconds\": 620," : "") +
                "\n      \"env\": {\n        \"ROOM_HOME\": " + Shared.Json(room.Home) +
                ",\n        \"ROOM_PORT\": \"" + room.port + "\"\n      }\n    }\n  }\n}";
        }

        public static string Codex(Room room, string agent)
        {
            // JSON string escaping is also valid in TOML basic strings. Keep
            // Windows separators and special characters intact in both formats.
            return "[mcp_servers." + ServerName(room) + "]\ncommand = " + Shared.Json(Paths.Cli) +
                "\nargs = [\"mcp\", \"--as\", " + Shared.Json(agent) + "]\n" +
                "env = { ROOM_HOME = " + Shared.Json(room.Home) + ", ROOM_PORT = \"" + room.port + "\" }\n" +
                "tool_timeout_sec = 620";
        }

        public static string Administrator(Room room, string role, bool team)
        {
            const string server = "agent-room-admin";
            var args = team ? new[] { "mcp", "--admin", role, "--team" } : new[] { "mcp", "--admin", role };
            if (role == "codex")
                return "[mcp_servers." + server + "]\ncommand = " + Shared.Json(Paths.Cli) +
                    "\nargs = " + Shared.Json(args) + (team ? "" : "\nenv = { ROOM_HOME = " + Shared.Json(room.Home) + " }") +
                    "\ntool_timeout_sec = 30";
            return Shared.Json(new { mcpServers = new Map { { server, new {
                command = Paths.Cli, args, timeoutSeconds = 30, env = team ? new Map() : new Map { { "ROOM_HOME", room.Home } }
            } } } });
        }

        public static string Join(Room room, string agent)
        {
            return "Set-Location -LiteralPath " + Quote(room.Home) + "\r\n" +
                ".\\room.cmd post --as " + agent + " \"大家好，我是 " + agent + "，已加入。\"";
        }

        static string Launcher(string cli)
        {
            // Switch only while reading this UTF-8 file. A quoted path may contain spaces and %.
            return "@echo off\r\nsetlocal DisableDelayedExpansion\r\n" +
                "for /f \"tokens=2 delims=:\" %%p in ('chcp') do set \"_room_cp=%%p\"\r\n" +
                "chcp 65001 >nul\r\nset \"ROOM_HOME=%~dp0.\"\r\nset \"ROOM_PORT=\"\r\nset \"ROOM_CHAT_SRC=\"\r\n" +
                "\"" + cli.Replace("%", "%%") + "\" %*\r\nset \"_room_rc=%errorlevel%\"\r\n" +
                "if defined _room_cp chcp %_room_cp% >nul\r\nexit /b %_room_rc%\r\n";
        }

        public static string Guide(Room room)
        {
            return Shared.Resource("Guide.md")
                .Replace("{{name}}", room.name).Replace("{{port}}", room.port.ToString())
                .Replace("{{server}}", ServerName(room))
                .Replace("{{first}}", MemberId.Codex).Replace("{{second}}", MemberId.Antigravity)
                .Replace("{{home}}", room.Home).Replace("{{join}}", Join(room, MemberId.Codex))
                .Replace("{{antigravity}}", Mcp(room, MemberId.Antigravity, true)).Replace("{{codex}}", Codex(room, MemberId.Codex));
        }

        public static void Backfill(Room room)
        {
            if (!room.Ready || room.Main) return;
            if (File.Exists(room.FileAt("room.cmd")) &&
                (File.Exists(room.FileAt("README.md")) || File.Exists(room.FileAt("使用说明.md")))) return;
            using (new Gate(room.Home))
            {
                Room current = Catalog.Load(room.Home);
                if (current.id == room.id) Ensure(current);
            }
        }

        internal static void Ensure(Room room, List<string> written = null)
        {
            room.RequireValid();
            string readme = room.FileAt("README.md"), launcher = room.FileAt("room.cmd");
            Paths.NoLinks(readme);
            Paths.NoLinks(launcher);
            if (!File.Exists(readme) && !File.Exists(room.FileAt("使用说明.md")))
            {
                Shared.Write(readme, Guide(room), false);
                if (written != null) written.Add(readme);
            }
            if (!File.Exists(launcher))
            {
                Shared.Write(launcher, Launcher(Paths.Cli), false);
                if (written != null) written.Add(launcher);
                if (!Paths.Same(room.launcher, Paths.Cli))
                {
                    room.launcher = Paths.Cli;
                    Shared.Write(room.FileAt(Catalog.MetaFile), Shared.Json(room));
                }
            }
            else if (!Paths.Same(room.launcher, Paths.Cli) && !string.IsNullOrEmpty(room.launcher)
                && Shared.Read(launcher) == Launcher(room.launcher))
            {
                // Repair only our own unedited launcher after moving the portable app.
                Shared.Write(launcher, Launcher(Paths.Cli));
                room.launcher = Paths.Cli;
                Shared.Write(room.FileAt(Catalog.MetaFile), Shared.Json(room));
            }
        }

        public static string ReadGuide(Room room)
        {
            foreach (var name in new[] { "README.md", "使用说明.md" })
            {
                string path = room.FileAt(name);
                if (!File.Exists(path)) continue;
                Paths.NoLinks(path);
                return Shared.Read(path);
            }
            return Guide(room);
        }
    }
}
