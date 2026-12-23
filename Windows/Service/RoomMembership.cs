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
            public List<Map> Changes;
        }

        readonly Dictionary<string, MemberPlan> memberPlans = new Dictionary<string, MemberPlan>();
        const string RemoveVerbs = "移除|移出|踢出|踢掉|删除|请出|移走|remove|kick";
        const string InviteVerbs = "邀请|新建|添加|新增|拉入|拉进|invite|add";
        static readonly Regex MemberVerb = new Regex(@"^(?:(?:请|麻烦|帮我|帮忙|先|请你|分别|帮我把)\s*)*(?:(?<remove>" +
            RemoveVerbs + @")|(?<invite>" + InviteVerbs + @"))\s*[:：]?\s*", RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(100));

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
            return key;
        }

        static bool MatchesMember(string profile, string key)
        {
            var member = MemberId.Parse(profile);
            string canonical = MemberKey(profile);
            string title = MemberKey(member.Title + member.Effort);
            if (canonical == key || title == key) return true;
            string shortName = Regex.Replace(title, "^(?:gpt|gemini)", "");
            return shortName == key || Regex.Replace(shortName, @"^\d+(?:\.\d+)*", "") == key;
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
                    foreach (var thread in catalog.Rows(client + "_threads"))
                        yield return new Map { { "op", "invite" }, { "profile", thread["profile"] },
                            { "client", client }, { "mode", "existing" }, { "target", thread["id"] },
                            { "title", Short(thread.Text("title"), 65) } };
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

        List<Map> ParseMembers(string body, Map catalog)
        {
            string request = MemberId.Mention.Replace(body, m => Paths.Same(m.Groups[1].Value, CodexLink.Admin) ? " " : m.Value);
            string operation = "";
            var changes = new List<Map>();
            var profiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in Regex.Split(request.Trim(), @"[，,、;；。！!\r\n]+|以及|还有|然后|同时|再|并且|并|和|及|\band\b", RegexOptions.IgnoreCase))
            {
                string target = part.Trim().Trim('：', ':').Trim();
                if (target.Length == 0) continue;
                var verb = MemberVerb.Match(target);
                if (verb.Success)
                {
                    operation = verb.Groups["remove"].Success ? "remove" : "new";
                    target = target.Substring(verb.Length).Trim();
                }
                if (operation == "") throw new ArgumentException("请直接写移除或邀请，并注明模型和强度。");
                if (operation != "remove" && Regex.IsMatch(target, @"已有|现有|existing", RegexOptions.IgnoreCase))
                    operation = "existing";
                else if (operation == "existing" && target.StartsWith("新建")) operation = "new";
                target = Regex.Replace(target,
                    @"^(?:(?:现在的|当前的|现有的?|已有的?|原来的|房间里的|这个|那个|分别|新建|一个|一位|一名|1个|1名|普通|智能体|成员|对话|模型|existing)\s*)+",
                    "", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                target = Regex.Replace(target, @"(?:加入房间|进房间|入群|进群|入房|智能体|成员|对话|吧)[。.]?$", "").Trim().TrimEnd('.');
                string key = MemberKey(target);
                if (key.Length < 2) throw new ArgumentException("请补全每位成员的模型和强度。");
                var matches = MemberOptions(operation, catalog).Where(c => MatchesMember(c.Text("profile"), key)).Take(2).ToList();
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
                else CheckInvitation(change.Text("client"), change.Text("mode"), profile, change.Text("target"), change.Text("review"));
            }
        }

        Map PreviewMemberPlan(Map request)
        {
            string body = Required(request, "body", 8000);
            if (body.Length > 800 || !MemberId.Mention.Matches(body).Cast<Match>().Any(m => Paths.Same(m.Groups[1].Value, CodexLink.Admin)))
                return new Map { { "hint", "请在简短的 @RoomAdmin 消息中单独说明需要邀请或移除的成员。" } };
            // Catalog lookup may contact the local app-server. Never hold the
            // room lock while it runs and never send a draft to the model.
            bool invites = Regex.IsMatch(body, InviteVerbs, RegexOptions.IgnoreCase);
            Map catalog = invites ? InvitationCatalog() : null;
            lock (sync)
            {
                if (closed || link == null || (invites && cachedCatalog != catalog))
                    throw new InvalidOperationException("管理组已更改，请重新确认。");
                var changes = ParseMembers(body, catalog);
                ValidateMembers(changes);
                long now = Shared.Now;
                foreach (string id in memberPlans.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray()) memberPlans.Remove(id);
                if (memberPlans.Count >= 64) memberPlans.Remove(memberPlans.OrderBy(p => p.Value.Until).First().Key);
                string key = Guid.NewGuid().ToString("N");
                memberPlans[key] = new MemberPlan { Until = now + 600000, Body = body, Binding = link, Changes = changes };
                string summary = string.Join("，", changes.Select(c =>
                    (c.Text("op") == "remove" ? "移除 " : c.Text("mode") == "existing" ? "邀请已有对话 " : "新建并邀请 ") +
                    MemberTitle(c.Text("profile")) + (c.Text("mode") == "existing" ? "「" + c.Text("title") + "」" :
                    c.Text("review") == "auto" ? "（Auto）" : "")));
                return new Map { { "plan", key }, { "summary", summary } };
            }
        }

        Map SubmitMemberPlan(Map message, string key)
        {
            MemberPlan plan;
            if (!memberPlans.TryGetValue(key, out plan) || plan.Binding != link || plan.Until < Shared.Now ||
                message.Text("agent") != "web" || message.Text("body") != plan.Body)
                throw new InvalidOperationException("成员变更预览已过期或内容有变化，请重新确认后发送。");
            ValidateMembers(plan.Changes);
            memberPlans.Remove(key);
            foreach (var change in plan.Changes) change.Remove("title");
            return Enqueue("members", message.Number("id"), "codex", "", "", "",
                Shared.Json(new { changes = plan.Changes }), 0);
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
                Atomic(() => {
                    ValidateMembers(changes);
                    foreach (var change in changes)
                    {
                        string profile = change.Text("profile"), title = MemberTitle(profile);
                        if (change.Text("op") == "remove")
                        {
                            string login = names.Login(profile);
                            long now = Shared.Now;
                            db.Query("UPDATE agents SET removed_at=? WHERE name=?", now, login);
                            db.Query("DELETE FROM room_channels WHERE reader=?", login);
                            db.Query("UPDATE claims SET released_at=? WHERE agent=? AND released_at IS NULL", now, login);
                            db.Query("UPDATE tasks SET owner=NULL,updated_at=? WHERE owner=? AND state<>'done'", now, login);
                            removed.Add(login);
                            lines.Add("已移除 " + title + "。");
                            continue;
                        }
                        string client = change.Text("client");
                        var invite = Enqueue("invite", job.Number("source"), client, change.Text("mode"), profile,
                            change.Text("target"), "", 0, change.Text("review"));
                        Stage(invite, client == "codex" ? "codex_ready" : "forwarded", "成员变更已通过，等待发送邀请");
                        lines.Add("已安排邀请 " + title + "，等待确认。");
                    }
                    Finish(job, "done", string.Join("\n", lines));
                });
            }
            catch (InvalidOperationException error)
            {
                Finish(job, "failed", "没有执行这组成员变更。" + Short(error.Message, 180));
                return;
            }
            foreach (string login in removed) memberSignals.Remove(login);
            // Retire affected queues before the active turn so cancelling one
            // cannot accidentally dispatch to a removed member.
            foreach (var session in queuedDiscussions.Concat(new[] { discussion }).ToArray())
                if (session != null && session.Members.Any(m => removed.Contains(m.Text("reader"))))
                    CancelRequest(session.Id);
            ClearCatalog();
            delegateReady.Set();
        }
    }
}
