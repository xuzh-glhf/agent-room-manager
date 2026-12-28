using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class CodexConnection
    {
        // Read only the original administrator's local tool receipts. In
        // particular, this path never starts a turn or contacts another chat.
        public string RecoverDesktop(DesktopTarget target, string prompt, string clientId,
            long since, long until, Func<bool> current)
        {
            var cursors = new HashSet<string>();
            string cursor = "", answer = null;
            bool found = false;
            for (int i = 0; i < 40 && current(); i++)
            {
                if (!cursors.Add(cursor)) break;
                var args = new Map { { "threadId", link.thread }, { "limit", 6 }, { "itemsView", "full" },
                    { "deferImages", true }, { "sortDirection", "desc" } };
                if (cursor != "") args["cursor"] = cursor;
                var page = Request("thread/turns/list", args);
                bool earlier = false;
                foreach (var turn in page.Rows("data"))
                {
                    long started;
                    if (!long.TryParse(turn.Text("startedAt"), out started)) continue;
                    if (started < since / 1000) { earlier = true; continue; }
                    if (started > until / 1000 || turn.Text("status") != "completed") continue;
                    var inputs = turn.Rows("items").Where(t => t.Text("type") == "userMessage").ToArray();
                    Guid correlation;
                    if (inputs.Length != 1 || !Guid.TryParseExact(inputs[0].Text("clientId"), "D", out correlation) ||
                        correlation == Guid.Empty || (clientId != "" && !Paths.Same(inputs[0].Text("clientId"), clientId))) continue;
                    string text = string.Concat(inputs[0].Rows("content").Where(c => c.Text("type") == "text").Select(c => c.Text("text")));
                    const string delimiter = "\nAGENT_ROOM_TRANSFER_JSON\n";
                    text = text.Replace("\r\n", "\n");
                    int start = text.IndexOf(delimiter, StringComparison.Ordinal);
                    if (start < 0) continue;
                    Map data;
                    try { data = Map.Parse(text.Substring(start + delimiter.Length)); }
                    catch (Exception) { continue; }
                    var address = data.Child("target");
                    if (target.Descriptor().Any(k => address.Text(k.Key) != (string)k.Value)) continue;
                    string payload = data.Text("payload");
                    var tag = Regex.Match(payload, @"\A\[Agent Room ([a-f0-9]{32})\]\r?\n");
                    if (!tag.Success) continue;
                    var receipt = new DesktopReceipt(target, prompt, tag.Groups[1].Value);
                    if (!receipt.OwnText(payload)) continue;
                    if (found) throw new InvalidOperationException("查到多次相同邀请，无法唯一核对。未重发。");
                    found = true;
                    new CodexDesktopRelay(receipt).Observe(turn);
                    answer = receipt.Answer;
                }
                cursor = page.Text("nextCursor");
                if (earlier || cursor == "" || (found && clientId != ""))
                {
                    if (answer != null) return answer;
                    break;
                }
            }
            throw new InvalidOperationException("未能从原管理会话中核实这次邀请的完整回执，未重发。");
        }
    }

    internal sealed partial class RoomStore
    {
        bool CanRecoverDesktop(int id)
        {
            return link != null && Allows(DirectoryRights) && db.One(@"SELECT id FROM room_jobs AS j WHERE id=?
                AND category='invite' AND client='codex' AND mode='existing' AND workspace LIKE 'desktop:%'
                AND workspace NOT LIKE 'desktop:bridge:%'
                AND stage='failed' AND ended=1 AND target<>'' AND (manage & ?)=?
                AND (detail LIKE '未取得匹配的远程最终回执%' OR EXISTS(SELECT 1 FROM room_invite_inputs WHERE job_id=j.id))
                AND NOT EXISTS(SELECT 1 FROM room_channels c WHERE c.target=j.target OR c.reader=j.profile)
                AND NOT EXISTS(SELECT 1 FROM room_jobs n WHERE n.id>j.id AND n.category='invite' AND
                    (n.profile=j.profile OR n.target=j.target) AND (n.ended=0 OR n.stage='joined'))",
                id, DirectoryRights, DirectoryRights) != null;
        }

        Map VerifyDesktopInvitation(int id, bool align)
        {
            RequireAdmin();
            if (!CanRecoverDesktop(id)) throw new InvalidOperationException("此远程邀请无法恢复，或已由后续邀请替代。");
            var pinned = link;
            var job = db.One("SELECT * FROM room_jobs WHERE id=?", id);
            string profile = job.Text("profile"), thread = job.Text("target"), workspace = job.Text("workspace");
            if (ReplacesMember(profile, thread)) throw new InvalidOperationException("不能在恢复回执时替换其他成员。");
            CheckInvitation("codex", "existing", profile, thread, "");
            var receipt = db.One("SELECT * FROM room_invite_inputs WHERE job_id=?", id);
            if (receipt != null && receipt.Text("fingerprint") != ChannelDigest(profile, "codex", thread, workspace))
                throw new InvalidOperationException("管理对话或项目已变化，不能恢复旧回执。");
            string clientId = receipt == null ? "" : receipt.Text("input_id");
            string prompt = JoinPrompt(job);
            long since = (long)job["created_at"], until = (long)job["updated_at"];
            db.Query(@"UPDATE room_jobs SET stage='reconciling',detail='正在核对原管理会话的远程回执，不重发邀请',
                updated_at=?,ended=0 WHERE id=? AND ended=1", Shared.Now, id);
            if (!align) verifyOnly.Add(id);
            revision++;
            Func<bool> current = () => {
                lock (sync) return Active(job, pinned) && Allows(DirectoryRights) &&
                    db.One("SELECT id FROM room_jobs WHERE id=? AND stage='reconciling' AND ended=0", id) != null;
            };
            ThreadPool.QueueUserWorkItem(_ => {
                try
                {
                    if (!current()) return;
                    var target = DesktopTarget.Resolve(workspace, thread, profile, true);
                    string response;
                    using (var rpc = new CodexConnection(pinned))
                        response = rpc.RecoverDesktop(target, prompt, clientId, since, until, current);
                    Introduction intro;
                    bool joined = AcceptedInvitation(response, out intro);
                    lock (sync)
                    {
                        if (!current()) return;
                        if (!joined) { Finish(job, "declined", "原对话未接受邀请。"); return; }
                        if (intro == null || ReplacesMember(profile, thread) ||
                            db.One("SELECT reader FROM room_channels WHERE target=? OR reader=?", thread, names.Login(profile)) != null)
                            throw new InvalidOperationException("原问候无法核实，或成员已有绑定。未重发邀请。");
                        DesktopTarget.Resolve(workspace, thread, profile, true);
                        AcceptMember(job, Client.Token(room, names.Login(profile)), thread, intro);
                        ClearCatalog();
                    }
                }
                catch (Exception error)
                {
                    lock (sync) if (current()) Finish(job, "failed", error is InvalidOperationException ?
                        Short(error.Message, 220) : "无法核对原管理会话的远程回执，未重发邀请。");
                }
            });
            return db.One("SELECT " + PublicJob + " FROM room_jobs WHERE id=?", id);
        }
    }
}
