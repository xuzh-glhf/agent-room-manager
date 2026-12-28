using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgentRoom
{
    // Runs only in the explicitly connected project's managed listener. No
    // session credentials or raw client transcripts cross the IPC boundary.
    internal sealed partial class AntigravityClient
    {
        sealed class DeliveryException : Exception
        {
            public readonly string Reason;
            public DeliveryException(string reason) { Reason = reason; }
        }

        sealed class ModelChoice
        {
            public string Id, Wire;
            public string[] Aliases;
        }

        static string ModelKey(string value)
        {
            return Regex.Replace(value.ToLowerInvariant(), @"[^a-z0-9]+", "");
        }

        static Map ModelConfig()
        {
            return LocalCall(LanguageServer, "GetCascadeModelConfigData", new { }, 6000);
        }

        // The model picker supplies an API ID and a separate native model
        // enum. Never send a friendly label as an enum, or fall back to Flash.
        static ModelChoice ResolveModel(string profile, Map catalog = null)
        {
            var member = MemberId.Parse(profile);
            string id = GeminiModel.LaunchId(member);
            var keys = new HashSet<string>(StringComparer.Ordinal) {
                ModelKey(id), ModelKey(member.Title + member.Effort),
                ModelKey(member.Title + GeminiModel.EffortLabel(member.Effort))
            };
            Map data;
            try { data = catalog ?? ModelConfig(); }
            catch (Exception) { throw new DeliveryException("catalog"); }
            var models = data.Rows("clientModelConfigs").Where(c => !c.Flag("disabled")).ToList();
            var matches = models.Where(c => ModelKey(c.Text("modelId")) == ModelKey(id)).ToList();
            if (matches.Count == 0)
                matches = models.Where(c => keys.Contains(ModelKey(c.Text("label"))) ||
                    keys.Contains(ModelKey(c.Text("modelId")))).ToList();
            if (matches.Count == 0) throw new DeliveryException(models.Count > 0 ? "unavailable" : "catalog");
            var first = matches[0];
            string wire = first.Child("modelOrAlias").Text("model");
            if (string.IsNullOrEmpty(wire) || wire == "MODEL_UNSPECIFIED" ||
                matches.Any(m => m.Child("modelOrAlias").Text("model") != wire))
                throw new DeliveryException("model");
            return new ModelChoice { Id = first.Text("modelId") == "" ? id : first.Text("modelId"), Wire = wire,
                Aliases = keys.Concat(new[] { ModelKey(wire), ModelKey(first.Text("modelId")) }).Where(x => x != "").ToArray() };
        }

        volatile string verifiedModels = "";
        long nextCatalog;

        void RefreshModels()
        {
            if (Shared.Now < nextCatalog) return;
            nextCatalog = Shared.Now + 180000;
            ThreadPool.QueueUserWorkItem(_ => {
                try
                {
                    var data = ModelConfig();
                    var options = new List<string>();
                    foreach (var model in GeminiModel.Catalog)
                        foreach (var effort in model.Efforts)
                        {
                            string name = model.Profile(effort).Name;
                            try { ResolveModel(name, data); options.Add(name); }
                            catch (DeliveryException) { }
                        }
                    verifiedModels = options.Count == 0 ? "none" : string.Join(",", options);
                }
                catch (Exception) { verifiedModels = "unavailable"; }
            });
        }

        static bool MatchesModel(Map metadata, ModelChoice choice)
        {
            var info = metadata.Child("modelInfo");
            return new[] { metadata.Text("generatorModel"), metadata.Child("modelUsage").Text("model"), info.Text("modelId"), info.Text("displayName"),
                info.Text("modelName") }.Any(v => choice.Aliases.Contains(ModelKey(v)));
        }

        void ReportUsage(Room destination, CodexLink local, string code)
        {
            ThreadPool.QueueUserWorkItem(_ => {
                try
                {
                    var summary = new Map();
                    List<Map> models = new List<Map>();
                    try { summary = LocalCall(LanguageServer, "GetUserQuotaSummary", new { }, 6000).Child("summary"); }
                    catch (Exception) { }
                    if (summary.Count == 0)
                        try { summary = LocalCall(LanguageServer, "RetrieveUserQuotaSummary",
                            new { request = new { }, forceRefresh = false }, 6000).Child("response"); }
                        catch (Exception) { }
                    try { models = ModelConfig().Rows("clientModelConfigs").Where(c => !c.Flag("disabled")).ToList(); }
                    catch (Exception) { }
                    var data = Message("ag.usage");
                    data["listener"] = instance;
                    data["binding"] = local.key;
                    data["code"] = code;
                    data["report"] = UsageReport.Gemini(summary, models);
                    Ipc.Call(destination, data);
                }
                catch (Exception) { } // Never turn a quota lookup into a model invocation.
            });
        }

        Map ConfirmTarget(string target, Map work)
        {
            Guid guid;
            if (!Guid.TryParseExact(target, "D", out guid) || guid == Guid.Empty ||
                Paths.Same(target, thread) || Paths.Same(target, link.thread))
                throw new DeliveryException("project");
            var response = LocalCall(Conversations, "GetConversation", new { conversationId = target });
            var conversation = response.ContainsKey("conversation") ? response.Child("conversation") : response;
            string actual = conversation.Child("metadata").Text("projectId");
            string scope = work.Text("workspace");
            if (!Paths.Same(conversation.Text("id"), target) || string.IsNullOrEmpty(actual))
                throw new DeliveryException("project");
            if (scope == "ag:lookup" && work.Text("native") == "invite" && work.Text("mode") == "existing" &&
                !work.Flag("observeOnly") && Guid.TryParseExact(actual, "D", out guid) && guid != Guid.Empty)
                work["workspace"] = "ag:" + guid.ToString();
            else if (scope == "" ? !Paths.Same(actual, projectId) : !Paths.Same(scope, "ag:" + actual))
                throw new DeliveryException("project");
            return conversation;
        }

        Map DeliverySignal(Room destination, CodexLink local, Map work, string target, string state, string answer = null, string milestone = null)
        {
            var req = Message(answer == null ? "ag.delivery" : "ag.result");
            req["listener"] = instance;
            req["code"] = work.Text("code");
            req["target"] = target;
            req["binding"] = local.key;
            req["state"] = state;
            req["workspace"] = work.Text("workspace");
            req["profile"] = work.Text("profile");
            if (state == "ready")
            {
                req["input_id"] = work.Text("input_id");
                req["offset"] = work.Number("offset");
            }
            if (answer != null) req["body"] = answer;
            if (milestone != null) req["milestone"] = milestone;
            return Ipc.Call(destination, req);
        }

        static int StepCount(string target)
        {
            var status = LocalCall(LanguageServer, "GetConversationMetadata", new { conversationId = target });
            return status.Number("numSteps");
        }

        static string SendFailure(WebException error)
        {
            var response = error.Response as HttpWebResponse;
            if (response == null) return "uncertain";
            using (response)
            {
                if ((int)response.StatusCode == 401 || (int)response.StatusCode == 403) return "permission";
                if ((int)response.StatusCode == 429) return "quota";
                if ((int)response.StatusCode == 400) return "rejected";
                return "uncertain";
            }
        }

        void SendNative(Room destination, CodexLink local, Map work)
        {
            bool invite = work.Text("native") == "invite";
            var model = ResolveModel(work.Text("profile"));
            string target = work.Text("target");
            if (work.Flag("observeOnly"))
            {
                if (!invite) throw new DeliveryException("changed");
                CheckExistingReceipt(destination, local, work, target, model);
                return;
            }
            bool create = invite && work.Text("mode") == "new";
            if (create)
            {
                target = CreateMemberConversation(work.Text("title"), model.Id, work.Text("review") == "auto");
                RegisterTarget(destination, local, work, target);
            }
            var conversation = ConfirmTarget(target, work);
            int offset = StepCount(target);
            if (work.Flag("empty") && conversation.Child("annotations").Text("title") != work.Text("title"))
                throw new DeliveryException("project");
            if ((create || work.Flag("empty")) && offset != 0) throw new DeliveryException("occupied");
            if (conversation.Child("state").Text("runState") == "RUN_STATE_RUNNING")
                throw new DeliveryException("busy");
            string requestId = Guid.NewGuid().ToString();
            work["input_id"] = requestId;
            work["offset"] = offset;
            DeliverySignal(destination, local, work, target, "ready");
            string prompt = work.Text("prompt");
            // An agent notification on an empty conversation can be silently
            // dropped. Deliver the user's own task as a native conversation
            // turn, with exactly the selected model, ordinary client policy,
            // and a unique correlation ID. Never retry an uncertain send.
            try
            {
                LocalCall(LanguageServer, "SendUserCascadeMessage", new {
                    cascadeId = target, clientMessageId = requestId, items = new[] { new { text = prompt } },
                    cascadeConfig = new { plannerConfig = new {
                        requestedModel = new { model = model.Wire }, planModel = model.Wire
                    } }
                }, 16000);
            }
            catch (WebException ex)
            {
                string reason = SendFailure(ex);
                if (reason != "uncertain") throw new DeliveryException(reason);
            }
            catch (InvalidDataException) { } // A missing acknowledgement is not a resend instruction.
            string pinned = target;
            ThreadPool.QueueUserWorkItem(_ => {
                try { WatchNative(destination, local, work, pinned, requestId, model, offset); }
                catch (DeliveryException e) { ReportFailure(destination, local, work, e.Reason); }
                catch (Exception) { ReportFailure(destination, local, work, "observe"); }
            });
        }

        static bool SameInput(Map user, string requestId, string prompt)
        {
            string id = user.Text("clientMessageId");
            if (id != "" && requestId != "") return id == requestId;
            string original = prompt.Replace("\r\n", "\n").Trim();
            if (original == "") return false;
            var content = new[] { string.Concat(user.Rows("items").Select(i => i.Text("text"))),
                user.Text("query"), user.Text("userResponse") };
            return content.Any(t => t.Replace("\r\n", "\n").Trim() == original);
        }

        static Map ReadSteps(string target, int offset)
        {
            return LocalCall(LanguageServer, "GetCascadeTrajectorySteps", new {
                cascadeId = target, stepOffset = offset, disableRehydration = true,
                trajectoryVerbosity = "CLIENT_TRAJECTORY_VERBOSITY_PROD_UI"
            }, 7000);
        }

        static string AnswerText(Map answer)
        {
            if (answer.Rows("toolCalls").Any()) return "";
            string text = answer.Text("modifiedResponse");
            return string.IsNullOrWhiteSpace(text) ? answer.Text("response").Trim() : text.Trim();
        }

        // A tool may fail and be followed by a successful fallback in the
        // same turn. Clear any earlier candidate, then keep watching. Older
        // clients omit status on completed planner responses.
        static bool FailedStep(Map step)
        {
            switch (step.Text("status"))
            {
                case "CORTEX_STEP_STATUS_ERROR":
                case "CORTEX_STEP_STATUS_CANCELED":
                case "CORTEX_STEP_STATUS_INTERRUPTED":
                case "CORTEX_STEP_STATUS_INVALID":
                case "CORTEX_STEP_STATUS_CLEARED":
                case "CORTEX_STEP_STATUS_HALTED": return true;
                default: return false;
            }
        }

        static bool CompleteStep(Map step)
        {
            return step.Text("status") == "" || step.Text("status") == "CORTEX_STEP_STATUS_DONE";
        }

        // Reconciliation is a read-only operation on the original invocation.
        // It has no code path to CreateConversation or SendUserCascadeMessage.
        void CheckExistingReceipt(Room destination, CodexLink local, Map work, string target, ModelChoice model)
        {
            var conversation = ConfirmTarget(target, work);
            if (conversation.Child("state").Text("runState") == "RUN_STATE_RUNNING")
                throw new DeliveryException("busy");
            if (work.Text("input_id") == "" && (!work.Flag("empty") ||
                conversation.Child("annotations").Text("title") != work.Text("title")))
                throw new DeliveryException("project");
            int offset = work.Number("offset");
            var steps = ReadSteps(target, offset).Rows("steps");
            bool seen = false;
            string final = "";
            Map meta = null;
            foreach (var step in steps)
            {
                if (step.ContainsKey("userInput"))
                {
                    if (seen) throw new DeliveryException("changed");
                    seen = SameInput(step.Child("userInput"), work.Text("input_id"), work.Text("prompt"));
                }
                if (!seen) continue;
                if (!CompleteStep(step)) { final = ""; meta = null; continue; }
                if (!step.ContainsKey("plannerResponse")) continue;
                var answer = step.Child("plannerResponse");
                meta = step.Child("metadata");
                final = AnswerText(answer);
            }
            if (!seen) throw new DeliveryException("notfound");
            if (final == "" || meta == null) throw new DeliveryException("notfinal");
            if (!MatchesModel(meta, model)) throw new DeliveryException(meta.Text("generatorModel") == "" &&
                meta.Child("modelUsage").Text("model") == "" ? "unverified" : "mismatch");
            DeliverySignal(destination, local, work, target, "completed", final);
        }

        // Restrict reads to the steps created after this task. Never relay
        // reasoning, tool arguments, previous turns, or a later manual reply.
        void WatchNative(Room destination, CodexLink local, Map work, string target, string requestId,
            ModelChoice model, int offset)
        {
            bool seen = false;
            int idleCount = 0, errors = 0;
            long since = Shared.Now;
            string final = null;
            string marker = work.Text("board_marker");
            var sent = new HashSet<string>();
            bool actual = false, stepFailed = false;
            while (true)
            {
                Thread.Sleep(seen ? 2800 : 1200);
                try { DeliverySignal(destination, local, work, target, seen ? "read" : "waiting"); }
                catch (Exception) { return; } // cancelled, expired, changed listener or room stopped
                try
                {
                    string run = ConfirmTarget(target, work).Child("state").Text("runState");
                    int count = StepCount(target);
                    if (count < offset || (seen && count == offset)) throw new DeliveryException("changed");
                    if (count > offset)
                    {
                        var steps = ReadSteps(target, offset).Rows("steps").ToList();
                        foreach (var step in steps)
                        {
                            if (step.ContainsKey("userInput"))
                            {
                                var user = step.Child("userInput");
                                if (!SameInput(user, requestId, work.Text("prompt"))) throw new DeliveryException("changed");
                                if (!seen) DeliverySignal(destination, local, work, target, "read");
                                seen = true;
                            }
                            if (!seen) continue;
                            if (!CompleteStep(step))
                            {
                                // Never publish a partial answer or recycle a
                                // progress message that preceded a failed tool.
                                stepFailed |= FailedStep(step);
                                final = null;
                                continue;
                            }
                            if (!step.ContainsKey("plannerResponse")) continue;
                            var answer = step.Child("plannerResponse");
                            // Forward only a complete, explicitly marked public progress line.
                            // Never forward the planning trace, tool names, arguments or output.
                            if (marker.Length > 0 && sent.Count < 16 && MatchesModel(step.Child("metadata"), model))
                            {
                                string line = answer.Text("modifiedResponse");
                                if (string.IsNullOrWhiteSpace(line)) line = answer.Text("response");
                                line = line.Trim();
                                if (line.Length <= 1400 && line.StartsWith(marker, StringComparison.Ordinal) &&
                                    line.EndsWith("}") && !line.Contains("\n") && sent.Add(line))
                                    DeliverySignal(destination, local, work, target, "read", null, line);
                            }
                            final = null;
                            if (answer.Rows("toolCalls").Any()) continue;
                            string body = AnswerText(answer);
                            if (body == "") continue;
                            actual = MatchesModel(step.Child("metadata"), model);
                            final = body;
                        }
                        // Revisit the current last step until generation has
                        // finished, including the client-supplied model fields.
                        if (steps.Count == 0) throw new InvalidDataException();
                        int end = offset + steps.Count;
                        offset = end < count ? end : end - 1;
                        if (end != count) { idleCount = 0; errors = 0; continue; }
                    }
                    if (!seen && run == "RUN_STATE_RUNNING") since = Shared.Now;
                    if (!seen && run == "RUN_STATE_IDLE" && Shared.Now - since > 55000) throw new DeliveryException("empty");
                    if (seen && run == "RUN_STATE_IDLE")
                    {
                        if (++idleCount >= 2 && final != null)
                        {
                            if (!actual) throw new DeliveryException("mismatch");
                            DeliverySignal(destination, local, work, target, "completed", final);
                            return;
                        }
                        if (idleCount >= 6) throw new DeliveryException(stepFailed ? "execution" : "noanswer");
                    }
                    else idleCount = 0;
                    errors = 0;
                }
                catch (DeliveryException) { throw; }
                catch (Exception)
                {
                    if (++errors >= 4) throw new DeliveryException("observe");
                }
            }
        }

        void ReportFailure(Room destination, CodexLink local, Map work, string reason)
        {
            var failed = Message("ag.failed");
            failed["binding"] = local.key;
            failed["listener"] = instance;
            failed["code"] = work.Text("code");
            failed["reason"] = reason;
            try { Ipc.Call(destination, failed); }
            catch (Exception) { } // A cancelled or already completed turn needs no additional report.
        }
    }
}
