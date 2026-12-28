using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // These rights apply only to actions in one room. They neither change
        // client sandbox settings nor give an admin an unrestricted shell.
        const int InviteMembers = 4, OtherProjects = 8, RemoveMembers = 16, DispatchTasks = 32, RemoteProjects = 64, ManageSettings = 128;
        const int DefaultPolicy = ManageTasks | RecordDecisions | InviteMembers | OtherProjects | RemoveMembers | DispatchTasks | RemoteProjects | ManageSettings;
        static readonly Dictionary<string, int> PolicyKeys = new Dictionary<string, int> {
            { "settings", ManageSettings }, { "tasks", ManageTasks }, { "decisions", RecordDecisions }, { "invite", InviteMembers },
            { "projects", OtherProjects }, { "remote", RemoteProjects }, { "remove", RemoveMembers }, { "dispatch", DispatchTasks }
        };
        int policy, policyVersion;

        void InitializeAdminPolicy()
        {
            db.Query("CREATE TABLE IF NOT EXISTS room_admin_policy(id INTEGER PRIMARY KEY,grants INTEGER NOT NULL,version INTEGER NOT NULL)");
            db.Query("INSERT OR IGNORE INTO room_admin_policy(id,grants,version) VALUES(1,?,1)", DefaultPolicy);
            if (db.One("SELECT name FROM sqlite_master WHERE type='table' AND name='room_settings'") == null)
            {
                // Only migrate unmodified full grants. Preserve custom restrictions.
                db.Query("UPDATE room_admin_policy SET grants=grants | ? WHERE version=1 AND grants=?", ManageSettings, DefaultPolicy & ~ManageSettings);
                db.Query("CREATE TABLE room_settings(id INTEGER PRIMARY KEY,discussion INTEGER NOT NULL,onboarding INTEGER NOT NULL,version INTEGER NOT NULL)");
            }
            db.Query("INSERT OR IGNORE INTO room_settings(id,discussion,onboarding,version) VALUES(1,1,1,1)");
            var row = db.One("SELECT grants,version FROM room_admin_policy WHERE id=1");
            policy = row.Number("grants");
            policyVersion = row.Number("version");
        }

        bool Allows(int grants) { return (policy & grants) == grants; }

        Map AdminPolicy()
        {
            var result = new Map { { "version", policyVersion } };
            foreach (var right in PolicyKeys) result[right.Key] = Allows(right.Value);
            return result;
        }

        Map SaveAdminPolicy(Map input)
        {
            if (input.Number("version") != policyVersion)
                throw new InvalidOperationException("权限已在其他窗口变更，请重新打开核对。");
            var data = input.Child("rights");
            int next = 0;
            foreach (var right in PolicyKeys)
            {
                object enabled;
                if (!data.TryGetValue(right.Key, out enabled) || !(enabled is bool))
                    throw new ArgumentException("请提交完整的房间管理权限。");
                if ((bool)enabled) next |= right.Value;
            }
            if (next != policy)
            {
                db.Query("UPDATE room_admin_policy SET grants=?,version=version+1 WHERE id=1", next);
                policy = next;
                policyVersion++;
                ProjectCatalogChanged();
                db.Query("UPDATE room_jobs SET manage=manage & ? WHERE ended=0 AND category='mention'", next);
                if (currentReview != null && currentReview.Text("category") == "mention")
                    currentReview["manage"] = currentReview.Number("manage") & next;
                if (!Allows(DirectoryRights))
                    foreach (var syncJob in db.Query("SELECT * FROM room_jobs WHERE category='directory' AND ended=0"))
                        Finish(syncJob, "cancelled", "管理权限已收回，未保存目录。");
                // A previous authorization must not survive a revocation.
                foreach (var item in db.Query(@"SELECT * FROM room_jobs WHERE ended=0 AND category IN ('members','invite')"))
                {
                    int required = item.Text("category") == "members" ? item.Number("manage") :
                        InviteMembers | item.Number("manage") | (item.Text("workspace") == "" ? 0 : OtherProjects) |
                        (CodexWorkspace.IsRemote(item.Text("workspace")) ? RemoteProjects : 0);
                    if (!Allows(required)) Finish(item, "cancelled", "管理权限已收回，未执行后续操作。");
                }
            }
            return new Map { { "admin_policy", AdminPolicy() } };
        }

        static int RequiredRights(Map change)
        {
            switch (change.Text("op"))
            {
                case "dispatch": return DispatchTasks;
                case "remove": return RemoveMembers;
                case "alias": return InviteMembers;
                case "invite": return InviteMembers | (change.Text("workspace") == "" ? 0 : OtherProjects) |
                    (CodexWorkspace.IsRemote(change.Text("workspace")) ? RemoteProjects : 0) |
                    (change.Flag("replace") ? RemoveMembers : 0);
                default: throw new ArgumentException("未知的房间操作。");
            }
        }

        void AuthorizeChange(Map change)
        {
            if (Allows(RequiredRights(change))) return;
            string action = change.Text("op") == "dispatch" ? "派发任务" : change.Text("op") == "remove" ? "移除成员" :
                change.Text("op") == "alias" ? "修改成员别名" : !Allows(InviteMembers) ? "邀请成员" : change.Text("workspace") != "" && !Allows(OtherProjects) ?
                "跨项目邀请" : CodexWorkspace.IsRemote(change.Text("workspace")) && !Allows(RemoteProjects) ?
                "远程邀请" : "替换已有绑定";
            throw new InvalidOperationException("本房间未允许 RoomAdmin " + action + "。可在「成员 → 管理权限」调整。");
        }

        // For structured task assignment the user names the exact card and
        // assignee. The model can approve or decline, never substitute either.
        void CheckDispatch(Map change)
        {
            int id = change.Number("task_id");
            var task = db.One(TaskColumns + "WHERE t.id=? AND v.personal_key=''", id);
            if (task == null || task.Number("version") != change.Number("version") ||
                task.Text("state") == "done" || task.Number("dispatch_active") != 0)
                throw new InvalidOperationException("任务已变化、正在处理或已完成，请核对卡片。");
            var actor = TaskRecipient(change.Text("profile"), change.Text("contact"));
            RequireWorkBinding(actor, EffectiveWorkPaths(actor), change.Text("work_binding"));
        }
    }
}
