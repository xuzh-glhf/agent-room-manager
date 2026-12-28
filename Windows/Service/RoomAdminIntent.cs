using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        const string InviteIntent = @"邀请|新建|创建|招募|新增|添加|拉进|拉入|拉到|拉上|叫上|叫来|加入|进群|入群|请进|接入|invite|bring|拉(?!取)";
        const string TaskIntent = @"派给|派发|分配给|交给|指派|转交给|让.{1,90}(?:执行|处理|接手)|assign|dispatch";
        static readonly Regex QuotedName = new Regex(@"[""“「『《‘'](?<value>[^""”」』》’'\r\n]{1,240})[""”」』》’']");
        static readonly Regex ProjectName = new Regex(@"(?:项目|工作区|project)\s*(?:名称|名|是|叫|为)?\s*[:：]?\s*[""“「『《‘'](?<name>[^""”」』》’'\r\n]{1,160})[""”」』》’']", RegexOptions.IgnoreCase);
        static readonly Regex HostName = new Regex(@"(?:远程主机|远端主机|SSH(?:\s*主机)?|主机|host)\s*[:：]?\s*(?:[""“「『《‘'](?<name>[A-Za-z0-9][A-Za-z0-9_.-]{0,99})[""”」』》’']|(?<name>[A-Za-z0-9][A-Za-z0-9_.-]{0,99})(?![A-Za-z0-9_.-]))", RegexOptions.IgnoreCase);
        static readonly Regex PlainProject = new Regex(@"(?:项目|工作区|project)\s*(?!对话|会话|窗口|中|下|里)(?<name>[\p{L}0-9_. -]{1,100}?)(?=中的?|里的?|下的?|[/\\]|的(?:对话|会话|窗口|[""“「『《‘']))", RegexOptions.IgnoreCase);
        static readonly Regex ThreadId = new Regex(@"\b[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\b");
        static readonly Regex Followup = new Regex(@"^(?:确认|确定|没错|就是|是的|对[，,。！!\s]|(?:本机|本地|远程|另一个|那个)?(?:项目|工作区|对话)|链接|编号|id\b|选择|选第|用第|没有\s*id|我没.{0,3}id|是[「“""])", RegexOptions.IgnoreCase);

        static string AdminText(string body)
        {
            return MemberId.Mention.Replace(body, m => Paths.Same(m.Groups[1].Value, CodexLink.Admin) ? " " : m.Value)
                .Trim().TrimStart('，', ',', ':', '：').Trim();
        }

        // Resolve only the user's side of an unfinished, verified admin reply
        // chain. Never use assistant guesses, arbitrary quotes or attachments.
        List<Map> InvitationHistory(string body, int parent)
        {
            var prior = new List<Map>();
            string current = AdminText(body);
            if (!TeamConfirmation.IsMatch(current) && (!Followup.IsMatch(current) || ModelInvitation(current) != null)) return prior;
            if (parent <= 0)
            {
                var last = db.One("SELECT id,agent FROM messages ORDER BY id DESC LIMIT 1");
                if (last == null || last.Text("agent") != CodexLink.Admin) return prior;
                parent = last.Number("id");
            }
            for (int i = 0; i < 6 && parent > 0; i++)
            {
                var row = db.One(@"SELECT u.id,u.body,u.reply_to FROM messages a
                    JOIN messages u ON u.id=a.reply_to JOIN room_jobs j ON j.source=u.id
                    WHERE a.id=? AND a.agent=? AND u.agent='web' AND j.category='mention'
                    AND j.stage IN ('done','declined') AND j.ended=1 AND a.created_at>=?
                    AND NOT EXISTS(SELECT 1 FROM room_jobs applied WHERE applied.source=u.id AND applied.category='members')",
                    parent, CodexLink.Admin, Shared.Now - 24 * 60 * 60 * 1000);
                if (row == null || row.Text("body").Length > 1800) break;
                var text = AdminText(row.Text("body"));
                prior.Insert(0, new Map { { "id", row["id"] }, { "body", row["body"] } });
                if (!TeamConfirmation.IsMatch(text))
                {
                    if (ModelInvitation(text) != null || (Regex.IsMatch(text, InviteIntent, RegexOptions.IgnoreCase) && !Followup.IsMatch(text)))
                        return prior;
                    if (!Followup.IsMatch(text)) break;
                }
                parent = row.Number("reply_to");
            }
            prior.Clear();
            return prior;
        }

        static string InstructionPart(string text)
        {
            // A duty may mention other projects and people, but it does not
            // select a conversation, authorize another action or erase limits.
            var match = Regex.Match(text, @"[，,。；;\s]+(?:[他她它]的|其|让[他她它]|由[他她它])?(?:职责|分工|负责)");
            return match.Success ? text.Substring(0, match.Index) : text;
        }

        // A transport preference is independent of an instruction not to
        // invite. Never probe an alias just because a user ruled SSH out.
        static string WithoutSshPreference(string text)
        {
            return Regex.Replace(text, @"(?:不要|无需|不用|不需要|不|别)(?:再)?\s*(?:依赖|通过|使用|用|走|配置)?\s*ssh(?![A-Za-z0-9_.-])", " ", RegexOptions.IgnoreCase);
        }

        static string ShortRole(string text)
        {
            var match = Regex.Match(text, @"(?:职责|分工|负责)\s*(?:是|为)?\s*[:：]?\s*(?<note>[\s\S]+)$");
            if (!match.Success) return "";
            string role = match.Groups["note"].Value.Trim();
            if (role.Length > 240 || role.Contains('\0'))
                throw new ArgumentException("请把职责说明缩短到 240 字以内。");
            return role;
        }

        static bool NamedRequest(string text)
        {
            return Regex.IsMatch(text, InviteIntent, RegexOptions.IgnoreCase) &&
                (QuotedName.IsMatch(text) || ThreadId.IsMatch(text) ||
                Regex.IsMatch(text, @"对话|会话|窗口|项目|工作区|拉进本群|拉进群|接入|thread|project", RegexOptions.IgnoreCase));
        }

        static string ConversationLabel(Map target)
        {
            string project = target.Text("project");
            return (target.Flag("remote") ? "远程 " + target.Text("host_display", target.Text("host")) + " · " : "") +
                (project == "" ? "" : project + " / ") + "「" + Short(target.Text("title"), 85) + "」";
        }

        // One explicit, existing conversation. A title never silently becomes a
        // request to create a model with a similar name.
        List<Map> NamedInvites(List<string> messages, Map catalog)
        {
            string text = WithoutSshPreference(string.Join("\n", messages.Select(InstructionPart)));
            if (!NamedRequest(text)) return null;
            var project = ProjectName.Matches(text).Cast<Match>().Select(m => m.Groups["name"].Value.Trim()).LastOrDefault();
            if (project == null) project = PlainProject.Matches(text).Cast<Match>().Select(m => m.Groups["name"].Value.Trim()).LastOrDefault();
            string host = HostName.Matches(text).Cast<Match>().Select(m => m.Groups["name"].Value.Trim()).LastOrDefault();
            var namesInText = QuotedName.Matches(text).Cast<Match>().Select(m => m.Groups["value"].Value.Trim())
                .Where(t => t != "" && !Paths.Same(t, project) && !Paths.Same(t, host)).ToList();
            string scope = QuotedName.Replace(text, " ");
            bool remote = host != null || Regex.IsMatch(scope, @"远程|远端|remote|ssh", RegexOptions.IgnoreCase);
            string id = ThreadId.Matches(text).Cast<Match>().Select(m => m.Value).LastOrDefault() ?? "";
            if (!Allows(InviteMembers)) throw new InvalidOperationException("邀请成员已关闭，请在成员页的管理权限中开启。");
            if (remote && !Allows(OtherProjects | RemoteProjects))
                throw new InvalidOperationException("远程邀请已关闭，请在成员页的管理权限中开启。");
            var candidates = new List<Map>();
            foreach (string client in new[] { "codex", "antigravity" })
            {
                var rows = catalog.Rows(client + "_threads");
                if (client == "codex") rows = rows.Concat(catalog.Rows("other_threads")).Concat(catalog.Rows("directory_threads"));
                foreach (var thread in rows)
                {
                    if (remote && !thread.Flag("remote")) continue;
                    if (catalog.Flag("includes_ssh") && !thread.Text("workspace").StartsWith("ssh:", StringComparison.Ordinal)) continue;
                    if (host != null && !Paths.Same(host, thread.Text("host")) && !Paths.Same(host, thread.Text("host_display"))) continue;
                    if (project != null && !Paths.Same(thread.Text("project"), project) &&
                        !Paths.Same(thread.Text("root"), project)) continue;
                    thread["op"] = "invite";
                    thread["mode"] = "existing";
                    thread["client"] = client;
                    thread["target"] = thread.Text("id");
                    candidates.Add(thread);
                }
            }
            if (project == null)
            {
                var limited = candidates.Where(c => c.Text("project").Length >= 2 &&
                    text.IndexOf(c.Text("project"), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (limited.Count > 0) candidates = limited;
            }
            bool local = Regex.IsMatch(scope, @"本地|本机|local\b", RegexOptions.IgnoreCase);
            if (local && !remote) candidates = candidates.Where(c => !c.Flag("remote")).ToList();
            // Prefer the latest explicit title after a clarification. Never
            // resolve a short substring over an exact title.
            var matches = new List<Map>();
            if (id != "") matches = candidates.Where(c => Paths.Same(c.Text("id"), id)).ToList();
            else if (namesInText.Count > 0)
            {
                string latest = namesInText.Last();
                matches = candidates.Where(c => Paths.Same(latest, c.Text("title"))).ToList();
            }
            else
            {
                matches = candidates.Where(c => c.Text("title").Length >= 2 &&
                    text.IndexOf(c.Text("title"), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (matches.Count > 1)
                {
                    int length = matches.Max(c => c.Text("title").Length);
                    matches = matches.Where(c => c.Text("title").Length == length).ToList();
                }
            }
            // A newly created remote conversation may not yet have a cached
            // title. Pin a single *project* now, then resolve a unique exact
            // title from that host after submission, never on a keystroke.
            if (project != null && !local && !catalog.Flag("includes_ssh") && Allows(DirectoryRights) &&
                (id != "" || namesInText.Count > 0) && matches.All(m => m.Flag("directory_only")) &&
                !Regex.IsMatch(scope, @"antigravity|gemini", RegexOptions.IgnoreCase))
            {
                var projects = catalog.Rows("projects").Where(p =>
                    (!remote || p.Flag("remote")) && (host == null || Paths.Same(host, p.Text("host"))) &&
                    (Paths.Same(p.Text("project"), project) || Paths.Same(p.Text("root"), project))).ToList();
                if (projects.Count == 1 && (projects[0].Flag("desktop") || projects[0].Flag("bridge_managed")))
                {
                    var group = projects[0];
                    if (group.Flag("bridge_managed"))
                        throw new InvalidOperationException("监听器目录里没有对应的可邀请对话。请核对服务器状态及对话标题，未通过桌面版转发。");
                    var query = new Map { { "op", "invite" }, { "mode", "existing" }, { "client", "codex" },
                        { "remote", true }, { "lookup", true }, { "workspace", group.Text("project_key") },
                        { "project", group.Text("project") }, { "host", group.Text("host") },
                        { "title", namesInText.LastOrDefault() ?? "" }, { "target", id },
                        { "note", messages.Select(ShortRole).LastOrDefault(s => s.Length > 0) ?? "" } };
                    return new List<Map> { query };
                }
                if (projects.Count > 1 && projects.Any(p => p.Flag("desktop") || p.Flag("bridge_managed")))
                    throw new InvalidOperationException("多个主机有同名项目，请补充主机名，或在成员页选择对应项目。");
            }
            if (matches.Count == 0 && id == "")
            {
                var fragments = namesInText.AsEnumerable().Reverse().Take(1).Where(n => n.Length >= 2);
                foreach (string fragment in fragments)
                {
                    matches = candidates.Where(c => c.Text("title").IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    if (matches.Count > 0) break;
                }
            }
            if (matches.Count == 0 && project != null && namesInText.Count == 0 && id == "" && candidates.Count != 0)
            {
                matches = candidates;
                foreach (var choice in matches) choice["choose"] = true;
            }
            // Cached titles take part in disambiguation, never in plans. A
            // disconnected exact match must not select a different live chat.
            bool offline = matches.RemoveAll(m => m.Flag("directory_only")) != 0;
            if (offline && matches.Count == 0)
                throw new InvalidOperationException("Codex 远程目录中有匹配的对话，尚缺当前项目归属或模型信息。请在成员页同步远程目录再邀请，无需提供对话 ID。");
            if (matches.Count == 0)
            {
                if (project == null && !remote && namesInText.Count == 0 && id == "") return null;
                string reason = catalog.Text("project_errors");
                if (!Allows(OtherProjects)) reason = "本房间的跨项目邀请已关闭。";
                if (catalog.Flag("includes_ssh") && reason == "")
                    reason = "未在指定 SSH 主机中找到目标。通过 Codex 桌面版邀请时，可直接指定远程项目和对话标题。";
                else if (!catalog.Flag("includes_ssh") && remote && project != null && catalog.Rows("projects").Any(p => p.Flag("desktop") &&
                    (Paths.Same(p.Text("project"), project) || Paths.Same(p.Text("root"), project))))
                    reason = "已找到这个 Codex 远程项目，请刷新成员页的对话目录并核对该主机的连接。";
                else if (remote && catalog.Number("remote_count") == 0 && reason == "")
                    reason = "没有发现匹配的 Codex 远程项目。请确认桌面版已连接目标主机。";
                throw new InvalidOperationException("没有找到匹配的已保存对话。" +
                    (reason == "" ? "请核对项目名、对话标题和客户端在线状态。" : reason));
            }
            foreach (var match in matches)
            {
                match["note"] = messages.Select(ShortRole).LastOrDefault(s => s.Length > 0) ?? "";
                if (offline || (catalog.Text("project_errors") != "" && host == null && !local && id == ""))
                    match["choose"] = true;
            }
            return matches;
        }

        // A browser that did not create an inline preview can still submit a
        // clear invitation. An explicit opt-out, a destructive operation or
        // ambiguous match is never silently converted to an approved plan.
        void PrepareAdminRequest(Map request)
        {
            string body = request.Text("body");
            if (!MemberId.Mention.Matches(body).Cast<Match>().Any(m => Paths.Same(m.Groups[1].Value, CodexLink.Admin))) return;
            string text = AdminText(body);
            if (!NamedRequest(InstructionPart(text)) && !Followup.IsMatch(text) && !TeamConfirmation.IsMatch(text) &&
                ModelInvitation(text) == null) return;
            try
            {
                var preview = PreviewMemberPlan(request);
                if (!preview.Flag("confirm") && preview.Text("plan") != "") request["member_plan"] = preview["plan"];
                else request["plan_hint"] = preview.Text("hint", "需要用户明确确认变更。");
            }
            catch (ArgumentException ex) { request["plan_hint"] = ex.Message; }
            catch (InvalidOperationException ex) { request["plan_hint"] = ex.Message; }
        }

        Map DispatchIntent(string text)
        {
            if (!Regex.IsMatch(text, TaskIntent, RegexOptions.IgnoreCase)) return null;
            var ids = Regex.Matches(text, @"(?:(?:任务(?:板|卡)?|卡片|task)\s*(?:#|＃|第)?\s*|[#＃])(\d{1,9})(?!\d)", RegexOptions.IgnoreCase);
            if (ids.Count == 0) return null;
            if (ids.Count != 1) throw new ArgumentException("一次请指定一张已有任务卡和一位执行者。");
            int id = int.Parse(ids[0].Groups[1].Value);
            var card = db.One(TaskColumns + "WHERE t.id=?", id);
            if (card == null) throw new ArgumentException("没有找到任务 #" + id + "。");
            var mentions = MemberId.Mention.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            var recipients = Speakers().Where(m => {
                string name = names.Display(m.Text("reader"));
                if (mentions.Count > 0) return mentions.Any(v => Paths.Same(name, v));
                string canonical = MemberKey(name);
                string shortName = Regex.Replace(canonical, @"^(?:gpt|gemini)(?:\d+(?:\.\d+)*)?", "");
                return text.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (shortName.Length > 3 && MemberKey(text).Contains(shortName));
            }).ToList();
            if (recipients.Count != 1) throw new ArgumentException("请用 @ 点名一位已绑定的执行者，或写明模型和强度。");
            var actor = recipients[0];
            return new Map { { "op", "dispatch" }, { "mode", "dispatch" }, { "client", actor["client"] },
                { "profile", names.Display(actor.Text("reader")) }, { "contact", TaskContact(actor) },
                { "work_binding", WorkBinding(actor, EffectiveWorkPaths(actor)) },
                { "task_id", id }, { "title", card.Text("title") }, { "version", card["version"] },
                { "owner", names.Display(card.Text("owner")) }, { "repeat", card.Number("dispatch_id") > 0 } };
        }
    }
}
