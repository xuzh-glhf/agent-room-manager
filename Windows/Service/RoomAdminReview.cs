using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // An approval is a one-use reference to server-owned operations. No
        // second model turn and no parsing a user's "yes" as authorization.
        sealed class AdminReview
        {
            public Map Job;
            public CodexLink Binding;
            public Dictionary<string, List<Map>> Choices;
        }

        readonly Dictionary<int, AdminReview> pendingReviews = new Dictionary<int, AdminReview>();

        void OfferAdminReview(Map job, List<List<Map>> choices)
        {
            pendingReviews[job.Number("id")] = new AdminReview {
                Job = job, Binding = link,
                Choices = choices.ToDictionary(c => Guid.NewGuid().ToString("N"), c => c)
            };
            job.Remove("action_catalog");
            Stage(job, "await_user", choices.Count > 1 ? "请在聊天中选择目标。" : "请在聊天中确认具体操作。");
        }

        static string DescribeAdminChange(Map change)
        {
            string alias = change.Text("alias");
            string label = change.Text("label");
            string who = label == "" ? "" : "「" + label + "」";
            if (change.Text("op") == "alias")
                return who + MemberTitle(change.Text("profile")) + (alias == "" ? " · 清除别名" : " · 改名为「" + alias + "」");
            string line = ActionSummary(change);
            if (who != "") line += " " + who;
            if (alias != "") line += " · 别名「" + alias + "」";
            if (change.Flag("defer")) line += " · 先问候，稍后分工";
            if (change.Flag("repeat")) line += " · 再次派发";
            if (change.Text("instruction") != "") line += " · 本次要求「" + change.Text("instruction") + "」";
            if (change.Flag("selected") && change.Text("target") != "") line += " · " + Short(change.Text("target"), 8);
            return line;
        }

        object PendingAdminReviews()
        {
            return pendingReviews.OrderBy(pair => pair.Key).Select(pair => new {
                id = pair.Key, source = pair.Value.Job.Number("source"),
                options = pair.Value.Choices.Select(choice => new {
                    token = choice.Key, summary = string.Join("\n", choice.Value.Select(DescribeAdminChange))
                }).ToArray()
            }).ToArray();
        }

        void InvalidateAdminReviews(string reason)
        {
            foreach (var pending in pendingReviews.Values.ToArray()) Finish(pending.Job, "cancelled", reason);
        }

        Map ConfirmAdminReview(Map req)
        {
            AdminReview pending;
            List<Map> changes;
            int id = req.Number("id");
            if (!pendingReviews.TryGetValue(id, out pending) || pending.Binding != link ||
                !pending.Choices.TryGetValue(req.Text("token"), out changes) || !Active(pending.Job, link) ||
                db.One("SELECT id FROM room_jobs WHERE id=? AND category='mention' AND stage='await_user' AND ended=0", id) == null)
                throw new InvalidOperationException("这项操作已经处理、取消或过期。请查看最新状态。");
            pendingReviews.Remove(id);
            var job = pending.Job;
            try
            {
                if (projectGeneration != job.Number("generation") || job.Text("roster") != AliasVersion(AliasTargets()))
                    throw new InvalidOperationException("成员、项目或权限已经变化，请重新提交。");
                ValidateActionBatch(job, changes);
                ExecuteAdminBatch(job, changes);
            }
            catch (Exception ex)
            {
                Finish(job, "failed", ex is InvalidOperationException || ex is ArgumentException ?
                    Short(ex.Message, 240) : "无法执行这项管理操作，请查看房间状态。");
                throw;
            }
            return new Map { { "request", db.One("SELECT " + PublicJob + " FROM room_jobs WHERE id=?", id) } };
        }
    }
}
