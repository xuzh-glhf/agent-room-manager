// Offline contract fixture. Compiled only by test_admin.py, into a
// disposable test folder. Neither model client is used by the test suite.
using System;
using System.Collections.Generic;
using System.Collections;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

static class MockClient
{
    const string Primary = "00000000-0000-4000-8000-000000000001";
    const string Member = "00000000-0000-4000-8000-000000000002";
    const string Fresh = "00000000-0000-4000-8000-000000000003";
    const string Project = "00000000-0000-4000-8000-000000000005";
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    static string clientId = "";
    static string queuedThread = "";
    static string projectRoot;
    static string projectAnswer;
    static bool pendingProject;

    static object Thread(string id)
    {
        return new { id, name = id == Primary ? "Admin" : "已保存的对话",
            cwd = id == "00000000-0000-4000-8000-000000000099" ? Path.GetTempPath() : Environment.CurrentDirectory,
            ephemeral = false, model = "gpt-6.3-astra", reasoningEffort = id == Member ? "ultra" : "high",
            status = new { type = "notLoaded" } };
    }

    static void Record(string file, object value)
    {
        File.AppendAllText(file, Json.Serialize(value) + "\n", Utf8);
    }

    static object Answer(string method, Dictionary<string, object> args)
    {
        switch (method)
        {
            case "model/list":
                return new { data = new[] { new { model = "gpt-6.3-astra", supportedReasoningEfforts = new[] {
                    new { reasoningEffort = "high" }, new { reasoningEffort = "ultra" }, new { reasoningEffort = "persistent" } } } } };
            case "project/list": return new { data = new[] { new { id = "fixture-project", name = "其他项目",
                roots = new[] { new { path = Path.GetTempPath() } } } } };
            case "thread/read":
                if ((string)args["threadId"] == Project)
                {
                    if (pendingProject && File.Exists("project-activity.txt"))
                    {
                        string flag = File.ReadAllText("project-activity.txt", Utf8);
                        return new { thread = new { id = Project, ephemeral = true,
                            status = new { type = flag == "idle" || flag == "notLoaded" ? flag : "active",
                                activeFlags = flag.StartsWith("waiting") ? new[] { flag } : new string[0] } } };
                    }
                    if (pendingProject) CompleteProject();
                    return new { thread = new { id = Project, ephemeral = true, status = new { type = "idle" } } };
                }
                return new { thread = Thread((string)args["threadId"]) };
            case "thread/fork":
                Record("project.jsonl", args);
                var path = (string)args["cwd"];
                projectRoot = path;
                var roots = File.Exists("wrong-roots.flag") ? new[] { path, Environment.CurrentDirectory } : new[] { path };
                var readOnly = (string)args["permissions"] == ":read-only";
                return new { thread = new { id = Project, forkedFromId = args["threadId"], ephemeral = true,
                        cwd = path, status = new { type = "idle" }, environments = new[] {
                            new { environmentId = "local", cwd = path, runtimeWorkspaceRoots = roots } } },
                    cwd = path, runtimeWorkspaceRoots = roots, model = args["model"], reasoningEffort = "ultra",
                    activePermissionProfile = new { id = args["permissions"] }, approvalPolicy = "on-request",
                    sandbox = readOnly ? (object)new { type = "readOnly", networkAccess = false } :
                        new { type = "workspaceWrite", writableRoots = new string[0], networkAccess = false } };
            case "thread/list": return new { data = new[] { Thread(Primary), Thread(Member), Thread("00000000-0000-4000-8000-000000000099") } };
            case "account/rateLimits/read":
                return new { rateLimits = new { primary = new { usedPercent = 25, windowDurationMins = 300 },
                    credits = new { balance = "5.5", hasCredits = true } } };
            case "thread/start":
                Record("start.jsonl", args);
                return new { thread = Thread(Fresh), model = args["model"],
                    runtimeWorkspaceRoots = args.ContainsKey("runtimeWorkspaceRoots") ? args["runtimeWorkspaceRoots"] : null };
            case "config/read":
                return new { config = new { sandbox_mode = File.Exists("readonly.flag") ? "read-only" : null } };
            case "permissionProfile/list":
                return new { data = new[] { new { id = ":workspace", allowed = true } } };
            case "thread/queue/list":
                if (queuedThread == Member && File.Exists("member-queued.flag"))
                    return new { data = new[] { new { id = "other", clientUserMessageId = "first" },
                        new { id = "pending", clientUserMessageId = clientId } } };
                if (File.Exists("workspace-busy.flag"))
                    return new { data = new[] { new { id = "outside" } } };
                return new { data = new object[0] };
            case "thread/resume":
                if ((string)args["threadId"] == Member && File.Exists("native-writable.flag"))
                {
                    string cwd = Environment.CurrentDirectory;
                    return new { thread = new { id = Member, name = "可写原对话", cwd,
                            environments = new[] { new { environmentId = "local", cwd, runtimeWorkspaceRoots = new[] { cwd } } },
                            model = "gpt-6.3-astra", reasoningEffort = "ultra", status = new { type = "idle" } },
                        cwd, runtimeWorkspaceRoots = new[] { cwd }, model = "gpt-6.3-astra", reasoningEffort = "ultra",
                        activePermissionProfile = new { id = ":workspace" },
                        sandbox = new { type = "workspaceWrite", writableRoots = new string[0], networkAccess = false } };
                }
                return new { thread = new { id = args["threadId"], name = "本房间创建", cwd = Environment.CurrentDirectory,
                    environments = new[] { new { environmentId = "local", cwd = Environment.CurrentDirectory,
                        runtimeWorkspaceRoots = new[] { Environment.CurrentDirectory, Path.Combine(Environment.CurrentDirectory, "data") } } },
                    model = "gpt-6.3-astra", reasoningEffort = "high", status = new { type = "idle" } },
                    model = "gpt-6.3-astra", reasoningEffort = "high", cwd = Environment.CurrentDirectory,
                    activePermissionProfile = new { id = ":read-only" } };
            case "thread/settings/update":
                Record("restore.jsonl", args);
                return new {};
            case "turn/start":
            case "thread/queue/add":
                clientId = (string)args["clientUserMessageId"];
                queuedThread = (string)args["threadId"];
                Record("codex.jsonl", args);
                if (queuedThread == Project)
                {
                    ProjectNotice(new { type = "userMessage", clientId });
                    if (File.Exists("mixed-input.flag")) ProjectNotice(new { type = "userMessage", clientId = "other" });
                    if (File.Exists("project-fetch.txt"))
                    {
                        var reports = File.ReadAllLines("project-fetch.txt", Utf8);
                        int next = File.ReadAllLines("project.jsonl", Utf8).Length - 1;
                        if (next < reports.Length)
                        {
                            var part = (Dictionary<string, object>)((IList)args["input"])[0];
                            projectAnswer = System.Text.RegularExpressions.Regex.Match((string)part["text"],
                                @"\[\[room:board:[0-9a-f]{12}\]\]").Value + reports[next];
                        }
                    }
                    if (File.Exists("project-command.txt"))
                    {
                        var mode = File.ReadAllText("project-command.txt", Utf8);
                        Console.WriteLine(Json.Serialize(new { method = "item/started", @params = new {
                            threadId = Project, turnId = "one-turn", item = new { id = "file-call", type = "commandExecution" } } }));
                        Console.WriteLine(Json.Serialize(new { id = "review", method = "item/commandExecution/requestApproval",
                            @params = new { threadId = Project, turnId = mode == "wrong-turn" ? "other" : "one-turn",
                                itemId = mode == "unknown" ? "other" : "file-call", environmentId = "local", kind = "command",
                                cwd = mode == "outside" ? Environment.CurrentDirectory : projectRoot,
                                command = mode == "other" ? "git status" : "sftp.exe -h",
                                availableDecisions = new[] { "accept", "cancel" } } }));
                        return new { turn = new { id = "one-turn" } };
                    }
                    pendingProject = File.Exists("project-activity.txt") &&
                        (!File.Exists("hold-peer.flag") || File.ReadAllLines("project.jsonl", Utf8).Length > 1);
                    if (!pendingProject) CompleteProject();
                    return new { turn = new { id = "one-turn" } };
                }
                if (queuedThread == Member && File.Exists("member-queued.flag"))
                    return new { queuedSubmission = new { id = "pending", clientUserMessageId = clientId } };
                return new {};
            case "thread/turns/list":
                if (args.ContainsKey("itemsView") && (string)args["itemsView"] == "notLoaded")
                    return new { data = new[] { new { id = "parent-turn", status = "completed" } } };
                if (queuedThread == Member && File.Exists("member-queued.flag"))
                    return new { data = new object[0] };
                var file = "reply-" + clientId + ".txt";
                var user = new { type = "userMessage", clientId };
                if (queuedThread == Member && File.Exists("mixed-input.flag"))
                    return new { data = new[] { new { status = "completed", items = new object[] { user,
                        new { type = "userMessage", clientId = "other-client" },
                        new { type = "agentMessage", phase = "final_answer", text = "unrelated-private-output" } } } } };
                if ((queuedThread == Member && File.Exists("member-thinking.flag")) ||
                    (queuedThread == Fresh && File.Exists("fresh-thinking.flag")))
                    return new { data = new[] { new { items = new[] { user }, status = "inProgress" } } };
                if (queuedThread == Primary && !File.Exists(file))
                    return new { data = new[] { new { items = new[] { user }, status = "interrupted" } } };
                if (queuedThread == Member && !File.Exists(file)) file = "member-reply.txt";
                if (queuedThread == Fresh && !File.Exists(file)) file = "fresh-reply.txt";
                var text = File.Exists(file) ? File.ReadAllText(file, Utf8) : "{\"joined\":true}";
                var items = new object[] { user,
                    new { type = "agentMessage", phase = "commentary", text = "private progress" },
                    new { type = "agentMessage", phase = "final_answer", text } };
                return new { data = new[] { new { items, status = "completed" } } };
            default: return new {};
        }
    }

