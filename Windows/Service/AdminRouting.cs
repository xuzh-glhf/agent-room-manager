using System;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // A wake-up contains no room data or requested action. It can redeem
        // just one random ticket, with a different one for each administrator.
        string WakePrompt(CodexLink pinned, string role, string ticket)
        {
            if (pinned.SharedTeam) ticket = room.id + ticket;
            string tool = role == "codex" ? "room_admin_route" : "room_admin_receipt";
            string cli = (pinned.SharedTeam ? "& " + PowerShellString(Paths.Cli) : CliPrefix()) +
                " mcp-call --admin " + role + (pinned.SharedTeam ? " --team" : "");
            string answer = role == "codex" ? "route TICKET <local|antigravity|decline> '简短判断' [--actions 'JSON数组']" :
                "receipt TICKET <report|approve|decline> ['简短答复']";
            return "Agent Room MCP 取件通知。你是此项目专用的 " + (role == "codex" ? "Codex" : "Antigravity") +
                " RoomAdmin。本次允许并需要使用房间管理 MCP 工具，取代之前只回复文本的初始化要求。" +
                "请立即调用 agent-room-admin 的 room_admin_inbox，参数 ticket 为 " + ticket +
                "。读取后用同一个 ticket 调用 " + tool + " 完成处理。仅通过这两个 MCP 工具通信，勿用普通聊天、其他房间、" +
                "文件或界面代替。若工具按需加载，使用 call_mcp_tool 指定 ServerName=agent-room-admin，" +
                "或在可用的 MCP 工具目录中查找。不要在回复中重复取件码。\n" +
                "若当前对话尚未加载工具，请用下列内置 MCP 客户端完成同样两次 tools/call。通过正常的本机授权流程运行。用上面的取件码替换 TICKET，" +
                "从尖括号中选择一项，方括号为可选项。请用 PowerShell 参数传递答复，不拼接或执行房间数据。\n" +
                cli + " inbox TICKET\n" + cli + " " + answer;
        }

        Map AdminCall(Map request)
        {
            RequireAdmin();
            string role = request.Text("role"), tool = request.Text("tool");
            bool primary = role == "codex";
            if (request.Text("binding") != link.key || (!primary && (role != "antigravity" || !link.HasDelegate)))
                throw new InvalidOperationException("管理对话绑定已变化。");
            string code = Required(request, "code", 64);
            var job = db.One("SELECT * FROM room_jobs WHERE ended=0 AND ticket=?", Shared.Digest(code));
            string waiting = primary ? "reviewing" : "ag_wait", read = primary ? "review_read" : "ag_read";
            if (job == null || (job.Text("stage") != waiting && job.Text("stage") != read))
                throw new InvalidOperationException("此取件码与当前角色不匹配，或已处理、取消、过期。");
            if (primary && (currentReview == null || currentReview.Number("id") != job.Number("id")))
                throw new InvalidOperationException("此判断已失效。");
            var data = new Map { { "room", room.name }, { "request_id", job.Number("id") }, { "category", job.Text("category") } };
            var args = request.Child("input");
            if (tool == "admin.inbox")
            {
                data["instructions"] = primary ? reviewText : DelegatePrompt(job);
                Stage(job, read, primary ? "Codex 已通过 MCP 取件，正在判断" : "Antigravity 已通过 MCP 取件，等待回执", code);
            }
            else
            {
                if (job.Text("stage") != read) throw new InvalidOperationException("请先通过 room_admin_inbox 领取本次请求。");
                if (primary && tool == "admin.route")
                {
                    ReviewResult(currentReview, args);
                    currentReview = null;
                    reviewText = null;
                }
                else if (!primary && tool == "admin.receipt")
                {
                    string decision = args.Text("decision");
                    if (decision != "report" && decision != "approve" && decision != "decline")
                        throw new ArgumentException("无效回执。");
                    DelegateRequest("ag." + decision, new Map {
                        { "thread", link.ag_thread }, { "binding", link.key }, { "code", code }, { "reply", args.Text("reply") } });
                }
                else throw new ArgumentException("当前角色不支持此操作。");
                data["stage"] = db.One("SELECT stage FROM room_jobs WHERE id=?", job["id"]).Text("stage");
            }
            db.Query("INSERT OR IGNORE INTO room_mcp_events(job_id,client,tool,created_at) VALUES(?,?,?,?)",
                job["id"], role, "room_" + tool.Replace('.', '_'), Shared.Now);
            if (primary) codexHello = Shared.Now;
            else agHello = Shared.Now;
            revision++;
            return new Map { { "data", data } };
        }
    }
}
