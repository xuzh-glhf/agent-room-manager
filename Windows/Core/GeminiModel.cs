using System;
using System.Linq;

namespace AgentRoom
{
    // The desktop profile picker, web invitations and both Antigravity launch
    // paths must agree on the exact model id and the allowed thinking levels.
    internal sealed class GeminiModel
    {
        public readonly string Name, ApiName, DefaultEffort;
        public readonly string[] Efforts;

        GeminiModel(string name, string apiName, string defaultEffort, params string[] efforts)
        {
            Name = name;
            ApiName = apiName;
            DefaultEffort = defaultEffort;
            Efforts = efforts;
        }

        // Keep the established Hydrogen handle for existing MCP configurations.
        // New profiles carry the wire id so older connectors can also launch them.
        public static readonly GeminiModel[] Catalog = {
            new GeminiModel("gemini-hydrogen", "gemini-4-hydrogen", "high", "low", "medium", "high", "xhigh"),
            new GeminiModel("gemini-helium", "gemini-helium", "high", "low", "medium", "high", "xhigh"),
            new GeminiModel("gemini-4-carbon", "gemini-4-carbon", "medium", "low", "medium", "high"),
            new GeminiModel("gemini-4-neon", "gemini-4-neon", "high", "low", "medium", "high", "xhigh")
        };

        public static GeminiModel Find(string model)
        {
            string value = model.Trim().ToLowerInvariant().Replace(' ', '-');
            if (value == "carbon" || value == "gemini-carbon") value = "gemini-4-carbon";
            if (value == "neon" || value == "gemini-neon") value = "gemini-4-neon";
            return Catalog.FirstOrDefault(item => value == item.Name || value == item.ApiName);
        }

        public string Title { get { return MemberId.Create(Name, DefaultEffort).Title; } }

        public MemberId Profile(string effort)
        {
            effort = effort.Trim().ToLowerInvariant();
            if (effort == "mid") effort = "medium";
            if (effort == "extra") effort = "xhigh";
            if (!Efforts.Contains(effort))
                throw new ArgumentException(Title + " 的强度可选 " + string.Join("、", Efforts.Select(EffortLabel)) + "。");
            return MemberId.Create(Name, effort);
        }

        public static string EffortLabel(string effort)
        {
            return effort == "xhigh" ? "Extra" : char.ToUpperInvariant(effort[0]) + effort.Substring(1);
        }

        public static string LaunchId(MemberId member)
        {
            var model = Find(member.Model);
            if (model == null) throw new ArgumentException("当前版本不支持新建该 Antigravity 模型。");
            return model.ApiName + "-" + model.Profile(member.Effort).Effort;
        }

        public static string AdminProfile(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return MemberId.AntigravityAdmin;
            var member = MemberId.Parse(name);
            var model = Find(member.Model);
            return model == null ? member.Name : model.Profile(member.Effort).Name;
        }
    }
}
