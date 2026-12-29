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
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    static string clientId = "";
    static string queuedThread = "";

    static object Thread(string id)
    {
        return new { id, name = id == Primary ? "Admin" : "已保存的对话",
            cwd = id == "00000000-0000-4000-8000-000000000099" ? Path.GetTempPath() : Environment.CurrentDirectory,
            ephemeral = false, model = "gpt-6.3-astra", reasoningEffort = id == Member ? "ultra" : "high" };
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
            case "thread/read": return new { thread = Thread((string)args["threadId"]) };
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
                if (queuedThread == Member && File.Exists("member-queued.flag"))
                    return new { queuedSubmission = new { id = "pending", clientUserMessageId = clientId } };
                return new {};
            case "thread/turns/list":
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
                var response = Answer((string)message["method"], (Dictionary<string, object>)message["params"]);
                Console.WriteLine(Json.Serialize(new { jsonrpc = "2.0", id = message["id"], result = response }));
            }
        }
    }
}
