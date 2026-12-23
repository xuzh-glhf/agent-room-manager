using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    // Model and effort are explicit user choices. MCP clients don't advertise
    // the model selected in a chat reliably enough to use it as an identity.
    internal sealed class MemberId
    {
        public const string Codex = "gpt-6.3-astra-ultra";
        public const string Antigravity = "gemini-hydrogen-high";
        public const int MaxLength = 80;
        public readonly string Model, Effort;

        MemberId(string model, string effort)
        {
            Model = model;
            Effort = effort;
        }

        public string Name { get { return Model + "-" + Effort; } }
        public string Title
        {
            get
            {
                var words = Model.Split('-');
                for (int i = 0; i < words.Length; i++)
                    words[i] = words[i] == "gpt" ? "GPT" : UpperFirst(words[i]);
                string title = string.Join(" ", words);
                if (title.StartsWith("GPT ") && char.IsDigit(title[4])) title = "GPT-" + title.Substring(4);
                return title;
            }
        }

        public string Subtitle { get { return UpperFirst(Effort); } }

        static string UpperFirst(string word) { return char.ToUpperInvariant(word[0]) + word.Substring(1); }

        public static MemberId Create(string model, string effort)
        {
            model = Regex.Replace(model.Trim().ToLowerInvariant(), @"\s+", "-");
            effort = effort.Trim().ToLowerInvariant();
            if (model.Length > 56 || !Regex.IsMatch(model, @"\A[a-z0-9]+(?:[-_.][a-z0-9]+)*\z"))
                throw new ArgumentException("请填写模型名和版本，例如 GPT-6.3 Astra。允许英文字母、数字、空格、点、短横线和下划线。");
            if (!Regex.IsMatch(effort, @"\A[a-z][a-z0-9_]{0,15}\z"))
                throw new ArgumentException("请填写强度，例如 High、Ultra 或 XHigh。");
            var result = new MemberId(model, effort);
            Paths.CheckName(result.Name, true);
            return result;
        }

        public static MemberId Parse(string name)
        {
            var match = Regex.Match(name ?? "", @"\A(.+)-([A-Za-z][A-Za-z0-9_]*)\z");
            if (match.Success)
            {
                var id = Create(match.Groups[1].Value, match.Groups[2].Value);
                if (Paths.Same(id.Name, name)) return id;
            }
            throw new ArgumentException("用户名格式为 模型与版本-强度，例如 " + Codex + "。");
        }

        // A trailing full stop is punctuation, while a dot in 6.3 belongs to the name.
        public static readonly Regex Mention = new Regex(
            @"(?<![A-Za-z0-9_.-])@([A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*)", RegexOptions.CultureInvariant);
    }

    // Optional per-room aliases let older sessions and new clients share the
    // original token and cursor. No saved message, token or task is rewritten.
    internal sealed class MemberNames
    {
        readonly Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public MemberNames(Room room)
        {
            string file = room.FileAt("member-names.json");
            if (!File.Exists(file)) return;
            Paths.NoLinks(file);
            foreach (var pair in Map.Parse(Shared.Read(file)))
            {
                Paths.CheckName(pair.Key, true);
                string name = MemberId.Parse(pair.Value as string).Name;
                if (Paths.Same(pair.Key, "web") || Paths.Same(pair.Key, "RoomAdmin") || Paths.Same(pair.Key, name) || keys.ContainsKey(pair.Key) ||
                    names.ContainsKey(name) || names.ContainsKey(pair.Key) || keys.ContainsKey(name))
                    throw new InvalidDataException("member-names.json 中存在重复、保留或相互引用的用户名。");
                keys.Add(name, pair.Key);
                names.Add(pair.Key, name);
            }
        }

        public IEnumerable<string> Targets { get { return keys.Keys; } }

        public string Login(string name)
        {
            string login;
            return keys.TryGetValue(name, out login) ? login : name;
        }

        public string Display(string login)
        {
            string name;
            return names.TryGetValue(login, out name) ? name : login;
        }

        public string DisplayMentions(string body)
        {
            if (names.Count == 0 || !body.Contains("@")) return body;
            return MemberId.Mention.Replace(body, m => "@" + Display(m.Groups[1].Value));
        }

        public void Present(Map result)
        {
            if (names.Count == 0) return;
            foreach (var value in result.Values)
            {
                var item = value as Map;
                if (item != null) PresentItem(item);
                var list = value as List<Map>;
                if (list != null) foreach (var row in list) PresentItem(row);
            }
        }

        void PresentItem(Map item)
        {
            if (item.ContainsKey("cursor") && item.ContainsKey("name")) item["name"] = Display(item.Text("name"));
            if (item.ContainsKey("agent")) item["agent"] = Display(item.Text("agent"));
            if (item.ContainsKey("creator")) item["creator"] = Display(item.Text("creator"));
            if (item.Text("owner").Length > 0) item["owner"] = Display(item.Text("owner"));
            if (item.ContainsKey("body")) item["body"] = DisplayMentions(item.Text("body"));
        }
    }
}
