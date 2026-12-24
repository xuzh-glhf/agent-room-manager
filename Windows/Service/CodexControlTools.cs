using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class CodexConnection
    {
        // Only use direct MCP when the bound local admin actually advertises
        // all three tools. The standalone CLI often lacks desktop registration.
        // Discovery is the only point at which transports can be switched.
        public bool HasDesktopTransport()
        {
            if (workspace.Remote) return false;
            Map status;
            try
            {
                status = Request("mcpServerStatus/list", new { threadId = link.thread, serverName = "codex_app" });
            }
            catch (InvalidOperationException) { return false; }
            catch (TimeoutException) { return false; }
            var servers = status.Rows("data").Where(s => s.Text("name") == "codex_app").ToArray();
            if (servers.Length != 1) return false;
            var tools = servers[0].Child("tools");
            return tools.ContainsKey("list_threads") && tools.ContainsKey("read_thread") &&
                tools.ContainsKey("send_message_to_thread");
        }

        Map DesktopCall(string tool, object args)
        {
            if (workspace.Remote || (tool != "list_projects" && tool != "list_threads" &&
                tool != "send_message_to_thread" && tool != "read_thread"))
                throw new InvalidOperationException("此连接无法使用所需的 Codex 桌面工具。");
            return Request("mcpServer/tool/call", new { threadId = link.thread, server = "codex_app",
                tool = tool, arguments = args });
        }

        internal static bool DesktopEvent(Map item, string tool)
        {
            return Paths.Same(item.Text("type"), "mcpToolCall") && item.Text("server") == "codex_app" &&
                item.Text("tool") == tool && item.Text("id") != "";
        }

        internal static Map DesktopArguments(Map item)
        {
            var args = item.Child("arguments");
            if (args.Count > 0 || !item.Text("arguments").TrimStart().StartsWith("{", StringComparison.Ordinal)) return args;
            try { return Map.Parse(item.Text("arguments")); }
            catch (Exception) { throw new InvalidOperationException("无法核对桌面工具的调用参数，未采纳结果。"); }
        }

        internal static Map DesktopData(Map result)
        {
            if (!result.Flag("isError"))
            {
                var data = result.Child("structuredContent");
                if (data.Count > 0) return data;
                var block = result.Rows("content").FirstOrDefault(b => b.Text("type") == "text");
                if (block != null)
                {
                    try { return Map.Parse(block.Text("text")); }
                    catch (ArgumentException) {}
                    catch (InvalidOperationException) {}
                    catch (InvalidDataException) {}
                }
            }
            throw new InvalidOperationException("无法读取 Codex 桌面结果。请确认桌面版和远程主机在线。");
        }

        public void CheckDesktopTarget(DesktopTarget target)
        {
            var cursors = new HashSet<string>();
            string cursor = "";
            do
            {
                if (!cursors.Add(cursor) || cursors.Count > 100)
                    throw new InvalidOperationException("远程对话列表不完整，未发送。");
                var page = DesktopDirectory(link.thread, target.HostId, cursor);
                if (target.Find(page)) return;
                cursor = page.Text("nextCursor");
            } while (cursor != "");
            throw new InvalidOperationException("原主机没有列出目标对话。请检查 Remote Control 连接和归档状态，未发送。");
        }

        public void SendDesktop(DesktopReceipt delivery)
        {
            if (delivery.Sent) throw new InvalidOperationException("本次远程请求已投递。");
            var target = delivery.Target;
            // Do not override model, effort, permissions, or the remote cwd.
            // Once this call begins its outcome can be ambiguous: never retry.
            var result = DesktopCall("send_message_to_thread", new {
                hostId = target.HostId, threadId = target.ThreadId, prompt = delivery.Prompt
            });
            if (result.Flag("isError") || result.Count == 0)
                throw new InvalidOperationException("Codex 未确认发送，请在桌面版检查授权及原会话。没有重发。");
            delivery.MarkSent(result);
        }

        public void ReadDesktop(DesktopReceipt delivery)
        {
            string cursor = "";
            var cursors = new HashSet<string>();
            do
            {
                if (!cursors.Add(cursor) || cursors.Count > 100)
                    throw new InvalidOperationException("远程回合分页不完整，结果保留在原会话。");
                var args = new Map { { "hostId", delivery.Target.HostId }, { "threadId", delivery.Target.ThreadId },
                    { "includeTurns", true }, { "turnLimit", 1 }, { "itemLimit", 100 },
                    { "includeOutputs", false }, { "maxOutputCharsPerItem", 0 } };
                if (cursor != "") args["itemCursor"] = cursor;
                var data = DesktopData(DesktopCall("read_thread", args));
                delivery.Observe(data, cursor);
                var latest = data.Rows("turns").FirstOrDefault();
                if (latest == null || delivery.Answer != null) return;
                cursor = latest.Text("nextItemCursor");
            } while (cursor != "");
        }
    }
}
