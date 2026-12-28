using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        static bool IsMemberAction(Map action)
        {
            string op = action.Text("op");
            return op == "member.invite" || op == "member.remove" ||
                op == "member.alias" || op == "task.dispatch";
        }

        static int ActionRight(Map action)
        {
            switch (action.Text("op"))
            {
                case "member.invite": case "member.alias": return InviteMembers;
                case "member.remove": return RemoveMembers;
                case "task.dispatch": return DispatchTasks;
                default: throw new InvalidOperationException("无法识别这项管理操作。");
            }
        }

        static void CheckActionFields(Map action)
        {
            string allowed;
            switch (action.Text("op"))
            {
                case "member.invite":
                    if (action.Text("mode") == "new")
                        allowed = "mode model effort client alias note defer";
                    else if (action.Text("mode") == "existing")
                        allowed = "mode title project scope host thread_id client alias note defer";
                    else throw new ArgumentException("请说明是新建成员还是邀请已有对话。");
                    break;
                case "member.alias": allowed = "member alias"; break;
                case "member.remove": allowed = "member"; break;
                case "task.dispatch": allowed = "id member instruction"; break;
                default: throw new ArgumentException("这批管理操作不能一起执行。");
            }
            foreach (var pair in action)
            {
                if (pair.Key == "op") continue;
                if (!allowed.Split(' ').Contains(pair.Key) ||
                    !(pair.Key == "defer" ? pair.Value is bool : pair.Key == "id" ? pair.Value is int :
                        pair.Value is string && ((string)pair.Value).Length <= (pair.Key == "instruction" ? 1600 : 240) &&
                        !((string)pair.Value).Contains('\0')))
                    throw new ArgumentException("RoomAdmin 给出了无效的操作字段，未执行变更。");
            }
            if (action.Text("client") != "" && action.Text("client") != "codex" && action.Text("client") != "antigravity")
                throw new ArgumentException("不支持该客户端。");
            if (action.Text("scope") != "" && action.Text("scope") != "local" && action.Text("scope") != "remote")
                throw new ArgumentException("无法确认对话所在的机器。");
        }

        void CheckActionGrant(Map job, Map action)
        {
            CheckActionFields(action);
            int required = ActionRight(action);
            if (action.Text("scope") == "remote" || action.Text("host") != "") required |= OtherProjects | RemoteProjects;
            if ((job.Number("manage") & policy & required) != required)
                throw new InvalidOperationException("本次消息或房间权限未允许这项管理操作，未执行变更。");
        }

        // Never send drafts to a client. Fetch only the metadata needed by
        // the actual admin result, outside the store lock. Existing targets
        // come from the room directory; the model cannot supply an executable,
        // a workspace key, SSH options, a membership token or a review policy.
        void PrepareActionCatalog(Map job, CodexLink pinned, Map parsed)
        {
            if (job.Text("category") != "mention" || parsed.Text("route") != "local" || parsed.Flag("clarify")) return;
            var actions = parsed.Rows("actions").ToList();
            if (actions.Count == 0 || actions.Count > 6 || !actions.All(IsMemberAction)) return;
            bool external, local;
            lock (sync)
            {
                if (currentReview != job || !Active(job, pinned)) return;
                foreach (var action in actions) CheckActionGrant(job, action);
                var invites = actions.Where(a => a.Text("op") == "member.invite").ToList();
                if (invites.Count == 0) return;
                var existing = invites.Where(a => a.Text("mode") == "existing").ToList();
                if (existing.Count == 0 && invites.All(a => GeminiModel.Find(a.Text("model")) != null)) return;
                external = existing.Count > 0 && (job.Number("manage") & OtherProjects) != 0;
                local = (job.Number("manage") & RemoteProjects) == 0 || existing.All(a => a.Text("scope") == "local");
            }
            var catalog = InvitationCatalog(external, false, local ? "" : null, false, false,
                modelsOnly: !actions.Any(a => a.Text("mode") == "existing"));
            lock (sync)
            {
                if (currentReview != job || !Active(job, pinned)) return;
                if (CatalogFor(catalog.Text("session")) != catalog || projectGeneration != job.Number("generation"))
                    throw new InvalidOperationException("项目或权限在读取目录时已变化。");
                job["action_catalog"] = catalog;
            }
        }

        List<Map> NewInviteOptions(Map action, Map catalog)
        {
            string model = Required(action, "model", 80);
            string effort = action.Text("effort").Trim();
            var gemini = GeminiModel.Find(model);
            if (gemini != null) model = gemini.Name;
            string key = MemberKey(model + " " + effort);
            var candidates = MemberOptions("new", catalog)
                .Where(c => action.Text("client") == "" || c.Text("client") == action.Text("client"))
                .Where(c => effort == "" ? ModelChoiceKeys(c.Text("profile")).Contains(key)
                                         : MatchesMember(c.Text("profile"), key))
                .GroupBy(c => c.Text("profile")).Select(g => g.First()).ToList();
            if (candidates.Count == 0)
            {
                if (gemini == null && catalog.Text("error") != "") throw new InvalidOperationException(catalog.Text("error"));
                throw new ArgumentException("可用模型中没有「" + model + " " + effort + "」。未改用其他型号或强度。");
            }
            return candidates;
        }

        List<Map> ExistingInviteOptions(Map action, Map catalog)
        {
            string project = action.Text("project").Trim(), host = action.Text("host").Trim();
            string title = action.Text("title").Trim(), target = action.Text("thread_id").Trim();
            bool remote = action.Text("scope") == "remote" || host != "";
            bool local = action.Text("scope") == "local";
            if (remote && local) throw new ArgumentException("对话所在的机器有冲突，请说明是本机还是远程主机。");
            Guid threadId;
            if (target != "" && (!Guid.TryParseExact(target, "D", out threadId) || threadId == Guid.Empty))
                throw new ArgumentException("对话标识无效，可以直接告诉我对话标题和项目名。");
            if (title == "" && target == "" && project == "")
                throw new ArgumentException("你要邀请的是哪个项目中的哪条对话？");
            var options = MatchExisting(catalog, project == "" ? null : project, host == "" ? null : host,
                target, title, remote, local, action.Text("client"), action.Text("note"));
            if (options == null || options.Count == 0) throw new ArgumentException("没有找到指定的已有对话。");
            foreach (var option in options.Where(o => !o.Flag("lookup")))
            {
                if (CodexBridge.Automatic(option.Text("workspace")))
                    option["profile"] = RemoteMember(MemberId.Parse(option.Text("profile")), option.Text("target")).Name;
                option["replace"] = ReplacesMember(option.Text("profile"), option.Text("target"));
                option["selected"] = options.Count > 1 || option.Flag("choose");
            }
            return options;
        }

        AliasTarget ActionTarget(Map action)
        {
            string name = Required(action, "member", 96).TrimStart('@', '＠');
            var targets = AliasTargets().Where(a => a.Reader != CodexLink.Admin && a.Reader != "AntigravityRoomAdmin" &&
                (Paths.Same(name, a.Name) || (a.Label != "" && Paths.Same(name, a.Label)))).ToArray();
            if (targets.Length != 1) throw new ArgumentException("找不到唯一的普通成员「" + Short(name, 64) + "」。");
            return targets[0];
        }

        Map DispatchChange(Map job, Map action, AliasTarget target)
        {
            int id = action.Number("id");
            var card = db.One(TaskColumns + "WHERE t.id=? AND v.personal_key=''", id);
            if (card == null || !job.Child("snapshot").Rows("tasks").Any(t =>
                t.Number("id") == id && t.Number("version") == card.Number("version")))
                throw new InvalidOperationException("任务卡未在本次上下文中或已经变化，未派发。");
            var actor = Speakers().SingleOrDefault(a => Paths.Same(a.Text("reader"), target.Reader));
            if (actor == null) throw new InvalidOperationException("该成员尚未关联可接收任务的对话。");
            string work = WorkBinding(actor, EffectiveWorkPaths(actor));
            string contact = TaskContact(actor), original;
            var contacts = (Dictionary<string, string>)job["contacts"];
            if (!contacts.TryGetValue(target.Name, out original) || original != contact + ":" + work)
                throw new InvalidOperationException("任务接收人或工作目录已经变化，未派发。");
            // A delegated constraint must be a verbatim selection from this
            // user's request, never a model-authored addition or quoted data.
            string instruction = action.Text("instruction").Trim();
            if (instruction != "")
            {
                var current = db.One("SELECT body FROM messages WHERE id=? AND agent='web'", job["source"]);
                if (current == null || !current.Text("body").Contains(instruction) &&
                    !job.Rows("prior").Any(p => p.Text("body").Contains(instruction)))
                    throw new InvalidOperationException("补充要求未能与用户原话核对，未派发。");
            }
            return new Map { { "op", "dispatch" }, { "mode", "dispatch" }, { "client", actor["client"] },
                { "profile", target.Name }, { "contact", contact }, { "work_binding", work },
                { "instruction", instruction },
                { "task_id", id }, { "title", card.Text("title") }, { "version", card["version"] },
                { "owner", names.Display(card.Text("owner")) }, { "repeat", card.Number("dispatch_id") > 0 } };
        }

        List<Map> ResolveAction(Map job, Map action, Map catalog)
        {
            CheckActionGrant(job, action);
            if (action.Text("op") == "member.invite")
            {
                var options = action.Text("mode") == "new" ?
                    NewInviteOptions(action, catalog) : ExistingInviteOptions(action, catalog);
                foreach (var option in options)
                {
                    option["note"] = action.Text("note").Trim();
                    option["alias"] = action.Text("alias").Trim();
                    option["defer"] = action.Flag("defer");
                }
                return options;
            }
            var target = ActionTarget(action);
            Map change;
            if (action.Text("op") == "task.dispatch") change = DispatchChange(job, action, target);
            else if (action.Text("op") == "member.alias")
            {
                if (!action.ContainsKey("alias")) throw new ArgumentException("请说明想把成员的别名改成什么。");
                change = new Map { { "op", "alias" }, { "profile", target.Name }, { "stamp", target.Stamp },
                    { "alias", action.Text("alias").Trim() } };
            }
            else
            {
                change = MemberOptions("remove", null).FirstOrDefault(c => Paths.Same(c.Text("profile"), target.Name));
                if (change == null) throw new ArgumentException("该成员不能通过管理消息移除。");
            }
            change["label"] = target.Label;
            return new List<Map> { change };
        }

        // Confirm based on the resolved operation and catalog state.
        static bool NeedsUserReview(Map change)
        {
            if (change.Flag("choose") || change.Flag("replace") || change.Flag("repeat") ||
                change.Text("op") == "remove") return true;
            if (change.Text("op") == "dispatch" && change.Text("owner") != "" &&
                !Paths.Same(change.Text("owner"), change.Text("profile"))) return true;
            return change.Text("op") == "alias" && change.Text("alias") == "";
        }

        void ApplyAdminActions(Map job, Map[] actions)
        {
            if (job.Text("roster") != AliasVersion(AliasTargets()) || job.Number("generation") != projectGeneration)
                throw new InvalidOperationException("成员、项目或权限已经变化，未执行管理操作。");
            var catalog = job.Child("action_catalog");
            if (catalog.Count == 0) catalog["antigravity"] = GeminiOptions();
            var options = actions.Select(action => ResolveAction(job, action, catalog)).ToList();
            if (options.Count(o => o.Count > 1) > 1 || options.Any(o => o.Count > 20))
                throw new ArgumentException("有多组相似的目标，请补充对应的项目、会话名或强度。没有执行部分操作。");
            var choices = new List<List<Map>>();
            int total = options.Max(o => o.Count);
            for (int i = 0; i < total; i++)
            {
                var changes = options.Select(o => new Map(o.Count == 1 ? o[0] : o[i])).ToList();
                ValidateActionBatch(job, changes);
                choices.Add(changes);
            }
            if (choices.Count > 1 || choices[0].Any(NeedsUserReview))
                OfferAdminReview(job, choices);
            else ExecuteAdminBatch(job, choices[0]);
        }

        void ValidateActionBatch(Map job, List<Map> changes)
        {
            var profiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in changes)
            {
                if ((job.Number("manage") & RequiredRights(change)) != RequiredRights(change))
                    throw new InvalidOperationException("这次操作超出本条消息的权限。");
                if (!profiles.Add(change.Text("profile")) || (change.Text("target") != "" && !targets.Add(change.Text("target"))))
                    throw new ArgumentException("同一成员或对话有多项冲突的操作。邀请时请把别名和分工放在同一项。");
            }
            if (changes.Count(c => c.Text("op") == "dispatch") > 0 && changes.Count > 1)
                throw new ArgumentException("派发任务需要单独核对任务卡和接收人，未执行其他操作。");
            ValidateMembers(changes);
            CheckPendingInvitations(changes);
        }

        void ExecuteAdminBatch(Map job, List<Map> changes)
        {
            // A desktop-only remote project may need a separate read-only
            // directory lookup. Continue the same request and pin that one
            // project; never rerun the original natural-language instruction.
            if (changes.Any(c => c.Flag("lookup")))
            {
                var note = Shared.Json(new { changes, prior = job.Rows("prior").ToArray() });
                db.Query(@"UPDATE room_jobs SET category='members',mode='lookup',client='codex',stage='queued',
                    manage=?,ticket=NULL,note=?,detail='正在核对远程项目中的原对话',updated_at=? WHERE id=? AND ended=0",
                    DirectoryRights, note, Shared.Now, job["id"]);
                ResetSignal(job.Number("id"));
                revision++;
                if (!draining) { draining = true; System.Threading.ThreadPool.QueueUserWorkItem(_ => Drain()); }
                return;
            }
            ApplyMemberPlan(job, changes);
        }
    }
}
