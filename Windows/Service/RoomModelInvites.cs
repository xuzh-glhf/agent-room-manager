using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Locate the instruction first. Project descriptions above it and
        // project names in responsibilities do not select a saved thread.
        const string TeamPrefix = @"(?:(?:再|另|分别|各|新建|创建|邀请|一下|[一1]?[个名位]|普通|智能体|成员|对话|模型|an?\b|new\b|agent\b)\s*)*";
        static readonly Regex TeamStart = new Regex(@"(?:" + InviteVerbs + @")\s*[:：]?\s*" + TeamPrefix + @"(?=[a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        static readonly Regex TeamAfter = new Regex(@"(?:把|将|让)\s*" + TeamPrefix +
            @"(?<targets>[a-z0-9][^。；;！!\r\n]{1,500}?)\s*(?:拉进来|拉进(?:这个|当前|本)?(?:房间|群聊|群)|叫进来|请进来|加入(?:这个|当前|本)?(?:房间|群聊|群))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        static readonly Regex TeamNext = new Regex(
            @"(?:[，,、；;。！!\r\n+&]+|以及|还有|然后|同时|再|另外|并且|并|和|与|及|\band\b)\s*(?:(?:再|另|请|帮我)\s*)?(?:(?<verb>" +
            InviteVerbs + @")\s*[:：]?\s*)?" + TeamPrefix + @"(?=[a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        static readonly Regex TeamConfirmation = new Regex(
            @"^(?:确认|确定|没错|是的|对|就是)(?:[，,：:\s]*(?:按(?:上述|以上|原)(?:安排|分工|清单|方案)|继续|直接|执行|新建|创建|邀请|拉进来|加入|这些成员|这?(?<count>[1-6一二两三四五六])(?:位|个|名|人)(?:成员|智能体)?))*[。！!，,\s]*$",
            RegexOptions.None, TimeSpan.FromMilliseconds(100));

        static string ModelInvitation(string text)
        {
            var start = TeamStart.Match(text);
            bool trailingVerb = !start.Success;
            if (trailingVerb) start = TeamAfter.Match(text);
            if (!start.Success) return null;
            // Never turn a failed name/host lookup, a removal, or the second
            // half of a mixed request into a fresh local conversation.
            int end = start.Index + start.Length;
            string before = text.Substring(0, start.Index);
            string targets = (trailingVerb ? start.Groups["targets"].Value : "") + text.Substring(end);
            var role = Regex.Match(targets, @"用于|用来|负责|担任|分工|职责");
            string command = role.Success ? targets.Substring(0, role.Index) : targets;
            string scope = before.Substring(before.LastIndexOfAny(new[] { '。', '！', ';', '；', '\r', '\n' }) + 1);
            if (Regex.IsMatch(text, RemoveVerbs, RegexOptions.IgnoreCase) ||
                Regex.IsMatch(before, @"邀请|拉入|拉进|接入|请进|进群|入群|\binvite\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(scope, @"已有|现有|原来的|远程|远端|会话|对话|窗口|查找|搜索|\b(?:existing|remote|ssh)\b", RegexOptions.IgnoreCase) ||
                ThreadId.IsMatch(text) || HostName.IsMatch(scope) || QuotedName.IsMatch(command) ||
                Regex.IsMatch(command, @"已有|现有|原来的|远端|远程|主机|工作区|项目中|项目里|窗口|接入|链接|\b(?:thread|existing|remote|ssh)\b", RegexOptions.IgnoreCase))
                return null;
            if (Regex.IsMatch(start.Value + command, "对话|会话") && !Regex.IsMatch(start.Value, "新建|创建")) return null;
            return targets;
        }

        static void CheckTeamCount(IEnumerable<string> confirmations, int count)
        {
            foreach (string text in confirmations)
                foreach (Capture number in TeamConfirmation.Match(text).Groups["count"].Captures)
                {
                    char value = number.Value[0];
                    int expected = value == '两' ? 2 : char.IsDigit(value) ? value - '0' : "一二三四五六".IndexOf(value) + 1;
                    if (expected != count)
                        throw new ArgumentException("原邀请中有 " + count + " 位成员，与本次确认的人数不符。请写明要邀请的成员。");
                }
        }

        // Use exactly the same aliases and allowed efforts as the invitation
        // picker. The longest whole phrase wins; an ambiguous shorthand never
        // picks the first model, and a bogus version cannot match a suffix.
        static readonly Regex ProfileWord = new Regex(
            @"\G[\s·()（）_\-]*(?:[a-z0-9]+(?:\.[a-z0-9]+)*|(?:超高|极高|高|中等?|低)(?:强度|档)?)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        sealed class ModelChoice
        {
            public Map Change;
            public int End;
        }

        static IEnumerable<string> ModelChoiceKeys(string profile)
        {
            // Keep the picker's single-effort shortcut. A missing strength on
            // a multi-effort model yields the choices instead of a default.
            string effort = MemberKey(MemberId.Parse(profile).Effort);
            foreach (var key in MemberKeys(profile))
            {
                yield return key;
                if (key.Length > effort.Length && key.EndsWith(effort, StringComparison.Ordinal))
                    yield return key.Substring(0, key.Length - effort.Length);
            }
        }

        static ModelChoice ReadModel(string text, int start, ILookup<string, Map> options)
        {
            ModelChoice found = null;
            string ambiguous = null;
            for (var word = ProfileWord.Match(text, start); word.Success; word = word.NextMatch())
            {
                int end = word.Index + word.Length;
                if (end - start > 110) break;
                string phrase = text.Substring(start, end - start);
                var matches = options[MemberKey(phrase)].Take(8).ToArray();
                if (matches.Length == 0) continue;
                ambiguous = matches.Length > 1 ? "请核对「" + phrase + "」的型号与强度。可选 " +
                    string.Join("、", matches.Select(c => MemberTitle(c.Text("profile")))) + "。" : null;
                found = new ModelChoice { Change = new Map(matches[0]), End = end };
            }
            if (ambiguous != null) throw new ArgumentException(ambiguous);
            return found;
        }

        static string TeamDuty(string text)
        {
            string tail = Regex.Replace(text.Trim(),
                @"^(?:[）)]\s*)?(?:(?:的)?(?:智能体|成员|模型|对话|agent\b))?\s*(?:加入(?:本|当前|这个)?(?:房间|群聊|群)?|(?:进|到)(?:本|当前|这个)?(?:房间|群聊|群)(?:里|来)?|进来|过来|入群|入房|来帮忙)?",
                "", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(80)).Trim(' ', '，', ',', '。', ';', '；', '！', '!', '.', '\r', '\n');
            if (tail == "" || Regex.IsMatch(tail, @"^(?:吧|呀|嘛|谢谢|来|一下|in)$", RegexOptions.IgnoreCase)) return "";
            var duty = Regex.Match(tail,
                @"^(?:(?:让|由|请)(?:[他她它]们?|其)|[他她它]们?|两人|二人)?\s*(?:一起|共同|主要)?\s*(?:来)?(?:用于|用来|负责|担任|分工|职责|做|协助)\s*(?:是|为)?\s*[:：]?\s*(?<note>[\s\S]+)$",
                RegexOptions.None, TimeSpan.FromMilliseconds(100));
            if (!duty.Success)
                throw new ArgumentException("没有完整识别「" + Short(tail, 56) + "」。请核对每位成员的型号、强度和分工，未拆分执行。");
            return duty.Groups["note"].Value.Trim();
        }

        static void SetTeamDuty(List<Map> changes, int first, string duty, string common)
        {
            for (int i = first; i < changes.Count; i++)
            {
                string note = duty ?? changes[i].Text("note");
                if (common != "") note += (note == "" ? "" : "。") + common;
                if (note.Length > 240 || note.Contains('\0'))
                    throw new ArgumentException("请把每位受邀成员的职责及共同分工合计缩短到 240 字以内。");
                if (note != "") changes[i]["note"] = note;
            }
        }

        List<Map> ParseModelInvitations(string targets, Map catalog, out string common)
        {
            var options = MemberOptions("new", catalog).GroupBy(c => c.Text("profile")).Select(set => set.First())
                .SelectMany(c => ModelChoiceKeys(c.Text("profile")).Distinct().Select(k => new { key = k, change = c }))
                .ToLookup(o => o.key, o => o.change);
            var current = ReadModel(targets, 0, options);
            if (current == null)
            {
                if (catalog.Text("error") != "" && !Regex.IsMatch(targets, "^(?:gemini|carbon|neon|helium|hydrogen)", RegexOptions.IgnoreCase))
                    throw new ArgumentException(catalog.Text("error"));
                throw new ArgumentException("未匹配到开头的模型和强度，请核对「" + Short(targets, 52) + "」。");
            }
            var changes = new List<Map> { current.Change };
            int group = 0;
            foreach (Match separator in TeamNext.Matches(targets))
            {
                if (separator.Index < current.End) continue;
                int start = separator.Index + separator.Length;
                var next = ReadModel(targets, start, options);
                if (next == null)
                {
                    // A conjunction within a duty is prose. A second request
                    // with an unknown model is a failed batch, not prose.
                    string candidate = targets.Substring(start);
                    if (separator.Groups["verb"].Success || Regex.IsMatch(candidate,
                        @"^(?:gpt|gemini|carbon|neon|helium|hydrogen|\d+\.\d+|[a-z][a-z0-9_.-]*[\s-]+(?:low|mid|medium|high|xhigh|ultra|max)(?![a-z0-9]))", RegexOptions.IgnoreCase))
                        throw new ArgumentException("未匹配到「" + Short(candidate, 48) + "」的模型和强度，未拆分执行。" + catalog.Text("error"));
                    continue;
                }
                string duty = TeamDuty(targets.Substring(current.End, separator.Index - current.End));
                if (duty != "")
                {
                    SetTeamDuty(changes, group, duty, "");
                    group = changes.Count;
                }
                if (changes.Any(c => c.Text("profile") == next.Change.Text("profile")))
                    throw new ArgumentException("清单里重复出现了 " + MemberTitle(next.Change.Text("profile")) + "。请核对本次邀请对象。");
                if (changes.Count == 6) throw new ArgumentException("一条消息最多管理 6 位成员。");
                changes.Add(next.Change);
                current = next;
            }
            string last = targets.Substring(current.End);
            var shared = Regex.Match(last, @"[。；;\r\n]+\s*(?<common>(?:具体(?:职责|分工)|共同(?:要求|职责|约定)|所有成员|全员)[\s\S]+)$");
            common = shared.Success ? shared.Groups["common"].Value.Trim() : "";
            SetTeamDuty(changes, group, TeamDuty(shared.Success ? last.Substring(0, shared.Index) : last), "");
            if (common != "") SetTeamDuty(changes, 0, null, common);
            return changes;
        }
    }
}
