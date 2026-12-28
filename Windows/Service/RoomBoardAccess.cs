using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        void InitializeBoardAccess()
        {
            foreach (var table in new[] { "room_task_meta", "room_decision_meta" })
            {
                var columns = db.Query("PRAGMA table_info(" + table + ")");
                foreach (var name in new[] { "personal_key", "group_name" })
                    if (!columns.Any(c => c.Text("name") == name))
                        db.Query("ALTER TABLE " + table + " ADD COLUMN " + name + " TEXT NOT NULL DEFAULT ''");
            }
            if (!db.Query("PRAGMA table_info(room_task_seen)").Any(c => c.Text("name") == "comment_id"))
                db.Query("ALTER TABLE room_task_seen ADD COLUMN comment_id INTEGER NOT NULL DEFAULT 0");
            db.Query(@"CREATE INDEX IF NOT EXISTS room_task_notes ON room_task_progress(task_id,state,id)");
        }

        // The same display handle can later belong to a different conversation.
        // Store an opaque per-membership key, not a user-supplied display name.
        string BoardKey(string reader)
        {
            if (reader == "" || reader == null || reader == CodexLink.Admin || reader == "AntigravityRoomAdmin") return "";
            if (reader == "web") return "web";
            var member = db.One(@"SELECT a.created_at,c.target,i.job_id FROM agents a
                LEFT JOIN room_channels c ON c.reader=a.name LEFT JOIN room_introductions i ON i.reader=a.name
                WHERE a.name=? AND a.removed_at IS NULL", reader);
            if (member == null) return "";
            return Shared.Digest(room.id + "|" + reader + "|" + member.Text("created_at") + "|" +
                member.Text("target") + "|" + member.Text("job_id"));
        }

        static string BoardGroup(Map row)
        {
            string group = row.Text("group_name").Trim();
            if (group.Length > 40 || group.Any(char.IsControl) || group.Contains("[[room:"))
                throw new ArgumentException("分组名称请使用 40 字以内的单行文字。");
            return group;
        }

        string PersonalKey(Map row, string actor)
        {
            string visibility = row.Text("visibility", "shared");
            if (visibility == "shared") return "";
            var key = BoardKey(actor);
            if (visibility != "personal" || key == "")
                throw new ArgumentException("请选择共享或本人的个人看板。");
            return key;
        }

        void SetTaskBoard(int id, Map row, string actor)
        {
            string key = PersonalKey(row, actor);
            db.Query("UPDATE room_task_meta SET personal_key=?,group_name=? WHERE task_id=?", key, BoardGroup(row), id);
            if (key != "") db.Query("UPDATE tasks SET owner=? WHERE id=?", actor, id);
        }

        void RequireTaskAccess(int id, string actor)
        {
            if (actor == "web") return;
            if (db.One(@"SELECT task_id FROM room_task_meta WHERE task_id=? AND (personal_key='' OR personal_key=?)",
                    id, BoardKey(actor)) == null) throw new InvalidOperationException("没有可操作的任务卡。");
        }

        // A different collaborator can append an independent progress entry,
        // never replace the owner, state or deliverable. The note cursor is
        // separate so this cannot invalidate an ongoing owner delivery.
        Map Contribute(Map input, string reader, int message = 0)
        {
            int id = input.Number("id");
            var task = db.One(TaskColumns + "WHERE t.id=? AND v.personal_key=''", id);
            if (task == null || task.Text("state") == "done") throw new InvalidOperationException("只能补充进行中的共享任务。");
            if (task.Number("version") != input.Number("version"))
                throw new InvalidOperationException("任务已变化，请按最新分工核对后再补充。");
            string note = Required(input, "note", 320);
            if (db.One(@"SELECT id FROM room_task_progress WHERE task_id=? AND reader=? AND state='contribution'
                AND note=? AND created_at>? LIMIT 1", id, reader, note, Shared.Now - 300000) == null)
                ProgressEntry(id, 0, reader, "contribution", note, message);
            return task;
        }

        Map GroupCard(Map input, string actor)
        {
            bool task = input.Text("type") == "task";
            if (!task && input.Text("type") != "decision") throw new ArgumentException("请选择任务或决策。");
            string group = BoardGroup(input);
            int id = input.Number("id"), version = input.Number("version");
            if (task)
                db.Query(@"UPDATE room_task_meta SET group_name=?,version=version+1 WHERE task_id=? AND version=? AND
                    (?='web' OR ((personal_key='' OR personal_key=?) AND EXISTS(
                    SELECT 1 FROM tasks t WHERE t.id=task_id AND (t.owner=? OR (coalesce(t.owner,'')='' AND t.creator=?)))))
                    AND NOT EXISTS(SELECT 1 FROM room_dispatches d JOIN room_jobs j ON j.id=d.job_id
                        WHERE d.task_id=room_task_meta.task_id AND j.ended=0)",
                    group, id, version, actor, BoardKey(actor), actor, actor);
            else
                db.Query(@"UPDATE room_decision_meta SET group_name=?,version=version+1,changed_at=?
                    WHERE decision_id=? AND version=? AND (?='web' OR (status IN ('proposed','personal') AND
                    (personal_key='' OR personal_key=?) AND EXISTS(SELECT 1 FROM decisions d WHERE d.id=decision_id AND d.agent=?)))",
                    group, Shared.Now, id, version, actor, BoardKey(actor), actor);
            if (db.One("SELECT changes() AS count").Number("count") != 1)
                throw new InvalidOperationException("无法调整分组，请核对最新版本、负责人和派发状态。");
            return new Map { { "id", id }, { "group_name", group }, { "version", version + 1 } };
        }
    }
}
