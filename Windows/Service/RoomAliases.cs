using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Browser-only labels. They are never authentication names, channel
        // identifiers, task owners, or part of an administrator's authority.
        void InitializeAliases()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_aliases (
                reader TEXT PRIMARY KEY COLLATE NOCASE, binding TEXT NOT NULL, label TEXT NOT NULL)");
        }

        sealed class AliasTarget
        {
            public string Reader, Name, Binding, Label;
            public string Stamp { get { return Shared.Digest(Binding + "\n" + Label); } }
            public Map Public()
            {
                return new Map { { "name", Name }, { "alias", Label }, { "stamp", Stamp } };
            }
        }

        List<AliasTarget> AliasTargets()
        {
            var result = new List<AliasTarget>();
            var saved = db.Query("SELECT reader,binding,label FROM room_aliases")
                .ToDictionary(r => r.Text("reader"), StringComparer.OrdinalIgnoreCase);
            Action<string,string> add = (reader, identity) => {
                string binding = Shared.Digest(room.id + "\n" + reader + "\n" + identity);
                Map stored;
                result.Add(new AliasTarget {
                    Reader = reader, Name = names.Display(reader), Binding = binding,
                    Label = saved.TryGetValue(reader, out stored) && stored.Text("binding") == binding ? stored.Text("label") : ""
                });
            };
            // A replacement conversation may have the same model and effort.
            // Do not transfer a human-assigned nickname to a different agent.
            foreach (var actor in db.Query(@"SELECT a.name,a.created_at,c.fingerprint FROM agents a
                LEFT JOIN room_channels c ON c.reader=a.name
                WHERE a.removed_at IS NULL AND a.name<>'web' ORDER BY a.name"))
                add(actor.Text("name"), actor.Text("created_at") + "\n" + actor.Text("fingerprint"));
            if (link != null && link.HasAdmin)
            {
                add(CodexLink.Admin, "codex\n" + link.thread);
                if (link.HasDelegate) add("AntigravityRoomAdmin", "antigravity\n" + link.ag_thread);
            }
            // A newly added model handle always keeps its own route.
            var reserved = new HashSet<string>(result.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var actor in result)
                if (reserved.Contains(actor.Label)) actor.Label = "";
            return result;
        }

        static string AliasVersion(IEnumerable<AliasTarget> targets)
        {
            return Shared.Digest(string.Join("\n", targets.Select(t => t.Stamp)));
        }

        static string AliasKey(string label)
        {
            return Regex.Replace(label.Normalize(NormalizationForm.FormKC).Trim(), @"[\s._·-]+", "").ToLowerInvariant();
        }

        Map SaveAlias(Map request, int inviteId = 0)
        {
            var targets = AliasTargets();
            var actor = targets.FirstOrDefault(t => Paths.Same(t.Name, request.Text("name")));
            if (actor == null || request.Text("stamp") != actor.Stamp)
                throw new InvalidOperationException("成员或别名已在其他窗口变更，请重新打开核对。");
            object value;
            if (!request.TryGetValue("alias", out value) || !(value is string) || ((string)value).Length > 96)
                throw new ArgumentException("请填写别名，留空可清除。");
            string label = CheckAlias((string)value, targets, actor, inviteId);
            if (!string.Equals(actor.Label, label, StringComparison.Ordinal))
            {
                if (label == "") db.Query("DELETE FROM room_aliases WHERE reader=?", actor.Reader);
                else db.Query("INSERT OR REPLACE INTO room_aliases(reader,binding,label) VALUES(?,?,?)", actor.Reader, actor.Binding, label);
                actor.Label = label;
                revision++;
            }
            return new Map { { "member", actor.Public() } };
        }

        string CheckAlias(string value, List<AliasTarget> targets, AliasTarget actor, int inviteId = 0)
        {
            string label = value.Normalize(NormalizationForm.FormKC).Trim();
            if (label != "")
            {
                if (!Regex.IsMatch(label, @"\A[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd}_.· -]{0,23}\z") ||
                    label.Contains("  ") || label.EndsWith(".", StringComparison.Ordinal))
                    throw new ArgumentException("别名限 1–24 个字符，以文字或数字开头，可含单个空格、点、下划线和短横线。");
                string key = AliasKey(label);
                if (new[] { "web", "用户", "网页用户", "我", "系统", "所有人", "所有智能体", "全员",
                    "all", "agents", "roomadmin", "codexroomadmin", "antigravityroomadmin" }.Contains(key) ||
                    Regex.IsMatch(label, @"\A(?:所有人|所有智能体|全员|(?:roomadmin|antigravityroomadmin|web|all|agents)(?:[ ·]|$))",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new ArgumentException("这是房间保留称呼，请换一个别名。");
                if (targets.Any(t => AliasKey(t.Reader) == key || AliasKey(t.Name) == key ||
                    (t != actor && t.Label != "" && AliasKey(t.Label) == key)))
                    throw new ArgumentException("这个别名和已有成员重名，请换一个。");
                if (db.Query(@"SELECT invite_alias FROM room_jobs WHERE category='invite' AND ended=0
                    AND id<>? AND invite_alias<>''", inviteId).Any(row => AliasKey(row.Text("invite_alias")) == key))
                    throw new ArgumentException("这个别名已用于正在处理的邀请，请换一个。");
            }
            return label;
        }

        void ValidateAliases(List<Map> changes)
        {
            if (!changes.Any(c => c.Text("op") == "alias" || c.Text("alias") != "")) return;
            var targets = AliasTargets();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in changes)
            {
                if (item.Text("op") != "alias" && item.Text("alias") == "") continue;
                AliasTarget actor = null;
                if (item.Text("op") == "alias")
                {
                    actor = targets.FirstOrDefault(t => Paths.Same(t.Name, item.Text("profile")));
                    if (actor == null || actor.Stamp != item.Text("stamp"))
                        throw new InvalidOperationException("成员或别名已经改变，未覆盖新的设置。");
                }
                string label = CheckAlias(item.Text("alias"), targets, actor);
                item["alias"] = label;
                if (label == "") continue;
                string key = AliasKey(label);
                if (!keys.Add(key) || changes.Any(c => AliasKey(c.Text("profile")) == key))
                    throw new ArgumentException("同一批操作中有重名的成员或别名，请换一个。");
            }
        }

        void SuggestRemoteAlias(string login, string workspace)
        {
            var project = db.One("SELECT suggestion,name,host FROM room_projects WHERE id=?", workspace);
            var actor = AliasTargets().FirstOrDefault(a => a.Reader == login);
            if (project == null || actor == null || actor.Label != "") return;
            foreach (string candidate in new[] { project.Text("suggestion"), project.Text("name") + " 协作", project.Text("host") })
            {
                if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 24) continue;
                try
                {
                    SaveAlias(new Map { { "name", actor.Name }, { "stamp", actor.Stamp }, { "alias", candidate } });
                    return;
                }
                catch (ArgumentException) { } // Invalid or occupied display label. Never change routing.
            }
        }

        string AliasSearch(string term)
        {
            if (string.IsNullOrWhiteSpace(term)) return "";
            return "," + string.Join(",", AliasTargets().Where(t => t.Label != "" &&
                t.Label.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0).Select(t => t.Reader)) + ",";
        }
    }
}
