using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AgentRoom
{
    internal static class Program
    {
        const string Help = @"Agent Room for Windows
  room.exe rooms                           列出本机房间，不启动服务
  room.exe create NAME [--port N] [--dir PATH] [--chat-src FILE] [--no-start]
  room.exe [--home PATH] daemon start|stop
  room.exe --home PATH recycle --confirm-id ROOM_ID   核对房间 ID 后将整个目录移入回收站
  room.exe status | probe                   查看状态，probe 不启动服务
  room.exe post --as NAME TEXT [--reply-to ID] [--kind msg|status|proposal|question|decision|artifact|greeting]
  room.exe peers --as NAME
  room.exe ask MEMBER TEXT --as NAME [--refs ID,ID] [--reply-to ID] [--task-id ID] [--review]
  room.exe discuss TEXT --as NAME [--to MEMBER,MEMBER] [--refs ID,ID] [--reply-to ID] [--task-id ID] [--review]
  room.exe answers ID --as NAME
  room.exe message ID [--as NAME] [--peek]  具名读取原文即已读，--peek 仅预览
  room.exe read --as NAME [--since ID] [--peek] [--limit N] [--mentions] [--thinking]
  room.exe wait --as NAME [--timeout SECONDS] [--mentions] [--thinking]
  room.exe presence thinking|approval|input|idle --as NAME
  room.exe discussion read TICKET --as NAME
  room.exe discussion reply TICKET TEXT --as NAME
  room.exe tail [N] | search TEXT           可加 --as NAME 和 --peek
  room.exe attachment FILE_ID               查看本房间附件的绝对路径与元数据
  room.exe task add TITLE [--desc TEXT] [--visibility personal|shared] [--group TEXT] --as NAME
  room.exe task claim ID --version VERSION --as NAME
  room.exe task update ID --version VERSION --state todo|doing|blocked|done --as NAME
  room.exe task progress ID --version VERSION --state doing|blocked --note TEXT --as NAME
  room.exe task contribute ID --version VERSION --note TEXT --as NAME
  room.exe decision add TITLE TEXT [--visibility personal|shared] [--group TEXT] --as NAME
  room.exe decision vote ID --version VERSION --position support|oppose --as NAME
  room.exe decision revise ID BODY --version VERSION --as NAME
  room.exe claim PATTERN --as NAME | claim release ID --as NAME
  room.exe task list | decision list | agent list | claim list
  room.exe config codex|antigravity|mcp [--as NAME]    显示接入配置，不启动服务
  room.exe config admin-codex|admin-antigravity       显示管理端的独立 MCP 配置
  room.exe mcp --as NAME                    标准输入输出 MCP 服务
  room.exe mcp --admin codex|antigravity    仅提供限本次请求的管理工具
  room.exe mcp-call --admin ROLE [--team] inbox TICKET
  room.exe mcp-call --admin codex [--team] route TICKET local|antigravity|decline TEXT [--actions JSON]
  room.exe mcp-call --admin antigravity [--team] receipt TICKET report|approve|decline [TEXT]
  room.exe codex-directory import           从标准输入导入 Codex 远程项目和对话标题，只供本机邀请时查找
  room.exe admin bind --project PATH --codex auto|EXE --thread UUID [--ag-thread UUID --ag-project UUID [--ag-profile NAME]]
  room.exe admin ag-profile --ag-profile NAME [--default]    同步管理对话已选择的模型和强度，默认 Gemini Carbon Medium
  room.exe admin status|test|unbind          检查、联通测试或解除管理对话绑定
  room.exe admin resume-invite --confirm-id ID --thread UUID --as NAME   恢复已审核的空会话邀请
  room.exe admin verify-invite --confirm-id ID   只读核对原邀请回执，不再次发送
  room.exe admin upgrade-listener           通过双管理员 MCP 升级在线的 Antigravity 监听器，会使用模型额度
  room.exe admin defaults [on|off]          查看或切换新房间继承。admin bind --default 设置默认管理组
  room.exe ag listen [--team]               在管理对话的后台终端中保持连接
  room.exe invite accept CODE --as NAME [--greeting TEXT --context related|none|unknown --responsibility TEXT]

NAME 格式为 模型与版本-强度，例如 gpt-6.3-astra-ultra。
可在命令后添加 --json。使用 --home 或 ROOM_HOME 指定房间，否则使用主房间。";

        static int Main(string[] argv)
        {
            bool json = argv.Contains("--json");
            try
            {
                if (argv.Length == 1 && argv[0] == "__serve") return Worker.Run();
                if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), Shared.Utf8) { AutoFlush = true });
                if (Console.IsErrorRedirected) Console.SetError(new StreamWriter(Console.OpenStandardError(), Shared.Utf8) { AutoFlush = true });
                if (argv.Length == 1 && argv[0] == "__receive")
                {
                    Mcp.Run(null, receive: true);
                    return 0;
                }
                if (argv.Length == 0 || argv.Contains("--help") || argv[0] == "help") { Console.WriteLine(Help); return 0; }
                var options = new Arguments(argv);
                if (options.Has("home")) Environment.SetEnvironmentVariable("ROOM_HOME", Paths.Full(options.Get("home")));
                if (options.Word(0) == "mcp")
                {
                    options.Require(1);
                    if (options.Has("admin"))
                    {
                        if (options.Has("as")) throw new ArgumentException("不能同时使用 --as 和 --admin。");
                        Mcp.Run(null, AdminMcp.Role(options.Get("admin")), options.Has("team"));
                        return 0;
                    }
                    var agent = MemberId.Parse(options.Get("as")).Name;
                    Mcp.Run(agent);
                    return 0;
                }
                var result = Execute(options);
                result["ok"] = true;
                Console.WriteLine(json ? Shared.Json(result) : Display(result));
                return 0;
            }
            catch (Exception ex)
            {
                if (json) Console.WriteLine(Shared.Json(new { ok = false, error = ex.Message }));
                else Console.Error.WriteLine("room: " + ex.Message);
                return 1;
            }
        }

        static Map Execute(Arguments args)
        {
            string action = args.Word(0);
            switch (action)
            {
                case "codex-directory":
                    args.Require(2);
                    if (args.Word(1) != "import") throw new ArgumentException("请使用 codex-directory import。");
                    return CodexRemoteIndex.Import();
                case "admin": return AdminCommand.Run(args);
                case "mcp-call": return McpToolClient.Run(args);
                case "ag":
                case "invite": return AntigravityClient.Run(args);
                case "rooms":
                    args.Require(1);
                    var list = Catalog.Discover().Select(room => new Map {
                        { "name", room.name }, { "home", room.Home }, { "port", room.port },
                        { "status", Lifecycle.Probe(room) }, { "error", room.Error } }).ToList();
                    return new Map { { "rooms", list } };
                case "recycle":
                    args.Require(1);
                    if (!args.Has("home")) throw new ArgumentException("移除房间必须显式指定 --home。");
                    var selected = Catalog.Load(Paths.Current);
                    if (!selected.Ready || selected.id != args.Get("confirm-id"))
                        throw new InvalidOperationException("请核对房间目录及 room-manager.json 中的 id。");
                    Catalog.Recycle(selected, RecycleBin.Move);
                    return new Map { { "recycled", true }, { "name", selected.name } };
                case "create":
                    args.Require(2);
                    int port = args.Has("port") ? args.Int("port") : Paths.Same(args.Word(1), "main") ?
                        8749 : Paths.Suggest(Catalog.Discover().Select(r => r.port));
                    var created = Catalog.Create(args.Word(1), port, args.Get("dir"), args.Get("chat-src"));
                    var result = new Map();
                    if (!args.Has("no-start"))
                    {
                        try { result = Lifecycle.Start(created); }
                        catch (Exception ex) { throw new IOException("房间已创建，启动失败，可稍后重试。" + ex.Message); }
                    }
                    result["home"] = created.Home;
                    result["name"] = created.name;
                    result["port"] = created.port;
                    return result;
                case "probe":
                    args.Require(1);
                    return Lifecycle.Probe(Catalog.Load(Paths.Current)) ?? new Map { { "running", false } };
                case "config":
                    args.Require(2);
                    string client = args.Word(1).ToLowerInvariant();
                    if (client == "admin-codex" || client == "admin-antigravity")
                    {
                        if (args.Has("as")) throw new ArgumentException("管理端不能冒用成员身份。");
                        return new Map { { "client", client }, { "config",
                            RoomDocs.Administrator(Catalog.Load(Paths.Current), client.Substring(6), args.Has("team")) } };
                    }
                    if (client != "codex" && client != "antigravity" && client != "mcp")
                        throw new ArgumentException("config 支持 codex、antigravity 或 mcp。");
                    string alias = args.Has("as") ? MemberId.Parse(args.Get("as")).Name :
                        client == "antigravity" ? MemberId.Antigravity : MemberId.Codex;
                    var roomConfig = Catalog.Load(Paths.Current);
                    string snippet = client == "codex" ? RoomDocs.Codex(roomConfig, alias) :
                        RoomDocs.Mcp(roomConfig, alias, client == "antigravity");
                    return new Map { { "client", client }, { "agent", alias }, { "config", snippet } };
                case "daemon":
                    args.Require(2);
                    var current = Catalog.Load(Paths.Current);
                    if (args.Word(1) == "start") return Client.Start(current);
                    if (args.Word(1) == "stop") { Lifecycle.Stop(current); return new Map { { "running", false } }; }
                    throw new ArgumentException("daemon 只支持 start 或 stop。");
            }
            var request = new Map { { "op", action } };
            switch (action)
            {
                case "status": args.Require(1); break;
                case "message": args.Require(2); request["id"] = args.Id(1); break;
                case "attachment": args.Require(2); request["file"] = args.Word(1); break;
                case "peers": args.Require(1); break;
                case "answers": args.Require(2); request["id"] = args.Id(1); break;
                case "ask":
                case "discuss":
                    args.Require(action == "ask" ? 3 : 2);
                    request["body"] = args.Word(action == "ask" ? 2 : 1);
                    if (action == "ask") request["to"] = args.Word(1);
                    else if (args.Has("to")) request["to"] = args.Get("to").Split(',');
                    if (args.Has("refs")) request["refs"] = args.Get("refs").Split(',').Select(value => int.Parse(value)).ToArray();
                    if (args.Has("reply-to")) request["reply_to"] = args.Int("reply-to");
                    break;
                case "post":
                    args.Require(2); request["body"] = args.Word(1);
                    if (args.Has("reply-to")) request["reply_to"] = args.Int("reply-to");
                    if (args.Has("kind")) request["kind"] = args.Get("kind");
                    break;
                case "tail":
                    if (args.Count == 2) request["limit"] = args.Id(1);
                    else args.Require(1);
                    break;
                case "search": args.Require(2); request["query"] = args.Word(1); break;
                case "discussion":
                    if (args.Word(1) != "read" && args.Word(1) != "reply") throw new ArgumentException("请选择 read 或 reply。");
                    args.Require(args.Word(1) == "read" ? 3 : 4);
                    request["op"] = action + "." + args.Word(1);
                    request["ticket"] = args.Word(2);
                    if (args.Word(1) == "reply") request["body"] = args.Word(3);
                    break;
                case "presence":
                    args.Require(2); request["activity"] = args.Word(1); break;
                case "read":
                case "wait":
                    args.Require(1);
                    request["peek"] = args.Has("peek");
                    request["mentions"] = args.Has("mentions");
                    request["thinking"] = args.Has("thinking");
                    if (args.Has("since")) request["since"] = args.Int("since");
                    if (args.Has("timeout")) request["timeout"] = args.Int("timeout");
                    break;
                case "task":
                case "agent":
                case "decision":
                case "claim":
                    string sub = args.Word(1);
                    if (action == "claim" && sub != "release" && sub != "list")
                    {
                        args.Require(2); request["pattern"] = sub; break;
                    }
                    request["op"] = action + "." + sub;
                    if (sub == "list") { args.Require(2); break; }
                    switch (request.Text("op"))
                    {
                        case "task.add":
                            args.Require(3); request["title"] = args.Word(2); request["desc"] = args.Get("desc"); break;
                        case "decision.add":
                            args.Require(4); request["title"] = args.Word(2); request["body"] = args.Word(3); break;
                        case "task.contribute":
                            args.Require(3); request["id"] = args.Id(2); request["note"] = args.Get("note"); break;
                        case "decision.vote":
                            args.Require(3); request["id"] = args.Id(2); request["position"] = args.Get("position"); break;
                        case "decision.revise":
                            args.Require(4); request["id"] = args.Id(2); request["body"] = args.Word(3); break;
                        case "task.progress":
                            args.Require(3); request["id"] = args.Id(2); request["version"] = args.Int("version");
                            request["state"] = args.Get("state"); request["note"] = args.Get("note"); break;
                        case "claim.release":
                        case "task.claim":
                        case "task.update":
                            args.Require(3); request["id"] = args.Id(2);
                            if (sub == "update") request["state"] = args.Get("state");
                            break;
                        default: throw new ArgumentException("未知子命令，请使用 --help。");
                    }
                    break;
                default: throw new ArgumentException("未知命令，请使用 --help。");
            }
            if (args.Has("version")) request["version"] = args.Int("version");
            if (args.Has("task-id")) request["task_id"] = args.Int("task-id");
            if (args.Has("review")) request["review"] = true;
            if (args.Has("group")) request["group_name"] = args.Get("group");
            if (args.Has("visibility")) request["visibility"] = args.Get("visibility");
            if (args.Has("limit")) request["limit"] = args.Int("limit");
            if (args.Has("peek") && (action == "message" || action == "tail" || action == "search"))
                request["peek"] = true;
            return Client.Invoke(request, args.Get("as"));
        }

        static string Display(Map result)
        {
            if (result.ContainsKey("config")) return result.Text("config");
            if (result.ContainsKey("ping"))
            {
                Map p = result.Child("ping"), s = result.Child("stats");
                string board = p.Number("web_port") > 0 ? "http://127.0.0.1:" + p["web_port"] + "/" : "看板端口不可用";
                return p["name"] + " · 运行中 · PID " + p["pid"] + " · " + board + Environment.NewLine + p["home"] +
                    Environment.NewLine + "消息 " + s["messages"] + " · 成员 " + s["agents"] + " · 任务 " + s["tasks"];
            }
            if (result.ContainsKey("running")) return "已停止";
            if (result.ContainsKey("home")) return "已创建 " + result["name"] + " · " + result["home"];
            if (result.ContainsKey("item")) return FormatItem(result.Child("item"));
            if (result.ContainsKey("attachment")) return result.Child("attachment").Text("path");
            foreach (string field in new[] { "rooms", "messages", "tasks", "decisions", "agents", "claims" })
            {
                if (!result.ContainsKey(field)) continue;
                var lines = new List<string>();
                foreach (var row in (IEnumerable)result[field]) lines.Add(FormatItem(new Map((IDictionary<string, object>)row)));
                if (field == "messages")
                    foreach (var update in result.Rows("task_updates"))
                        lines.Add("任务更新（仅供参考） " + FormatItem(update));
                if (field == "messages")
                    foreach (var batch in result.Rows("decision_updates"))
                        foreach (var record in batch.Rows("decisions"))
                            lines.Add("消息 #" + batch.Text("message_id") + " 相关决策 " + FormatItem(record));
                if (lines.Count == 0) return result.Flag("timed_out") ? "等待超时" : "暂无记录";
                return string.Join(Environment.NewLine, lines);
            }
            return Shared.Json(result);
        }

        static string FormatItem(Map row)
        {
            if (row.ContainsKey("home")) return row.Text("name") + " · " + (row["status"] != null ? "运行中" : "已停止") + " · " + row["home"] + " " + row.Text("error");
            if (row.ContainsKey("cursor")) return row.Text("name") + " · 已读至 #" + row["cursor"];
            var values = new List<string> { "#" + row.Text("id") };
            if (row.Number("version") > 0) values.Add("v" + row.Text("version"));
            if (row.Number("reply_to") > 0) values.Add("回复 #" + row.Text("reply_to"));
            foreach (string key in new[] { "agent", "kind", "state", "status", "title", "pattern", "owner", "description", "body" })
                if (row.Text(key).Length > 0) values.Add(row.Text(key));
            var latest = row.Rows("progress").FirstOrDefault();
            if (latest != null) values.Add("最新进度 " + latest.Text("note"));
            else if (row.ContainsKey("progress") && row["progress"] is string) values.Add(row.Text("progress"));
            if (row.Number("truncated") != 0) values.Add("正文节选");
            if (row.Text("released_at").Length > 0) values.Add("已释放");
            foreach (var file in row.Rows("attachments"))
                values.Add("附件 " + file.Text("name") + " · " + file.Text("id"));
            return string.Join(" · ", values);
        }
    }

    internal sealed class Arguments
    {
        readonly List<string> words = new List<string>();
        readonly Map options = new Map();

        public Arguments(string[] args)
        {
            for (int i = 0; i < args.Length; ++i)
            {
                string arg = args[i];
                if (arg == "--") { words.AddRange(args.Skip(i + 1)); break; }
                if (!arg.StartsWith("--")) { words.Add(arg); continue; }
                var key = arg.Substring(2);
                switch (key)
                {
                    case "review": case "json": case "peek": case "mentions": case "thinking": case "no-start": case "default": case "team":
                        options[key] = true; break;
                    case "as": case "home": case "kind": case "timeout": case "since": case "limit":
                    case "desc": case "state": case "note": case "version": case "dir": case "port": case "chat-src":
                    case "project": case "codex": case "thread": case "ag-thread": case "ag-project":
                    case "ag-profile": case "ag-title": case "ag-existing": case "existing-profile": case "existing-title":
                    case "agentapi": case "admin": case "actions": case "confirm-id": case "reply-to":
                    case "task-id": case "visibility": case "group": case "position": case "refs": case "to": case "greeting": case "context": case "responsibility":
                        if (++i >= args.Length) throw new ArgumentException("缺少参数：" + arg);
                        options[key] = args[i]; break;
                    default: throw new ArgumentException("未知选项：" + arg);
                }
            }
        }
        public int Count { get { return words.Count; } }
        public string Get(string key) { return options.Text(key); }
        public bool Has(string key) { return options.ContainsKey(key); }
        public int Int(string key)
        {
            int number;
            if (!int.TryParse(Get(key), out number)) throw new ArgumentException("--" + key + " 需要整数。");
            return number;
        }
        public string Word(int index) { return index < words.Count ? words[index] : ""; }
        public int Id(int index)
        {
            int id;
            if (!int.TryParse(Word(index), out id) || id < 1) throw new ArgumentException("请输入正整数。");
            return id;
        }
        public void Require(int count)
        {
            if (words.Count != count) throw new ArgumentException("命令参数数量不正确，请使用 --help。");
        }
    }
}
