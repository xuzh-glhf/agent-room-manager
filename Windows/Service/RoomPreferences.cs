using System;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        Map Preferences()
        {
            var row = db.One("SELECT version,discussion,onboarding FROM room_settings WHERE id=1");
            return new Map { { "version", row["version"] }, { "discussion", row.Number("discussion") == 1 },
                { "onboarding", row.Number("onboarding") == 1 } };
        }

        Map ChangePreferences(Map input, int version)
        {
            var saved = Preferences();
            if (saved.Number("version") != version)
                throw new InvalidOperationException("房间设置已变化，请核对最新设置。");
            string[] keys = { "discussion", "onboarding" };
            if (!keys.Any(input.ContainsKey) || input.Keys.Any(k => k != "op" && k != "version" && !keys.Contains(k)))
                throw new ArgumentException("仅可更改成员讨论和入房对齐设置。");
            foreach (string key in keys.Where(input.ContainsKey))
            {
                if (!(input[key] is bool)) throw new ArgumentException("请选择开启或关闭。");
                saved[key] = input[key];
            }
            db.Query("UPDATE room_settings SET discussion=?,onboarding=?,version=version+1 WHERE id=1 AND version=?",
                saved.Flag("discussion") ? 1 : 0, saved.Flag("onboarding") ? 1 : 0, version);
            revision++;
            return Preferences();
        }

        static string PreferenceSummary(Map settings)
        {
            return "房间设置已更新。" + (settings.Flag("discussion") ? "允许讨论" : "不允许讨论") +
                "，入房状态对齐已" + (settings.Flag("onboarding") ? "开启" : "关闭") + "。";
        }
    }
}
