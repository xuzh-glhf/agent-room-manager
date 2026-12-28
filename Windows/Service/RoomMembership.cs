using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Only a user-authored message may authorize a membership change.
        // Resolve the exact targets before posting; the model may approve this
        // list or decline it, but cannot construct or extend it via MCP.
        sealed class MemberPlan
        {
            public long Until;
            public string Body;
            public CodexLink Binding;
            public List<Map> Changes, Prior;
            public int Parent;
            public bool Confirm;
        }

        readonly Dictionary<string, MemberPlan> memberPlans = new Dictionary<string, MemberPlan>();
        const string RemoveVerbs = "移除|移出|踢出|踢掉|删除|请出|移走|踢|remove|kick";
        const string InviteVerbs = @"邀请|新建|创建|招募|添加|新增|拉入|拉进来?|拉上|拉来|叫上|叫来|加入|加上|请来|请进|拉(?!取)|叫|喊|找|加|(?<![a-z])(?:invite|add|bring)\b";
        const string Courtesy = @"^(?:(?:请你|请帮我|麻烦你|麻烦|帮我|帮忙|给我|替我|能否|能不能|可以|可不可以|先|分别|现在|请(?!出|来|进))\s*)+";
        static readonly Regex MemberVerb = new Regex(@"^(?:(?<remove>" +
            RemoveVerbs + @")|(?<invite>" + InviteVerbs + @"))\s*[:：]?\s*", RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(100));

        static string MemberPhrase(string part)
        {
            string text = Regex.Replace(part.Trim().Trim('：', ':').Trim(), Courtesy, "", RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(80));
            text = Regex.Replace(text, @"(?:一下|吧|呀|啊|嘛|吗|可以吗|谢谢|[？?。.!！])+$", "").Trim();
            // Normalize 把 X 拉进来 and X 加入房间 before resolving the exact
            // profile. Unknown words, negations and examples are never dropped.
            var after = Regex.Match(text, @"^(?:(?:把|将|让)\s*)?(?<target>.+?)\s*(?<verb>拉进来|拉进(?:这个|当前|本)?(?:房间|群聊|群)|加进来|加到(?:这个|当前|本)?(?:房间|群聊|群)|加入(?:这个|当前|本)?(?:房间|群聊|群)|叫进来|请进来|进群|踢出去|移出房间|踢出群|移除|踢掉|移走|请出去)$",
                RegexOptions.None, TimeSpan.FromMilliseconds(80));
            if (after.Success && !MemberVerb.IsMatch(text))
                text = (Regex.IsMatch(after.Groups["verb"].Value, "^(踢|移|请出)") ? "移除 " : "邀请 ") + after.Groups["target"].Value;
            return text;
        }

        static string MemberTitle(string name)
        {
            var member = MemberId.Parse(name);
            return member.Title + " · " + (GeminiModel.Find(member.Model) == null ?
                (member.Effort == "xhigh" ? "XHigh" : member.Subtitle) : GeminiModel.EffortLabel(member.Effort));
        }

        static string MemberKey(string value)
        {
            string key = Regex.Replace(value.ToLowerInvariant(), @"[\s·()（）@＠_\-]+", "");
            if (key.EndsWith("mid", StringComparison.Ordinal)) key = key.Substring(0, key.Length - 3) + "medium";
            if (key.EndsWith("middle", StringComparison.Ordinal)) key = key.Substring(0, key.Length - 6) + "medium";
            if (key.EndsWith("extra", StringComparison.Ordinal)) key = key.Substring(0, key.Length - 5) + "xhigh";
            key = Regex.Replace(key, "(?:超高|极高)(?:强度|档)?$", "xhigh");
            key = Regex.Replace(key, "高(?:强度|档)?$", "high");
            key = Regex.Replace(key, "中(?:等)?(?:强度|档)?$", "medium");
            key = Regex.Replace(key, "低(?:强度|档)?$", "low");
            return key;
        }

        static IEnumerable<string> MemberKeys(string profile)
        {
            var member = MemberId.Parse(profile);
            string title = MemberKey(member.Title + member.Effort);
            string shortName = Regex.Replace(title, "^(?:gpt|gemini)", "");
            yield return MemberKey(profile);
            yield return title;
            yield return shortName;
            string bare = Regex.Replace(shortName, @"^\d+(?:\.\d+)*", "");
            if (bare != MemberKey(member.Effort)) yield return bare;
        }

        static bool MatchesMember(string profile, string key)
        {
            return MemberKeys(profile).Contains(key);
        }

        // Only known members and catalog choices qualify. In particular,
        // short names are accepted only when the full profile is unique.
        IEnumerable<Map> MemberOptions(string operation, Map catalog)
        {
            if (operation == "remove")
            {
                foreach (var row in db.Query("SELECT name,created_at FROM agents WHERE removed_at IS NULL AND name<>'web'"))
                {
                    string profile = names.Display(row.Text("name"));
                    try { MemberId.Parse(profile); }
                    catch (ArgumentException) { continue; }
                    yield return new Map { { "op", operation }, { "profile", profile }, { "joined", row["created_at"] } };
                }
                yield break;
            }
            foreach (string client in new[] { "codex", "antigravity" })
            {
                if (operation == "existing")
                {
                    var rows = catalog.Rows(client + "_threads");
                    if (client == "codex") rows = rows.Concat(catalog.Rows("other_threads"));
                    foreach (var thread in rows)
                    {
                        thread["op"] = "invite";
                        thread["client"] = client;
                        thread["mode"] = "existing";
                        thread["target"] = thread["id"];
                        yield return thread;
                    }
                    continue;
                }
                foreach (var model in catalog.Rows(client))
                    foreach (string effort in (string[])model["efforts"])
                    {
                        MemberId member;
                        try { member = MemberId.Create(model.Text("model"), effort); }
                        catch (ArgumentException) { continue; }
                        yield return new Map { { "op", "invite" }, { "profile", member.Name },
                            { "client", client }, { "mode", "new" }, { "review", client == "antigravity" ? "auto" : "" } };
                    }
            }
        }

        // Keep each optional assignment attached to a single, explicit
        // invitation. Do not split the words "研究和复核" into new members.
        sealed class MemberClause
        {
            public string Target, Note;
        }

        static IEnumerable<MemberClause> MemberClauses(string request)
        {
            const string separators = @"[，,、]+|以及|还有|然后|同时|再|并且|并|和|及|\band\b";
            const string next = @"[;；。！!\r\n]+|(?:" + separators + @")\s*(?=(?:再|请|然后|同时)?(?:"
                + InviteVerbs + "|" + RemoveVerbs + "))";
            foreach (string clause in Regex.Split(request.Trim(), next, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)))
            {
                var duty = Regex.Match(clause,
                    @"[，,\s]*(?:让[他她它]|由[他她它]|让其|由其|请其|来)?\s*(?:负责|分工|职责)\s*(?:是|为)?\s*[:：]?\s*(?<value>.*)$",
                    RegexOptions.None, TimeSpan.FromMilliseconds(100));
                var target = duty.Success ? clause.Substring(0, duty.Index) : clause;
                string note = duty.Success ? duty.Groups["value"].Value.Trim() : "";
                var parts = Regex.Split(target, separators, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100))
                    .Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                if (duty.Success)
                {
                    if (note.Length == 0 || note.Length > 240 || note.Contains('\0'))
                        throw new ArgumentException("请用 1–240 字说明受邀成员负责什么。");
                    if (parts.Count != 1)
                        throw new ArgumentException("请分行写每位成员的邀请和职责，例如“邀请 Carbon High，负责资料核对”。");
                }
                foreach (string part in parts) yield return new MemberClause { Target = part, Note = note };
            }
        }

        List<Map> ParseMembers(string body, Map catalog)
        {
            string request = MemberId.Mention.Replace(body, m => Paths.Same(m.Groups[1].Value, CodexLink.Admin) ? " " : m.Value);
            string operation = "";
            var changes = new List<Map>();
            var profiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var clause in MemberClauses(request))
            {
                string target = MemberPhrase(clause.Target);
                if (target.Length == 0)
                {
                    if (clause.Note.Length > 0) throw new ArgumentException("请写明分工对应的受邀成员。");
                    continue;
                }
                var verb = MemberVerb.Match(target);
                if (verb.Success)
                {
                    operation = verb.Groups["remove"].Success ? "remove" : "new";
                    target = target.Substring(verb.Length).Trim();
                }
                if (operation == "") throw new ArgumentException("未确定你要添加还是移除哪位成员。");
                if (operation != "remove" && Regex.IsMatch(target, @"已有|现有|existing", RegexOptions.IgnoreCase))
                    operation = "existing";
                else if (operation == "existing" && target.StartsWith("新建")) operation = "new";
                target = Regex.Replace(target,
                    @"^(?:(?:现在的|当前的|现有的?|已有的?|原来的|房间里的|这个|那个|分别|新建|一下|[一1]?[个名位]|普通|智能体|成员|对话|模型|existing|an?\b|new\b|agent\b)\s*)+",
                    "", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                target = Regex.Replace(target, @"(?:\s*(?:加入(?:当前|这个|本)?(?:房间|群聊|群)?|(?:进|到)(?:当前|这个|本)?(?:房间|群聊|群)(?:里|来)?|进来|过来|入群|入房|来帮忙|来|智能体|成员|对话|模型|的|agent\b|in\b))+$",
                    "", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)).Trim().TrimEnd('.');
                string key = MemberKey(target);
                if (key.Length < 2) throw new ArgumentException("请补全每位成员的模型和强度。");
                var options = MemberOptions(operation, catalog).ToList();
                var matches = options.Where(c => MatchesMember(c.Text("profile"), key)).Take(2).ToList();
                if (matches.Count == 0)
                {
                    var choices = options.Where(c => MatchesMember(c.Text("profile"), key + MemberId.Parse(c.Text("profile")).Effort)).ToList();
                    if (choices.Count == 1) matches = choices;
                    else if (choices.Count > 1)
                        throw new ArgumentException("「" + Short(target, 48) + "」有多个选项，请补充强度或版本。" +
                            string.Join("、", choices.Take(8).Select(c => MemberTitle(c.Text("profile")))));
                }
                if (matches.Count > 1) throw new ArgumentException("匹配到多个目标，请写完整模型名，或从成员页选择已有对话。");
                if (matches.Count == 0)
                {
                    string hint = operation == "remove" ? "没有找到这位普通成员。" :
                        catalog.Text("error") != "" && !Regex.IsMatch(key, @"^(?:gemini|carbon|helium|hydrogen|neon)") ? catalog.Text("error") :
                        operation == "existing" ? "没有匹配的已登记对话，可在成员页选择已有智能体。" :
                        "当前模型列表中没有匹配的模型和强度。";
                    throw new ArgumentException(hint + "请核对「" + Short(target, 65) + "」。");
                }
                var change = matches[0];
                if (clause.Note.Length > 0)
                {
                    if (operation == "remove") throw new ArgumentException("职责说明只用于邀请成员。");
                    change["note"] = clause.Note;
                }
                if (!profiles.Add(change.Text("profile"))) throw new ArgumentException("同一成员只能在本次清单中出现一次。");
                changes.Add(change);
                if (changes.Count > 6) throw new ArgumentException("一条消息最多管理 6 位成员。");
            }
            if (changes.Count == 0) throw new ArgumentException("请写清模型和强度。");
            return changes;
        }

        void ValidateMembers(List<Map> changes)
        {
            foreach (var change in changes)
            {
                AuthorizeChange(change);
                if (change.Flag("lookup"))
                {
                    if (changes.Count != 1 || change.Text("op") != "invite" || change.Text("mode") != "existing" ||
                        change.Text("client") != "codex" || !CodexWorkspace.IsControl(change.Text("workspace")) ||
                        (change.Text("title") == "" && change.Text("target") == "") || change.Flag("replace"))
                        throw new InvalidOperationException("远程查询只能对应一项明确的已有对话邀请。");
                    continue;
                }
                if (change.Text("op") == "dispatch") { CheckDispatch(change); continue; }
                string profile = change.Text("profile");
                if (change.Text("op") == "remove")
                {
                    string login = names.Login(profile);
                    if (Paths.Same(login, "web") || Paths.Same(login, CodexLink.Admin) || Paths.Same(login, "AntigravityRoomAdmin") ||
                        db.One("SELECT name FROM agents WHERE name=? AND created_at=? AND removed_at IS NULL", login, change["joined"]) == null)
                        throw new InvalidOperationException("成员名单已变化，请重新确认移除对象。");
                    if (db.One("SELECT id FROM room_jobs WHERE profile=? AND category='invite' AND ended=0", profile) != null)
                        throw new InvalidOperationException("该成员还有未处理完的邀请，请先在成员页查看。");
                }
                else
                {
                    if (change.Text("mode") == "existing" && change.Flag("replace") != ReplacesMember(profile, change.Text("target")))
                        throw new InvalidOperationException("成员绑定已变化，请重新核对目标。");
                    CheckInvitation(change.Text("client"), change.Text("mode"), profile, change.Text("target"), change.Text("review"));
                }
            }
        }

        // Until RoomAdmin responds, the queue contains one members job and
        // no individual invitations yet. Two tabs must not send it twice.
        void CheckPendingInvitations(List<Map> changes)
        {
            var requested = new HashSet<string>(changes.Where(c => c.Text("mode") == "new")
                .Select(c => c.Text("profile")), StringComparer.OrdinalIgnoreCase);
            if (requested.Count == 0) return;
            foreach (var pending in db.Query("SELECT note FROM room_jobs WHERE category='members' AND ended=0"))
                foreach (var item in MemberChanges(pending))
                    if (item.Text("op") == "invite" && requested.Contains(item.Text("profile")))
                        throw new InvalidOperationException(MemberTitle(item.Text("profile")) + " 的邀请已交给 RoomAdmin，正在等待处理。");
        }

        static string ActionSummary(Map change)
        {
            if (change.Flag("lookup"))
                return "请 RoomAdmin 在 " + change.Text("host") + " / " + change.Text("project") + " 查找「" +
                    Short(change.Text("title") == "" ? change.Text("target") : change.Text("title"), 85) +
                    "」，只邀请唯一精确匹配的已有对话，不替换成员" +
                    (change.Text("note") == "" ? "" : "，负责" + change.Text("note"));
            string profile = MemberTitle(change.Text("profile"));
            if (change.Text("op") == "dispatch")
                return "把任务 #" + change.Number("task_id") + "「" + Short(change.Text("title"), 70) + "」派给 " + profile;
            if (change.Text("op") == "remove") return "移除 " + profile;
            return (change.Text("mode") == "existing" ? "邀请 " + ConversationLabel(change) + " · " : "新建并邀请 ") +
                profile + (change.Text("review") == "auto" ? "（Auto）" : "") +
                (change.Flag("replace") ? "（替换现有绑定）" : "") +
                (change.Text("note") == "" ? "" : "，负责" + change.Text("note"));
        }

        static Map BlockedInvitation(string reason)
        {
            return new Map { { "blocked", true }, { "hint", reason } };
        }

        Map PreviewMemberPlan(Map request)
        {
            string body = Required(request, "body", 8000);
            int parent = request.Number("reply_to");
            if (body.Length > 1800)
                return BlockedInvitation("管理操作最多 1800 字。请精简背景，保留成员名单、强度和职责。");
            if (!MemberId.Mention.Matches(body).Cast<Match>().Any(m => Paths.Same(m.Groups[1].Value, CodexLink.Admin)))
                return new Map { { "hint", "请在一条 @RoomAdmin 消息中说明要操作的成员或任务。" } };
            List<Map> prior;
            Map dispatch;
            CodexLink pinned;
            int generation;
            lock (sync)
            {
                RequireAdmin();
                pinned = link;
                generation = projectGeneration;
                prior = InvitationHistory(body, parent);
                dispatch = DispatchIntent(AdminText(body));
            }
            var messages = prior.Select(r => AdminText(r.Text("body"))).Concat(new[] { AdminText(body) }).ToList();
            string command = WithoutSshPreference(string.Join("\n", messages.Select(InstructionPart)));
            if (Regex.IsMatch(command, @"(?:暂不|不要|无需|还没|别(?:再|去)?(?:拉|请|加|邀|移|派)|不用|取消|禁止|不允许|不想|不同意|do\s+not|don't|cancel)", RegexOptions.IgnoreCase))
                return new Map { { "hint", "未安排操作，将按普通管理消息处理。" } };
            string targets = dispatch == null ? ModelInvitation(messages[0]) : null;
            if (targets != null && messages.Skip(1).Any(m => !TeamConfirmation.IsMatch(m)))
                return BlockedInvitation("这次补充不只是确认。请在一条消息里说明调整后的型号、强度和分工。");
            if (targets != null && Regex.IsMatch(messages[0], @"(?:举例|例如[：:]|举个例子|仅供参考|不执行|暂缓|先别|别加|不拉|不邀|二选一|任选|\x60{3}|(?:怎么|如何|为什么|为何)\s*(?:邀请|新建|创建|招募|拉))"))
                return new Map { { "hint", "未确定要执行的邀请清单，将按普通管理消息处理。" } };
            bool invites = targets != null || (dispatch == null && Regex.IsMatch(command, InviteVerbs + "|" + InviteIntent, RegexOptions.IgnoreCase));
            bool external = targets == null && invites && (NamedRequest(command) || Regex.IsMatch(command, "已有|现有|existing", RegexOptions.IgnoreCase));
            // No drafts are sent to clients. Look up authorized metadata
            // outside the room lock, then recheck grants and binding.
            var host = HostName.Matches(command).Cast<Match>().Select(m => m.Groups["name"].Value.Trim()).LastOrDefault();
            string qualifiers = QuotedName.Replace(command, " ");
            if (host == null && !Regex.IsMatch(qualifiers, @"远程|远端|remote|ssh", RegexOptions.IgnoreCase) &&
                Regex.IsMatch(qualifiers, @"本地|本机|local\b|antigravity|gemini|carbon|neon|helium|hydrogen", RegexOptions.IgnoreCase)) host = "";
            bool ssh = Regex.IsMatch(qualifiers, @"(?<![a-z0-9_.-])ssh(?![a-z0-9_.-])", RegexOptions.IgnoreCase);
            Map catalog = invites ? InvitationCatalog(external, request.Flag("refresh") && targets != null, host, false, ssh,
                modelsOnly: targets != null) : null;
            lock (sync)
            {
                if (closed || link == null || link != pinned || generation != projectGeneration || (invites && CatalogFor(catalog.Text("session")) != catalog))
                    throw new InvalidOperationException("管理组或权限已更改，请重新确认。");
                List<Map> changes;
                string common = "";
                var matches = external ? NamedInvites(messages, catalog) : null;
                if (matches != null)
                {
                    string choice = request.Text("choice");
                    if (choice != "")
                    {
                        matches = matches.Where(t => t.Text("id") == choice && t.Text("workspace") == request.Text("workspace") &&
                            t.Text("client") == request.Text("client")).ToList();
                        if (matches.Count != 1) throw new ArgumentException("所选对话已经变化，请重新选择。");
                        matches[0]["selected"] = true;
                    }
                    if (matches.Count != 1 || (choice == "" && matches[0].Flag("choose")))
                        return new Map { { "hint", matches.Count > 1 ? "找到多个匹配的对话，请点选要邀请的那一个。" :
                            "请点选目标对话，部分主机未连接或未明确指定标题。" },
                            { "choices", matches.Select(t => new { id = t.Text("id"), workspace = t.Text("workspace"),
                                client = t.Text("client"), label = ConversationLabel(t) + " · " + MemberTitle(t.Text("profile")) +
                                    " · " + Short(t.Text("id"), 8) }).ToArray() } };
                    changes = matches;
                }
                else if (dispatch != null) changes = new List<Map> { dispatch };
                else if (targets != null)
                {
                    try
                    {
                        changes = ParseModelInvitations(targets, catalog, out common);
                        CheckTeamCount(messages.Skip(1), changes.Count);
                    }
                    catch (ArgumentException error) { return BlockedInvitation(error.Message); }
                }
                else changes = ParseMembers(messages[0], catalog);
                try
                {
                    foreach (var change in changes.Where(c => c.Text("mode") == "existing" && !c.Flag("lookup")))
                    {
                        if (CodexBridge.Automatic(change.Text("workspace")))
                            change["profile"] = RemoteMember(MemberId.Parse(change.Text("profile")), change.Text("target")).Name;
                        change["replace"] = ReplacesMember(change.Text("profile"), change.Text("target"));
                    }
                    ValidateMembers(changes);
                    CheckPendingInvitations(changes);
                }
                catch (InvalidOperationException error)
                {
                    if (targets == null) throw;
                    return BlockedInvitation(error.Message);
                }
                bool confirm = changes.Any(c => c.Text("op") == "remove" || c.Flag("replace") || c.Flag("repeat") ||
                    (c.Text("op") == "dispatch" && c.Text("owner") != "" && !Paths.Same(c.Text("owner"), c.Text("profile"))));
                long now = Shared.Now;
                foreach (string id in memberPlans.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray()) memberPlans.Remove(id);
                if (memberPlans.Count >= 64) memberPlans.Remove(memberPlans.OrderBy(p => p.Value.Until).First().Key);
                string key = Guid.NewGuid().ToString("N");
                memberPlans[key] = new MemberPlan { Until = now + 600000, Body = body, Binding = link, Changes = changes,
                    Parent = parent, Prior = prior, Confirm = confirm };
                string summary = string.Join("，", changes.Select(ActionSummary));
                if (changes.Any(c => c.Text("op") == "invite"))
                    summary += "。入房后会问候并同步分工，使用模型额度。";
                if (changes.Any(c => CodexBridge.Automatic(c.Text("workspace"))))
                    summary += "确认后由服务器监听器核对并登记原对话。邀请、交接及后续派发使用同一连接。同模型成员保留，新成员优先用可用短标题作别名。";
                else if (changes.Any(c => CodexWorkspace.IsControl(c.Text("workspace"))))
                    summary += "邀请可通过 Codex Remote Control 完成。后续指令、引用、交接和任务摘要需要远程监听器或桌面直连工具，普通消息不经 RoomAdmin 转发。";
                if (dispatch != null) summary += "。将发送卡片内容和原始引用，使用模型额度。";
                var result = new Map { { "plan", key }, { "summary", summary }, { "confirm", confirm } };
                if (changes.All(c => c.Text("mode") == "new"))
                {
                    result["new_members"] = changes.Select(c => new {
                        title = MemberTitle(c.Text("profile")), auto = c.Text("review") == "auto",
                        duty = common == "" ? c.Text("note") : c.Text("note") == common ? "" :
                            c.Text("note").Substring(0, c.Text("note").Length - common.Length - 1)
                    }).ToArray();
                    result["common_duty"] = common;
                    if (prior.Count > 0) result["original"] = prior[0]["id"];
                }
                return result;
            }
        }

        Map SubmitMemberPlan(Map message, string key, bool confirmed)
        {
            MemberPlan plan;
            if (!memberPlans.TryGetValue(key, out plan) || plan.Binding != link || plan.Until < Shared.Now ||
                message.Text("agent") != "web" || message.Text("body") != plan.Body || message.Number("reply_to") != plan.Parent)
                throw new InvalidOperationException("操作预览已过期或消息发生变化，请重新核对后发送。");
            if (plan.Confirm && !confirmed) throw new InvalidOperationException("请确认移除、替换或再次派发操作。");
            ValidateMembers(plan.Changes);
            CheckPendingInvitations(plan.Changes);
            memberPlans.Remove(key);
            int rights = plan.Changes.Aggregate(0, (mask, change) => mask | RequiredRights(change));
            return Enqueue("members", message.Number("id"), "codex", plan.Changes.Any(c => c.Flag("lookup")) ? "lookup" : "", "", "",
                Shared.Json(new { changes = plan.Changes, prior = plan.Prior }), rights);
        }

        static List<Map> MemberChanges(Map job)
        {
            return Map.Parse(job.Text("note")).Rows("changes").ToList();
        }

        void ApplyMemberPlan(Map job)
        {
            var changes = MemberChanges(job);
            var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lines = new List<string>();
            try
            {
                if (changes.Any(c => c.Flag("lookup"))) changes = ResolveLookup(job, changes);
                Atomic(() => {
                    ValidateMembers(changes);
                    if (changes.Any(c => c.Text("op") == "invite" && c.Text("client") == "codex" && c.Text("mode") == "new"))
                        NewCodexDirectories(job);
                    foreach (var change in changes)
                    {
                        string profile = change.Text("profile"), title = MemberTitle(profile);
                        if (change.Text("op") == "dispatch")
                        {
                            BoardTask("task.dispatch", new Map { { "id", change["task_id"] }, { "version", change["version"] },
                                { "assignee", profile }, { "contact", change["contact"] },
                                { "work_binding", change.Text("work_binding") } }, new Map());
                            lines.Add("已向 " + title + " 派发任务 #" + change.Number("task_id") + "。");
                            continue;
                        }
                        if (change.Text("op") == "remove")
                        {
                            string login = names.Login(profile);
                            long now = Shared.Now;
                            db.Query("UPDATE agents SET removed_at=? WHERE name=?", now, login);
                            db.Query("DELETE FROM room_channels WHERE reader=?", login);
                            db.Query("DELETE FROM room_workdirs WHERE reader=?", login);
                            db.Query("DELETE FROM room_introductions WHERE reader=?", login);
                            db.Query("DELETE FROM room_responsibilities WHERE reader=?", login);
                            db.Query("DELETE FROM room_task_seen WHERE reader=?", login);
                            db.Query("UPDATE claims SET released_at=? WHERE agent=? AND released_at IS NULL", now, login);
                            db.Query("UPDATE tasks SET owner=NULL,updated_at=? WHERE owner=? AND state<>'done'", now, login);
                            removed.Add(login);
                            lines.Add("已移除 " + title + "。");
                            continue;
                        }
                        string client = change.Text("client");
                        string workspace = PinProject(change, profile);
                        var invite = Enqueue("invite", job.Number("source"), client, change.Text("mode"), profile,
                            change.Text("target"), change.Text("note"), RequiredRights(change), change.Text("review"), workspace);
                        Stage(invite, client == "codex" ? "codex_ready" : "forwarded", "成员变更已通过，等待发送邀请");
                        lines.Add((change.Text("mode") == "new" ? "已安排新建并邀请 " : "已安排邀请 ") + title + "，等待成员入房。");
                    }
                    Finish(job, "done", string.Join("\n", lines));
                });
            }
            catch (InvalidOperationException error)
            {
                Finish(job, "failed", "没有执行本次管理操作。" + Short(error.Message, 180));
                return;
            }
            foreach (string login in removed) memberSignals.Remove(login);
            // Retire only affected jobs, without launching another queued
            // turn for the removed channel in between.
            scheduling = true;
            try
            {
                foreach (var session in queuedDiscussions.Concat(activeDiscussions.Values).ToArray())
                    if (session.Members.Any(m => removed.Contains(m.Text("reader"))))
                    {
                        var affected = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0", session.Id);
                        if (affected != null) Finish(affected, "cancelled", "成员已移出，已停止后续投递。");
                    }
            }
            finally { scheduling = false; }
            BeginNextDiscussion();
            ClearCatalog();
            delegateReady.Set();
        }
    }
}
