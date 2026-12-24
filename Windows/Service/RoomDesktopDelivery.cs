using System;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Invitations and all subsequent work use the identical pinned
        // Remote Control address. A delivery is never retried on another
        // transport, even when the desktop reply is lost.
        string AskDesktop(CodexLink pinned, Map job, string workspace, string thread, string profile,
            string prompt, Discussion session = null, string ticket = null)
        {
            bool invitation = session == null;
            Func<bool> current = () => {
                lock (sync)
                {
                    if (closed || pinned != link || (!invitation && !IsCurrent(session, ticket))) return false;
                    ExpireRequests();
                    return Active(job, pinned) && (invitation ? Allows(DirectoryRights) :
                        IsCurrent(session, ticket) && CurrentMember(session.Speaker));
                }
            };
            if (!current()) return null;
            if (invitation && (job.Text("client") != "codex" || job.Text("category") != "invite" ||
                job.Text("mode") != "existing" || (job.Number("manage") & DirectoryRights) != DirectoryRights))
                throw new InvalidOperationException("未取得本次远程邀请授权。");
            var target = DesktopTarget.Resolve(workspace, thread, profile, invitation);
            if (Paths.Same(thread, pinned.thread) || Paths.Same(thread, pinned.ag_thread))
                throw new InvalidOperationException("不能把管理会话当作普通成员。");
            var receipt = new DesktopReceipt(target, prompt);
            if (!invitation) receipt.ProgressMarker = session.BoardMarker;
            Action<string,string> progress = (detail, localState) => {
                lock (sync)
                {
                    if (!current()) return;
                    var row = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0", job["id"]);
                    if (row == null) return;
                    string state = receipt.Read ? receipt.Activity : null;
                    if (!invitation && receipt.Sent) MarkSent(session);
                    if (localState == "approval" || localState == "input") state = localState;
                    if (!invitation && receipt.Read)
                    {
                        Acknowledge(session, row);
                        if (receipt.Milestones.Count != 0) ObserveProgress(session, receipt.Milestones);
                        ExtendTask(row);
                    }
                    if (state == "approval") detail = "等待 Codex 授权，请在桌面版查看待审核操作。";
                    else if (state == "input") detail = "等待补充输入，请在 Codex 桌面版查看。";
                    else if (receipt.Read) detail = "远程会话已接收，正在处理。";
                    else if (receipt.Sent) detail = "已通过 Remote Control 发出，等待原会话接收。";
                    if (row.Text("detail") != detail)
                    {
                        db.Query("UPDATE room_jobs SET detail=? WHERE id=? AND ended=0", detail, job["id"]);
                        revision++;
                    }
                    if (!string.IsNullOrEmpty(state)) JobActivity(job.Number("id"), row.Text("stage"), state);
                }
            };

            progress("正在核对 Codex Remote Control 对话。", null);
            bool attempted = false;
            try
            {
                using (var rpc = new CodexConnection(pinned))
                {
                    // Only discover capabilities before delivery. A failed
                    // send, approval refusal or ambiguous reply is terminal.
                    if (rpc.HasDesktopTransport())
                    {
                        rpc.CheckDesktopTarget(target);
                        if (!current()) return null;
                        attempted = true;
                        rpc.SendDesktop(receipt);
                        progress("", null);
                        for (int i = 0; current(); i++)
                        {
                            Thread.Sleep(i < 4 ? 1100 : 3000);
                            if (!current()) return null;
                            rpc.ReadDesktop(receipt);
                            progress("", null);
                            if (receipt.Answer != null) return receipt.Answer;
                        }
                        return null;
                    }
                }
                if (!current()) return null;
                progress("等待 Codex RoomAdmin 在桌面版转交。", null);
                var relay = new CodexDesktopRelay(receipt);
                string localId = Guid.NewGuid().ToString();
                using (var admin = new CodexConnection(pinned))
                {
                    // If the watcher exits before pickup (timeout, cancellation,
                    // disconnection or shutdown), withdraw only our own queue
                    // receipt. A transfer must not start after its job has ended.
                    admin.WithdrawUnclaimedOnClose = true;
                    if (!current()) return null;
                    attempted = true;
                    if (invitation)
                    {
                        lock (sync)
                        {
                            if (!current()) return null;
                            db.Query(@"INSERT OR REPLACE INTO room_invite_inputs(job_id,fingerprint,input_id,step_offset)
                                VALUES(?,?,?,0)", job["id"], ChannelDigest(profile, "codex", thread, workspace), localId);
                        }
                    }
                    admin.Deliver(pinned.thread, localId, relay.Instructions(pinned.thread), MemberId.Parse(pinned.profile), false);
                    for (int i = 0; current(); i++)
                    {
                        Thread.Sleep(i < 5 ? 1100 : 2800);
                        if (!current()) return null;
                        bool pickedUp;
                        string result = admin.Reply(pinned.thread, localId, out pickedUp, relay.Observe);
                        if (!pickedUp)
                        {
                            // Give the desktop writer first chance to pick up
                            // a turn which needs the app's own tools.
                            if (admin.PickupDelayed)
                            {
                                admin.StartPending(current);
                                progress("RoomAdmin 尚未接收，请在 Codex 桌面版打开专用管理对话。", null);
                            }
                            continue;
                        }
                        string localState = null;
                        if (result == null && receipt.Answer == null && i % 3 == 0)
                        {
                            try { localState = admin.Activity(pinned.thread); }
                            catch (InvalidOperationException) {}
                        }
                        progress("Codex RoomAdmin 正在核对远程对话。", localState);
                        if (result == null) continue;
                        if (receipt.Answer != null) return receipt.Answer;
                        throw relay.Incomplete(result);
                    }
                }
                return null;
            }
            catch (Exception e)
            {
                // Never include raw tool arguments, project IDs or outputs
                // in chat, including on malformed or truncated tool results.
                if (e is InvalidOperationException && !(e is ObjectDisposedException)) throw;
                throw new InvalidOperationException(attempted ?
                    "远程转交暂时无法核实。请在 Codex 核对原会话，未自动重发。" :
                    "Codex 桌面连接不可用，未投递。请确认专用管理对话和远程主机在线。");
            }
        }
    }
}