    static void CompleteProject()
    {
        pendingProject = false;
        ProjectNotice(new { type = "agentMessage", phase = "final_answer", text = projectAnswer ?? "项目工作已完成。" });
        Console.WriteLine(Json.Serialize(new { method = "turn/completed",
            @params = new { threadId = Project, turn = new { id = "one-turn", status = "completed" } } }));
    }

    static void ProjectNotice(object item)
    {
        Console.WriteLine(Json.Serialize(new { method = "item/completed", @params = new {
            threadId = Project, turnId = "one-turn", item } }));
    }

    static void Main(string[] args)
    {
        Console.OutputEncoding = Utf8;
        if (args[0] == "agentapi")
        {
            if (args[1] == "get-conversation-metadata")
                Console.WriteLine(Json.Serialize(new { response = new { conversationMetadata = new {
                    metadata = new { projectId = "00000000-0000-4000-8000-000000000004" } } } }));
            else
            {
                Record("antigravity.jsonl", args);
                Console.WriteLine("{\"response\":{}}");
            }
            return;
        }
        using (var input = new StreamReader(Console.OpenStandardInput(), Utf8))
        {
            string line;
            while ((line = input.ReadLine()) != null)
            {
                var message = Json.Deserialize<Dictionary<string, object>>(line);
                if (!message.ContainsKey("id")) continue;
                if (!message.ContainsKey("method") && (string)message["id"] == "review")
                {
                    Record("review.jsonl", message);
                    CompleteProject();
                    continue;
                }
                var response = Answer((string)message["method"], (Dictionary<string, object>)message["params"]);
                Console.WriteLine(Json.Serialize(new { jsonrpc = "2.0", id = message["id"], result = response }));
            }
        }
    }
}
