using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace AgentRoom
{
    // No account IDs, auth material, raw provider responses, or stored room
    // messages. This report exists only in memory for the local user's board.
    internal static class UsageReport
    {
        static bool Numeric(string value, out decimal n)
        {
            return decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out n);
        }

        static string Percent(decimal fraction)
        {
            return Math.Max(0m, Math.Min(100m, fraction * 100)).ToString("0.##", CultureInfo.InvariantCulture) + "%";
        }

        static string TimeText(string value)
        {
            long seconds;
            DateTimeOffset reset;
            if (long.TryParse(value, out seconds) && seconds > 0 && seconds < 32503680000)
                reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
            else if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out reset))
                return "";
            return " · " + reset.ToLocalTime().ToString("MM-dd HH:mm") + " 重置";
        }

        public static string Codex(Map report)
        {
            var lines = new List<string>();
            var buckets = report.Child("rateLimitsByLimitId");
            var normal = report.Child("rateLimits");
            if (buckets.Count == 0) buckets["codex"] = normal;
            foreach (string key in buckets.Keys.Take(12))
            {
                Map bucket = buckets.Child(key);
                foreach (string period in new[] { "primary", "secondary" })
                {
                    var window = bucket.Child(period);
                    decimal used;
                    if (!Numeric(window.Text("usedPercent"), out used)) continue;
                    int mins = window.Number("windowDurationMins");
                    string duration = mins < 1 ? "用量窗口" : mins % 1440 == 0 ? mins / 1440 + " 天" :
                        mins % 60 == 0 ? mins / 60 + " 小时" : mins + " 分钟";
                    string label = key == "codex" ? "" : bucket.Text("limitName", key) + " · ";
                    lines.Add(label + duration + "剩余 " + Percent(1 - used / 100) + TimeText(window.Text("resetsAt")));
                }
            }
            var credit = normal.Child("credits");
            decimal amount;
            if (credit.Flag("unlimited")) lines.Add("积分不限量");
            else if (Numeric(credit.Text("balance"), out amount))
                lines.Add("积分余额 " + amount.ToString("0.####", CultureInfo.InvariantCulture));
            else if (credit.Count > 0 && !credit.Flag("hasCredits")) lines.Add("当前没有可用积分");
            else lines.Add("客户端未提供积分余额");
            if (report.ContainsKey("ordinaryUsageAllowed") && report["ordinaryUsageAllowed"] is bool &&
                !report.Flag("ordinaryUsageAllowed")) lines.Add("客户端提示当前无法使用套餐内额度");
            if (lines.Count == 1) lines.Insert(0, "客户端未提供用量窗口");
            return string.Join("\n", lines);
        }

        public static string Gemini(Map summary, IEnumerable<Map> models)
        {
            var lines = new List<string>();
            Action<string, Map> add = (label, data) => {
                decimal remaining, amount;
                string metric = Numeric(data.Text("remainingFraction"), out remaining) && remaining >= 0 && remaining <= 1 ?
                    Percent(remaining) : "";
                if (Numeric(data.Text("remainingAmount"), out amount) && amount >= 0)
                    metric += (metric == "" ? "" : " · ") + amount.ToString(CultureInfo.InvariantCulture);
                if (label.Length == 0 || label.Length > 90 || metric == "" || data.Flag("disabled")) return;
                label = label.Replace("Claude and GPT models", "Claude / GPT").Replace("Gemini Models", "Gemini")
                    .Replace("Weekly Limit Remaining", "7 天").Replace("Five Hour Limit Remaining", "5 小时")
                    .Replace("Daily Limit Remaining", "每日").Replace(" Limit Remaining", "").Trim();
                string line = label + "剩余 " + metric + TimeText(data.Text("resetTime"));
                if (!lines.Contains(line)) lines.Add(line);
            };
            foreach (var group in summary.Rows("groups"))
                foreach (var b in group.Rows("buckets"))
                    add((group.Text("displayName") + " " + b.Text("displayName", b.Text("window"))).Trim(), b);
            if (lines.Count == 0)
                foreach (var b in summary.Rows("buckets")) add(b.Text("displayName", b.Text("window", "账号额度")), b);
            if (lines.Count == 0)
                foreach (var model in models)
                    add(model.Text("label", model.Text("modelId")), model.Child("quotaInfo"));
            return lines.Count == 0 ? "Antigravity 当前未提供可用的剩余比例或余额。请在客户端用量页核对。" :
                string.Join("\n", lines.Take(16));
        }
    }

    internal sealed partial class RoomStore
    {
        sealed class UsageQuery
        {
            public string Code = Guid.NewGuid().ToString("N"), Text;
            public long Created = Shared.Now, At;
            public bool Dispatched;
        }

        readonly Dictionary<string, UsageQuery> usage = new Dictionary<string, UsageQuery>();

        void RequestUsage(string client, UsageQuery query)
        {
            var pinned = link;
            if (pinned == null || (client == "antigravity" && !pinned.HasDelegate))
                query.Text = "本房间尚未连接该客户端。";
            else if (client == "antigravity")
            {
                if (!online) query.Text = "Antigravity 监听器离线，账号用量不可用。";
                else if (ListenerNeedsUpdate) query.Text = "请先更新 Antigravity 监听器。";
                else { delegateReady.Set(); return; }
            }
            else
            {
                ThreadPool.QueueUserWorkItem(_ => {
                    string report;
                    try
                    {
                        using (var rpc = new CodexConnection(pinned))
                            report = UsageReport.Codex(rpc.Request("account/rateLimits/read", new { excludeResetCreditDetails = true }));
                    }
                    catch (CodexLaunchException ex) { report = ex.Message; }
                    catch (Exception) { report = "Codex 未返回当前账号用量，请检查客户端登录或连接。"; }
                    lock (sync)
                    {
                        if (closed || pinned != link) return;
                        query.Text = report;
                        query.At = Shared.Now;
                    }
                });
                return;
            }
            query.At = Shared.Now;
        }

        Map AccountUsage(string client)
        {
            if (client != "codex" && client != "antigravity" && client != "all")
                throw new ArgumentException("请选择已接入的客户端。");
            var rows = new List<Map>();
            foreach (string name in new[] { "codex", "antigravity" })
            {
                if (client != "all" && client != name) continue;
                UsageQuery query;
                if (!usage.TryGetValue(name, out query) || (query.At > 0 && Shared.Now - query.At > 30000))
                {
                    usage[name] = query = new UsageQuery();
                    RequestUsage(name, query);
                }
                if (query.At == 0 && Shared.Now - query.Created > 25000)
                {
                    query.At = Shared.Now;
                    query.Text = "读取用量超时，稍后可重试。";
                }
                rows.Add(new Map { { "client", name }, { "at", query.At }, { "text", query.Text ?? "" } });
            }
            return new Map { { "usage", rows } };
        }

        void GiveUsageRequest(Map work)
        {
            UsageQuery query;
            if (ListenerNeedsUpdate || !usage.TryGetValue("antigravity", out query) || query.At != 0 ||
                query.Dispatched || Shared.Now - query.Created > 25000) return;
            query.Dispatched = true;
            work["usage"] = query.Code;
        }

        Map ReceiveUsage(Map req)
        {
            UsageQuery query;
            if (usage.TryGetValue("antigravity", out query) && query.At == 0 && query.Code == req.Text("code") &&
                listenerInstance == req.Text("listener"))
            {
                query.Text = Short(Required(req, "report", 5000), 2500);
                query.At = Shared.Now;
            }
            return new Map();
        }
    }
}
