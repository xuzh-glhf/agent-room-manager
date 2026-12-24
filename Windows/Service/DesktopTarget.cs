using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    // The user chooses a catalog row. Only the service resolves the opaque
    // workspace handle back to hostId + projectId + threadId.
    internal sealed class DesktopTarget
    {
        public readonly string HostId, ProjectId, ThreadId, Title;
        public readonly MemberId Member;
        public readonly bool Invitation;

        internal DesktopTarget(Map record, string profile, bool invitation)
        {
            HostId = record.Text("hostId");
            ProjectId = record.Text("projectId");
            ThreadId = record.Text("id");
            Title = record.Text("title");
            Member = MemberId.Parse(profile);
            Invitation = invitation;
        }

        public static string WorkspaceKey(Map row)
        {
            return CodexProjectDirectory.SourceKey(row) + ":" +
                Shared.Digest(row.Text("id") + "\n" + row.Text("title"));
        }

        public static DesktopTarget Resolve(string workspace, string id, string profile, bool invitation)
        {
            Guid parsed;
            if (!CodexWorkspace.IsControl(workspace) || !Guid.TryParseExact(id, "D", out parsed) || parsed == Guid.Empty)
                throw new InvalidOperationException("远程对话标识无效，请刷新邀请列表。");
            return new CodexProjectDirectory(true, null).ResolveTarget(workspace, parsed.ToString(), profile, invitation);
        }

        public bool Find(Map listing)
        {
            var rows = listing.Rows("threads").Where(t => Paths.Same(t.Text("id"), ThreadId)).ToArray();
            if (rows.Length == 0) return false;
            if (rows.Length != 1) throw new InvalidOperationException("Codex 返回了重复的对话标识，未发送。");
            Check(rows[0], true);
            return true;
        }

        // list_threads includes the project assignment. Some read_thread
        // versions omit it. The project check before send is mandatory.
        public void Check(Map row, bool listing)
        {
            if (row.Text("hostId") != HostId || !Paths.Same(row.Text("id"), ThreadId) ||
                ((listing || row.Text("projectId") != "") && row.Text("projectId") != ProjectId) ||
                row.Flag("archived") || row.Flag("ephemeral") ||
                (row.ContainsKey("canAcceptDirectInput") && row["canAcceptDirectInput"] is bool && !row.Flag("canAcceptDirectInput")))
                throw new InvalidOperationException("远程会话或项目归属与所选目标不一致，请重新同步目录。");
            if (!Paths.Same(Member.Model, row.Text("model")) || !Paths.Same(Member.Effort, row.Text("reasoningEffort")))
                throw new InvalidOperationException("远程模型或推理强度与已选择的身份不一致，请核对原会话。");
            if (listing && (row.Text("status") == "active" || row.Child("status").Text("type") == "active"))
                throw new InvalidOperationException("原会话正在处理其他输入。请在原会话空闲后再派发。");
            if (listing && Invitation && CodexRemoteIndex.Clean(row.Text("title"), 240) != Title)
                throw new InvalidOperationException("所选远程对话的标题已变化。请同步目录，核对目标后再邀请。");
        }

        public Map Descriptor()
        {
            var target = new Map { { "hostId", HostId }, { "projectId", ProjectId }, { "threadId", ThreadId },
                { "model", Member.Model }, { "reasoningEffort", Member.Effort } };
            if (Invitation) target["title"] = Title;
            return target;
        }
    }

    // The native send receipt is authoritative for a Remote Control handoff.
    // read_thread may expose only codex_app/send_message_to_thread as the
    // initial item. Older transports without a turn ID must echo our entire
    // tagged input. Never use the latest answer or an admin's prose alone.
    internal sealed class DesktopReceipt
    {
        public readonly DesktopTarget Target;
        public readonly string Prompt;
        public bool Read { get; private set; }
        public string Activity { get; private set; }
        public string Answer { get; private set; }
        public string ProgressMarker;
        public readonly HashSet<string> Milestones = new HashSet<string>();
        public bool Sent { get; private set; }
        string matchedTurn, sentTurn;
        readonly Dictionary<string,Page> pages = new Dictionary<string,Page>();

        sealed class Page
        {
            public readonly HashSet<string> Users = new HashSet<string>();
            public readonly HashSet<string> Handoffs = new HashSet<string>();
            public readonly HashSet<string> Milestones = new HashSet<string>();
            public bool Own, Complete;
            public string Answer, Next;
        }

        public DesktopReceipt(DesktopTarget target, string prompt, string tag = null)
        {
            Target = target;
            Prompt = "[Agent Room " + (tag ?? Guid.NewGuid().ToString("N")) + "]\n" + prompt;
        }

        public void MarkSent(Map result)
        {
            if (Sent) throw new InvalidOperationException("本次请求有重复的发送回执，请核对原对话。");
            Map data = null;
            // Some earlier tools acknowledge without a structured result.
            // In that case Observe requires the complete tagged user input.
            if (result.Flag("isError")) throw new InvalidOperationException("Codex 未确认投递。");
            try { data = CodexConnection.DesktopData(result); }
            catch (InvalidOperationException) { }
            if (data != null)
            {
                string threadId = data.Text("threadId"), turnId = data.Text("turnId");
                if (threadId != "" && !Paths.Same(threadId, Target.ThreadId))
                    throw new InvalidOperationException("发送回执中的对话与目标不符，未采纳答复。");
                if (turnId != "")
                {
                    Guid parsed;
                    if (threadId == "" || !Guid.TryParseExact(turnId, "D", out parsed) || parsed == Guid.Empty)
                        throw new InvalidOperationException("无法核对 Codex 发送回执中的对话和回合，未采纳答复。");
                    sentTurn = turnId;
                }
            }
            Sent = true;
        }

        public bool OwnText(string text)
        {
            return text != null && text.Replace("\r\n", "\n").Trim() == Prompt.Replace("\r\n", "\n").Trim();
        }

        static string Status(Map thread)
        {
            object flags;
            var status = thread.Child("status");
            if (status.TryGetValue("activeFlags", out flags) && flags is System.Collections.IList)
            {
                var items = (System.Collections.IList)flags;
                if (items.Contains("waitingOnApproval")) return "approval";
                if (items.Contains("waitingOnUserInput")) return "input";
            }
            return status.Text("type") == "active" ? "thinking" : "idle";
        }

        public void Observe(Map result, string cursor)
        {
            if (!Sent) throw new InvalidOperationException("尚未取得发送回执。");
            var thread = result.Child("thread");
            Target.Check(thread, false);
            var turns = result.Rows("turns").ToList();
            if (turns.Count > 1)
                throw new InvalidOperationException("远程回执包含多个回合，结果保留在原对话。");
            foreach (var turn in turns)
            {
                string id = turn.Text("id");
                if (id == "" || (matchedTurn != null && id != matchedTurn))
                    throw new InvalidOperationException("原会话已切换回合，无法核对本次答复。请查看原对话，未自动重发。");
                // The first poll can still show the previous turn. It is
                // neither a receipt nor evidence that this delivery failed.
                if (sentTurn != null && !Paths.Same(id, sentTurn)) continue;
                Page page;
                if (cursor == "")
                {
                    // The newest page may expand on the next poll. Never
                    // combine two revisions or carry a past final answer over.
                    pages.Clear();
                    pages[id] = page = new Page();
                }
                else if (!pages.TryGetValue(id, out page) || page.Next != cursor)
                    throw new InvalidOperationException("远程回合分页已变化，结果保留在原对话。");
                page.Next = turn.Text("nextItemCursor");
                foreach (var item in turn.Rows("items"))
                {
                    if (item.Text("type") == "functionCallOutput" && item.Text("namespace") == "codex_app" &&
                        item.Text("name") == "send_message_to_thread")
                    {
                        if (item.Text("id") == "") throw new InvalidOperationException("远程转交标识不完整。");
                        page.Handoffs.Add(item.Text("id"));
                    }
                    if (item.Text("type") == "userMessage")
                    {
                        string text = string.Concat(item.Rows("content").Where(c => c.Text("type") == "text").Select(c => c.Text("text")));
                        if (item.Text("id") == "") throw new InvalidOperationException("远程输入没有可核实的标识。");
                        page.Users.Add(item.Text("id"));
                        if (OwnText(text)) page.Own = true;
                    }
                    if (ProgressMarker != null && page.Milestones.Count < 16 && item.Text("type") == "agentMessage" &&
                        item.Text("phase") == "commentary" && !item.Flag("textTruncated"))
                    {
                        string line = item.Text("text").Trim();
                        if (line.Length <= 1400 && !line.Contains("\n") && line.StartsWith(ProgressMarker, StringComparison.Ordinal))
                            page.Milestones.Add(line);
                    }
                    if (item.Text("type") == "agentMessage" && item.Text("phase") == "final_answer" &&
                        !item.Flag("textTruncated") && item.Text("text").Trim() != "") page.Answer = item.Text("text").Trim();
                }
                if (turn.Text("status") == "completed") page.Complete = true;
                bool handoff = sentTurn != null && page.Handoffs.Count == 1;
                if (!page.Own && !handoff)
                {
                    if (sentTurn != null && page.Users.Count > 0)
                        throw new InvalidOperationException("目标回合的用户输入与本次投递不一致，未采纳答复。");
                    continue;
                }
                if (page.Users.Count > 1 || (page.Users.Count != 0 && !page.Own) || page.Handoffs.Count > 1)
                    throw new InvalidOperationException("远程回合含有其他用户输入，结果只保留在原对话。");
                matchedTurn = id;
                Read = true;
                Activity = Status(thread);
                if (page.Next != "") continue;
                // Wait for a complete, matched page chain with no foreign input.
                foreach (string line in page.Milestones)
                    if (Milestones.Count < 16) Milestones.Add(line);
                if (turn.Text("status") == "failed" || (turn.Text("status") == "interrupted" && turn.Text("completedAt") != ""))
                    throw new InvalidOperationException("本次远程回合已中断或失败。未重复发送。");
                if (page.Complete && page.Answer != null) Answer = page.Answer;
            }
        }
    }
}
