using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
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

        void ValidateMembers(List<Map> changes)
        {
            ValidateAliases(changes);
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
                if (change.Text("op") == "alias") continue;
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

        static List<Map> MemberChanges(Map job)
        {
            return Map.Parse(job.Text("note")).Rows("changes").ToList();
        }

        void ApplyMemberPlan(Map job, List<Map> resolved = null)
        {
            var changes = resolved ?? MemberChanges(job);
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
                        if (change.Text("op") == "alias")
                        {
                            SaveAlias(new Map { { "name", profile }, { "stamp", change.Text("stamp") },
                                { "alias", change.Text("alias") } });
                            lines.Add(change.Text("alias") == "" ? "已清除 " + title + " 的别名。" :
                                "已将 " + title + " 的别名设为「" + change.Text("alias") + "」。");
                            continue;
                        }
                        if (change.Text("op") == "dispatch")
                        {
                            BoardTask("task.dispatch", new Map { { "id", change["task_id"] }, { "version", change["version"] },
                                { "assignee", profile }, { "contact", change["contact"] },
                                { "instruction", change.Text("instruction") },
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
                            db.Query("DELETE FROM room_workbenches WHERE reader=?", login);
                            db.Query("DELETE FROM room_introductions WHERE reader=?", login);
                            db.Query("DELETE FROM room_responsibilities WHERE reader=?", login);
                            db.Query("DELETE FROM room_task_seen WHERE reader=?", login);
                            db.Query("UPDATE claims SET released_at=? WHERE agent=? AND released_at IS NULL", now, login);
                            db.Query("UPDATE tasks SET owner=NULL,updated_at=? WHERE owner=? AND state<>'done' AND id IN (SELECT task_id FROM room_task_meta WHERE personal_key='')", now, login);
                            removed.Add(login);
                            lines.Add("已移除 " + title + "。");
                            continue;
                        }
                        string client = change.Text("client");
                        string workspace = PinProject(change, profile);
                        var invite = Enqueue("invite", job.Number("source"), client, change.Text("mode"), profile,
                            change.Text("target"), change.Text("note"), RequiredRights(change), change.Text("review"), workspace);
                        SetInvitePreferences(invite, change.Text("alias"), change.Flag("defer"));
                        Stage(invite, client == "codex" ? "codex_ready" : "forwarded", "成员变更已通过，等待发送邀请");
                        lines.Add((change.Text("mode") == "new" ? "已安排新建并邀请 " : "已安排邀请 ") + title +
                            (change.Text("alias") == "" ? "" : "，入房后使用别名「" + change.Text("alias") + "」") +
                            (change.Flag("defer") ? "。先问候，稍后再讨论分工。" : "，等待成员入房。"));
                    }
                    if (removed.Count > 0) ReconcileClientVersion();
                    if (resolved != null) db.Query("UPDATE room_jobs SET mode='applied' WHERE id=?", job["id"]);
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
                foreach (var session in Deliveries().ToArray())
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
