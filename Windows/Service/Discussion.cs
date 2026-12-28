using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // A direct job owns one conversation. The optional exchange owns
        // only the participants with an answer or a quoted contribution.
        sealed class Discussion
        {
            public int Id, Index, Topic, Parent, Previous, TaskId;
            public string Mode, Ticket;
            public volatile bool Cancelled;
            public List<Map> Members;
            public List<Map> Addressees, FilePlans;
            public Dictionary<string, int> Latest;
            public Dictionary<string, string[]> WorkDirectories;
            public bool Optional, Skipped, Sent;
            public bool Alignment { get { return Mode == "align_share" || Mode == "align_join"; } }
            public bool Synchronizing { get { return Mode == "task_sync"; } }
            public bool Direct { get { return Mode == "direct" || Alignment || Synchronizing; } }
            public List<Map> TaskUpdates, DecisionUpdates, Candidates, OpenTasks;
            public bool MoreOpenTasks, CardActionsAllowed;
            public string BoardMarker;
            public int TaskVersion;
            public Map FollowUp;
            public readonly HashSet<string> Milestones = new HashSet<string>();
            public AlignmentBrief Brief;
            public int Round { get { return Direct ? 0 : 1 + Index / Members.Count; } }
            public int Position { get { return Index % Members.Count; } }
            public Map Speaker { get { return Members[Position]; } }
            public int ReplyTo { get { return Direct ? Topic : Previous; } }
            public int Minimum { get { return Direct ? 0 : Mode == "light" ? 1 : 3; } }
            public int Limit { get { return Direct ? 0 : Mode == "light" ? 2 : 10; } }
            public string Label { get { return Direct ? "直接回复" : Mode == "light" ? "少量讨论" : "大量讨论"; } }

            public static string Level(Map request, bool groupMessage)
            {
                string level = request.Text("discussion", groupMessage ? "light" : "none");
                if (level != "none" && level != "light" && level != "deep")
                    throw new ArgumentException("请选择不讨论、少量讨论或大量讨论。");
                // A legacy page must not turn a fixed number into a higher
                // spending limit without the user seeing the new choices.
                if (request.Number("rounds") != 0)
                    throw new InvalidOperationException("讨论设置已更新，请刷新看板后选择讨论强度。");
                return level;
            }

            static readonly Regex Control = new Regex(
                @"(?:^|\n)[ \t]*(?<mark>\[\[room:(?<choice>more|done|pass)(?:[ \t]+@(?<peer>[\w.-]{1,80}))?\]\])[ \t]*\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            bool continueRequested, spoke;
            int posted;
            string preferred, nextRound;
            public string EndReason;

            // Control is accepted only on a separate last line of a genuine
            // discussion turn. Direct task output is never interpreted as a vote.
            public string Contribution(string text, MemberNames names)
            {
                if (Direct)
                {
                    // Only a standalone opt-out in an untargeted ordinary
                    // message is control data. Never strip text from a task.
                    Skipped = Optional && text.Trim('`').Trim().Equals("[[room:pass]]", StringComparison.OrdinalIgnoreCase);
                    return Skipped ? "" : text;
                }
                var match = Control.Match(text);
                if (!match.Success) return text;
                string body = text.Substring(0, match.Index).TrimEnd();
                string decision = match.Groups["choice"].Value.ToLowerInvariant();
                if (decision == "more" && body.Length > 0)
                {
                    continueRequested = true;
                    string target = names.Login(match.Groups["peer"].Value);
                    int index = Members.FindIndex(m => Paths.Same(m.Text("reader"), target));
                    if (index > Position) preferred = target;
                    else if (index >= 0 && index < Position && nextRound == null) nextRound = target;
                }
                return body;
            }

            public void Record(int message)
            {
                if (message != 0)
                {
                    Latest[Speaker.Text("reader")] = message;
                    spoke = true;
                    posted++;
                }
                Index++;
            }

            // Every participant can respond once per pass. A named peer may
            // go next, but cannot enter from outside the user's original list.
            public bool Prepare()
            {
                if (Direct)
                {
                    EndReason = Synchronizing ? "已确认收到任务板更新，未派发任务。" : Alignment ? "已完成状态对齐并确认分工。" :
                        Skipped ? "成员判断无需回复。" : "已收到直接回复。";
                    return Index == 0;
                }
                if (Position == 0 && Index > 0)
                {
                    int completed = Round - 1;
                    // An empty round ends immediately. Beyond the initial
                    // review, another round needs a participant's request.
                    if (!spoke || completed >= Limit || (completed >= Minimum && !continueRequested))
                    {
                        EndReason = (!spoke ? "本轮没有新补充，讨论结束。" :
                            continueRequested && completed >= Limit ? "已达到本档讨论上限。" : "成员已结束讨论。") +
                            "共 " + posted + " 条讨论回复。";
                        return false;
                    }
                    continueRequested = spoke = false;
                    preferred = nextRound;
                    nextRound = null;
                }
                int pick = preferred == null ? -1 : Members.FindIndex(Position, m => Paths.Same(m.Text("reader"), preferred));
                if (pick < 0 && Position == 0)
                {
                    // Start with someone other than the author of the latest
                    // contribution, including a quote forwarded from A to B.
                    int last = Latest.Values.DefaultIfEmpty(0).Max();
                    pick = Members.FindIndex(m => Latest[m.Text("reader")] != last);
                }
                if (pick > Position)
                {
                    Map member = Members[pick];
                    Members.RemoveAt(pick);
                    Members.Insert(Position, member);
                }
                preferred = null;
                Previous = Latest.Where(pair => !Paths.Same(pair.Key, Speaker.Text("reader")))
                    .Select(pair => pair.Value).DefaultIfEmpty(0).Max();
                if (Previous > 0) return true;
                EndReason = "没有其他成员的答复可以核对，未继续讨论。";
                return false;
            }

            public string Instructions(MemberNames names)
            {
                var peers = string.Join("、", Members.Where(m => m != Speaker)
                    .Select(m => "@" + names.Display(m.Text("reader"))));
                string focus = Mode == "light" ? "只核对最重要的分歧，已有结论就收尾。" :
                    Round == 1 ? "先审视假设、口径与证据。" :
                    Round == 2 ? "用反例或独立依据检查对方的结论。" :
                    "综合已确认的结论，区分共识、剩余分歧和可行的验证方法。";
                return "本次为" + Label + "（" + Minimum + "–" + Limit + " 轮），当前第 " + Round +
                    " 轮，其他参与者为 " + peers + "。" + focus +
                    "结合用户指令及引用，直接回复对方。不要重复执行原任务、替用户授权或重发整份答案。讨论不改文件，唯一例外是用户本次任务所需且双方已按文件交接流程确认的传输和校验。" +
                    (Round < Minimum ? "本档先核对 " + Minimum + " 轮，整轮无人补充会提前结束。" : "") +
                    "没新信息时只返回 [[room:pass]]。有实质补充就正常发言，不要求延长讨论时在最后单独一行写 [[room:done]]。" +
                    (Round >= Limit ? "这是最后一次发言，请说明仍未解决的问题。" :
                    "仍有值得继续讨论的具体问题时，正文中提出问题，末行改用 [[room:more]]，也可写 [[room:more @收件地址]] 指定名单中的下一位。") +
                    "末行用于调度，不写进正文。";
            }
        }
    }
}
