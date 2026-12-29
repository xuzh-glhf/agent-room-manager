using System;
using System.Linq;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Existing members use the immutable project recorded at membership.
        // A renamed or closed Desktop project must not break ordinary delivery.
        string AskBridge(Map job, string workspace, string thread, string profile, string prompt,
            Discussion session, Func<bool> current, bool contactMessage = false)
        {
            bool invitation = session == null && !contactMessage;
            bool automatic = CodexBridge.Automatic(workspace);
            string title = invitation && !automatic ? DesktopTarget.Resolve(workspace, thread, profile, true).Title : "";
            string project;
            lock (sync)
            {
                if (!current()) return null;
                var row = db.One("SELECT project_id FROM room_projects WHERE id=?", workspace);
                if (row == null || !CodexRemoteIndex.ValidId(row.Text("project_id")))
                    throw new InvalidOperationException("未找到原会话绑定的远程项目，未发送。");
                project = row.Text("project_id");
            }
            var member = MemberId.Parse(profile);
            string enrollment = CodexBridge.Enrollment(workspace);
            string id = automatic && invitation ? enrollment : Guid.NewGuid().ToString("D");
            var query = new Map { { "op", "poll" }, { "request", id }, { "thread", thread }, { "project", project },
                { "model", member.Model }, { "effort", member.Effort } };
            if (automatic) query["enrollment"] = enrollment;
            var send = new Map(query) { { "prompt", prompt }, { "title", title },
                { "progress", session == null ? "" : session.BoardMarker ?? "" } };
            send["op"] = automatic && invitation ? "invite" : "send";
            if (automatic && invitation) send["stamp"] = CodexBridge.Stamp(workspace);
            bool dispatched = false, read = false, completed = false;
            long lostAt = 0;
            try
            {
                for (int tick = 0; current(); tick++)
                {
                    if (tick != 0) Thread.Sleep(tick < 6 ? 1000 : 2250);
                    if (!current()) return null;
                    var reply = bridge.Exchange(workspace, dispatched ? query : send, current, ref dispatched);
                    if (reply == null)
                    {
                        if (lostAt == 0) lostAt = Shared.Now;
                        string why = bridge.Status(workspace, thread);
                        if (!dispatched && why != "online" && why != "unreachable" && why != "connecting")
                            throw new InvalidOperationException(why == "tls" ?
                                "远程监听器 TLS 握手失败，请核对两端证书。未发送。" : BridgeFailure(why));
                        lock (sync)
                        {
                            if (!current()) return null;
                            PickupReminder(job, dispatched ? "远程监听器断开，重连后只核对原请求。" :
                                "远程监听器离线，正在等待重新连接。");
                        }
                        if (Shared.Now - lostAt > 90000)
                            throw new InvalidOperationException(dispatched ?
                                "远程监听器连接中断，未确认原请求结果。请核对原会话，未自动重发。" :
                                "远程监听器离线，未发送。请检查服务器上的监听服务和私网连接。");
                        continue;
                    }
                    lostAt = 0;
                    if (reply.Text("request") != id || !Paths.Same(reply.Text("thread"), thread))
                        throw new InvalidOperationException("远程监听器回执与本次派发不符，未采纳结果。");
                    string state = reply.Text("state");
                    string activity = reply.Text("activity");
                    if (state == "failed") throw new InvalidOperationException(BridgeFailure(reply.Text("reason")));
                    if (state != "queued" && state != "read" && state != "complete" && state != "pending")
                        throw new InvalidOperationException("远程监听器没有返回可核对的处理状态，未重发。");
                    if (state == "read" || state == "complete") read = true;
                    string detail = state == "pending" ? "远程监听器正在核对原请求，未重复派发。" :
                        read ? "远程 Codex 已接收，正在处理。" : "已进入远程 Codex 队列，等待原会话接收。";
                    if (activity == "approval") detail = "远程 Codex 正在等待审核，请在原会话核对。";
                    if (activity == "input") detail = "远程 Codex 等待你在原会话补充输入。";
                    lock (sync)
                    {
                        if (!current()) return null;
                        var row = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0", job["id"]);
                        if (row == null) return null;
                        // Long workbench replies can outlive the initial timeout.
                        // Only renew on proof of this exact queue item or turn.
                        if (row.Text("category") == "workbench" && (state == "queued" || state == "read"))
                            ExtendTask(row);
                        if (session != null && state != "pending") MarkSent(session);
                        if (session != null && state == "queued") { session.NativeQueued = true; ExtendTask(row); }
                        if (session != null && read && state != "pending")
                        {
                            Acknowledge(session, row);
                            ObserveProgress(session, reply.Rows("milestones").Take(16).Select(m => m.Text("text")));
                            ExtendTask(row);
                        }
                        if (ValidActivity(activity)) JobActivity(job.Number("id"), row.Text("stage"), activity);
                        if (detail != row.Text("detail")) PickupReminder(job, detail);
                    }
                    if (state == "complete")
                    {
                        completed = true;
                        if (string.IsNullOrWhiteSpace(reply.Text("answer")))
                            throw new InvalidOperationException("远程原会话未返回最终答复。");
                        return reply.Text("answer").Trim();
                    }
                }
                return null;
            }
            finally
            {
                // A cancellation can withdraw only this exact unconsumed queue
                // item. It must never interrupt an existing or in-flight turn.
                if (dispatched && !read && !completed && bridge.Online(workspace, thread))
                {
                    try
                    {
                        query["op"] = "withdraw";
                        bridge.Exchange(workspace, query, () => true, ref dispatched);
                    }
                    catch (Exception) { }
                }
            }
        }

        static string BridgeFailure(string reason)
        {
            switch (reason)
            {
                case "changed": return "监听器发现原对话、项目、标题或模型已变更。请刷新后重新选择，未发送邀请。";
                case "busy": return "原对话正在执行其他工作。请等待空闲后邀请，未发送。";
                case "unregistered": return "监听器未找到本房间已接受的登记。请核对原监听器和登记记录。";
                case "enrollment": return "服务器尚未启用监听器自动登记。请核对服务器升级情况。";
                case "binding": return "远程会话的项目、工作目录、模型或强度与绑定不符，已停止派发。";
                case "daemon": return "监听器无法连接远程 Codex 后台服务，请核对原用户的 CLI 和登录状态。";
                case "socket": return "远程监听器无法连接原用户的 Codex 控制套接字，请核对 CODEX_HOME 和后台服务。";
                case "upgrade": case "initialize": return "远程 Codex 后台握手失败，请检查后台版本和监听器版本。";
                case "thread": return "远程后台无法读取原会话，请核对会话归属与登录用户。";
                case "unsupported": return "远端 Codex 不支持所需的会话队列，请更新 CLI 和后台服务。";
                case "unknown": return "远程监听器没能将这条请求与原会话中的回合对应起来。可能已执行，请先核对原会话。未自动重发。";
                case "interrupted": return "远程 Codex 回合中断或执行失败，请在原会话核对。";
                case "mixed": return "远程回合还包含其他输入，答复仅保留在原会话。";
                case "oversize": return "远程回复过长，结果保留在原会话。";
                case "expired": return "远程排队请求已取消或过期，未自动重发。";
                default: return "远程监听器未确认本次调用，请检查远端服务和原会话。未自动重发。";
            }
        }
    }
}
