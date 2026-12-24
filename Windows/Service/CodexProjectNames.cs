using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AgentRoom
{
    // Prefer project/list and the canonical thread.projectId. Some Codex
    // desktop releases keep the sidebar label or the assignment only in
    // local preferences. Use exact IDs for that fallback, never like-named
    // directories on another machine.
    internal sealed class CodexProjectNames
    {
        readonly Dictionary<string,string> titles = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,string> assignments = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,string> roots;
        readonly bool remote;

        public CodexProjectNames(bool remote)
        {
            this.remote = remote;
            roots = new Dictionary<string,string>(remote ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        }

        void Remember(string id, string name)
        {
            if (id == "" || string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim().Replace('\r', ' ').Replace('\n', ' ');
            if (name.Length > 160) return;
            titles[id] = name;
        }

        public void ReadDesktopLabels()
        {
            try
            {
                string file = Path.Combine(Shared.Env("CODEX_HOME", Path.Combine(Paths.User, ".codex")), ".codex-global-state.json");
                if (!File.Exists(file) || new FileInfo(file).Length > Shared.MaxBytes) return;
                var state = Map.Parse(File.ReadAllText(file, Shared.Utf8));
                if (remote)
                {
                    foreach (var project in state.Rows("remote-projects")) Remember(project.Text("id"), project.Text("label"));
                }
                else foreach (var value in state.Child("local-projects").Values)
                {
                    var row = value as IDictionary<string, object>;
                    if (row == null) continue;
                    var project = new Map(row);
                    Remember(project.Text("id"), project.Text("name"));
                }
                foreach (var pair in state.Child("thread-project-assignments"))
                {
                    var row = pair.Value as IDictionary<string, object>;
                    if (row == null) continue;
                    var match = new Map(row);
                    if (match.Text("projectKind") == (remote ? "remote" : "local"))
                        assignments[pair.Key] = match.Text("projectId");
                }
            }
            catch (Exception) { } // Preferences can be absent, changing or a different format.
        }

        public void Add(Map project)
        {
            string id = project.Text("id");
            if (id == "") return;
            if (!titles.ContainsKey(id)) Remember(id, project.Text("name"));
            foreach (var root in project.Rows("roots"))
            {
                string path = root.Text("path");
                if (path == "") continue;
                string other;
                roots[path] = roots.TryGetValue(path, out other) && other != id ? "" : id;
            }
        }

        public string Label(Map thread, string fallback)
        {
            string name, id;
            if (titles.TryGetValue(thread.Text("projectId"), out name)) return name;
            if (assignments.TryGetValue(thread.Text("id"), out id) && titles.TryGetValue(id, out name)) return name;
            if (roots.TryGetValue(thread.Text("cwd"), out id) && titles.TryGetValue(id, out name)) return name;
            return fallback;
        }
    }
}
