using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // A receipt is a report from a specific native conversation. This
        // service never interprets paths as commands, opens an agent file,
        // grants write access, or runs a transport on either participant.
        void InitializeFileExchanges()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_file_steps(
                message INTEGER PRIMARY KEY,offer INTEGER NOT NULL,topic INTEGER NOT NULL,
                sender TEXT NOT NULL,receiver TEXT NOT NULL,source_key TEXT NOT NULL,target_key TEXT NOT NULL,
                filename TEXT NOT NULL,destination TEXT NOT NULL,method TEXT NOT NULL,direction TEXT NOT NULL,
                digest TEXT NOT NULL,state TEXT NOT NULL)");
            db.Query("CREATE INDEX IF NOT EXISTS room_file_offer ON room_file_steps(offer,message)");
            db.Query("CREATE INDEX IF NOT EXISTS room_file_topic ON room_file_steps(topic,offer)");
        }

        string ExecutionProject(Map actor)
        {
            string project = ProjectLabel(actor);
            if (project != "") return project;
            if (actor.Text("client") == "antigravity") return "Antigravity 当前项目";
            return link == null ? "" : Path.GetFileName(link.project);
        }

        string ExecutionHost(Map actor)
        {
            string key = actor.Text("workspace");
            if (!CodexWorkspace.IsRemote(key)) return "";
            string label = bridge.MachineLabel(key, actor.Text("target"));
            if (label != "") return label;
            var row = db.One("SELECT host FROM room_projects WHERE id=?", key);
            return row == null ? "远程主机" : row.Text("host");
        }

        string MachineKey(Map actor)
        {
            string key = actor.Text("workspace");
            if (!CodexWorkspace.IsRemote(key)) return "local";
            string machine = bridge.Machine(key, actor.Text("target"));
            return machine != "" ? machine : "remote-" + Shared.Digest(ExecutionHost(actor));
        }

        Map FileLocationSummary(Map actor)
        {
            string machine = MachineKey(actor);
            return new Map { { "agent", names.Display(actor.Text("reader")) },
                { "machine", machine == "local" ? "local" : "remote-" + Shared.Digest(machine).Substring(0, 10) },
                { "host", ExecutionHost(actor) }, { "project", ExecutionProject(actor) } };
        }

        IEnumerable<Map> Endpoints(Discussion session)
        {
            // Only recipients of the user's actual instruction. A participant
            // brought in solely by a quotation is not an extra file recipient.
            return (session.Addressees ?? session.Members).Where(CurrentMember);
        }

        List<Map> FileLocations(Discussion session)
        {
            var actors = Endpoints(session).ToList();
            if (!actors.Any(a => a.Text("reader") == session.Speaker.Text("reader"))) actors.Add(session.Speaker);
            return actors.Select(FileLocationSummary).ToList();
        }

        List<Map> FilePlansFor(Discussion session)
        {
            // Bind both ends to the precise membership, including re-invites.
            // A follow-up can continue via a direct user reply to a receipt.
            // A peer reply may see only the specific sender's record when
            // both ends were addressed in the same original user request.
            var source = session.Peer ? session.Requester : session;
            var reader = session.Speaker.Text("reader");
            if (source == null || source.Peer || (session.Peer && (session.Origin == null ||
                !Endpoints(source).Any(m => m.Text("reader") == reader)))) return new List<Map>();
            var result = db.Query(@"SELECT f.* FROM room_file_steps f WHERE f.message IN
                (SELECT max(message) FROM room_file_steps WHERE offer IN
                    (SELECT offer FROM room_file_steps WHERE topic=? OR message=?) GROUP BY offer)
                AND (f.sender=? OR f.receiver=?) ORDER BY f.message DESC LIMIT 12",
                source.Topic, source.Parent, reader, reader);
            if (result.Count == 0) return result;
            var channels = Speakers().ToDictionary(m => m.Text("reader"), TaskContact);
            return result.Where(row => StillPaired(row, channels) && (!session.Peer ||
                row.Text("sender") == session.Origin.Text("reader") && row.Text("receiver") == reader)).ToList();
        }

        static bool StillPaired(Map row, Dictionary<string,string> channels)
        {
            string source, target;
            return channels.TryGetValue(row.Text("sender"), out source) && source == row.Text("source_key") &&
                channels.TryGetValue(row.Text("receiver"), out target) && target == row.Text("target_key");
        }

        Map[] VisibleFilePlans(Discussion session)
        {
            return session.FilePlans.Select(row => new Map {
                { "id", row["offer"] }, { "state", row["state"] }, { "message", row["message"] },
                { "from", names.Display(row.Text("sender")) }, { "to", names.Display(row.Text("receiver")) },
                { "file", row["filename"] }, { "destination", row["destination"] },
                { "method", row["method"] }, { "direction", row["direction"] }, { "sha256", row["digest"] }
            }).ToArray();
        }

        string FileRules(Discussion session)
        {
            string rule = "只直接操作所在机器的文件。";
            var endpoints = Endpoints(session).ToList();
            if (endpoints.Count > 1)
                rule += "同机共享目录先分工，修改前重读并保留他人改动。";
            rule += MemberId.DirectTransfer;
            if (session.FilePlans.Count > 0 || endpoints.Any(p => MachineKey(p) != MachineKey(session.Speaker)))
                rule += "旧版 offer / accept 仅作记录，不再等待。拉取由接收方发起，推送由发送方发起，已有约定可复用。" +
                    "用正文报告实际字节数和校验结果，受阻说清哪一步。勿把提交申请当作交付。";
            return rule;
        }

        static bool RelativeArtifact(string value)
        {
            if (value == "" || value.Length > 240 || value.StartsWith("/") || value.Contains("\\") ||
                !Regex.IsMatch(value, @"\A[\p{L}\p{M}\p{N} _.,+()\-/]+\z")) return false;
            foreach (string part in value.Split('/'))
            {
                if (part == "" || part != part.Trim() || part.EndsWith(".") || part.StartsWith("-") ||
                    Regex.IsMatch(part, @"^(?:\.env(?:\..*)?|\.ssh|\.git|\.gnupg|\.aws|\.codex|\.agentpet|id_rsa|id_ed25519|.*\.(?:pem|key|pfx|p12)|(?:aux|con|prn|nul|com\d|lpt\d)(?:\..*)?)$", RegexOptions.IgnoreCase))
                    return false;
            }
            return true;
        }

        void RecordFileExchange(Discussion session, Map report, int message)
        {
            if (session.AnnotationError != null)
            {
                CardReceipt(session, message, 0, session.TransferError ? "transfer" : "annotation", "rejected", session.AnnotationError);
                return;
            }
            if (!report.ContainsKey("transfer")) return;
            var action = report.Child("transfer");
            Action<string> reject = detail => CardReceipt(session, message, 0, "transfer", "rejected",
                detail + "。此回执只影响旧版记录，成员可按已有用户授权自行直传。");
            if (session.Peer && (session.FilePlans.Count == 0 || action.Text("op") == "offer"))
            { reject("同伴回复只能更新双方已有的交接记录"); return; }
            string actor = session.Speaker.Text("reader"), op = action.Text("op");
            if (!session.CardActionsAllowed || !Endpoints(session).Any(p => p.Text("reader") == actor))
            { reject("仅限本次用户指令的直接收件人"); return; }
            string digest = BoardText(action, "sha256", 64).ToLowerInvariant();
            string state, detailText;
            Map plan;
            if (op == "offer")
            {
                string recipient = BoardText(action, "to", 100).TrimStart('@', '＠');
                var peer = Endpoints(session).FirstOrDefault(m => Paths.Same(names.Display(m.Text("reader")), recipient));
                if (peer == null || MachineKey(session.Speaker) == MachineKey(peer))
                { reject("请指定本次任务中另一台机器上的收件人"); return; }
                string source = BoardText(action, "file", 240).Replace('\\', '/');
                string destination = BoardText(action, "destination", 240).Replace('\\', '/');
                string method = BoardText(action, "method", 12).ToLowerInvariant(), direction = action.Text("direction");
                if (!RelativeArtifact(source) || !RelativeArtifact(destination) ||
                    !Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z") ||
                    !new[] { "scp", "sftp", "rsync", "shared", "https" }.Contains(method) ||
                    (direction != "push" && direction != "pull") ||
                    action.Keys.Except(new[] { "op", "to", "file", "destination", "sha256", "method", "direction" }).Any())
                { reject("请提供项目内的相对文件路径、传输方式、方向和 SHA-256，勿附命令或凭据"); return; }
                plan = new Map { { "offer", message }, { "sender", actor }, { "receiver", peer.Text("reader") },
                    { "source_key", TaskContact(session.Speaker) }, { "target_key", TaskContact(peer) },
                    { "filename", source }, { "destination", destination }, { "method", method },
                    { "direction", direction }, { "digest", digest } };
                state = "offered";
                detailText = "已记录与 " + MemberTitle(names.Display(peer.Text("reader"))) + " 的交接意向，按约定直传 · " + method +
                    (direction == "push" ? " 推送" : " 拉取") + " · " + Short(source, 50) + " → " + Short(destination, 50);
            }
            else
            {
                plan = session.FilePlans.FirstOrDefault(p => p.Number("offer") == action.Number("id"));
                if (plan == null || action.Keys.Except(op == "verify" ? new[] { "op", "id", "sha256" } : new[] { "op", "id" }).Any() ||
                    !StillPaired(plan, Speakers().ToDictionary(m => m.Text("reader"), TaskContact)) ||
                    db.One("SELECT max(message) AS last_step FROM room_file_steps WHERE offer=?", plan["offer"]).Number("last_step") != plan.Number("message"))
                { reject("未找到匹配的有效交接记录"); return; }
                string previous = plan.Text("state");
                bool receiver = plan.Text("receiver") == actor, push = plan.Text("direction") == "push";
                if (op == "accept" && receiver && previous == "offered")
                { state = "accepted"; detailText = "接收方已确认 · 等待" + (push ? "发送方推送" : "接收方拉取"); }
                else if (op == "sent" && !receiver && push && (previous == "offered" || previous == "accepted"))
                { state = "sent"; detailText = "发送方已报告传输 · 等待接收方校验"; }
                else if (op == "verify" && receiver && (previous == "offered" || previous == "accepted" || previous == "sent") &&
                    Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z"))
                {
                    bool matched = digest == plan.Text("digest");
                    state = matched ? "verified" : "failed";
                    detailText = matched ? "两端报告的 SHA-256 一致" : "摘要不一致，请勿使用该文件";
                }
                else if (op == "decline" && receiver && previous == "offered")
                { state = "declined"; detailText = "接收方已拒绝"; }
                else if (op == "failed" && (previous == "offered" || previous == "accepted" || previous == "sent"))
                { state = "failed"; detailText = "交接中止"; }
                else { reject("回执与交接状态、参与方或摘要格式不符"); return; }
            }
            db.Query(@"INSERT INTO room_file_steps(message,offer,topic,sender,receiver,source_key,target_key,
                filename,destination,method,direction,digest,state) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)",
                message, plan["offer"], session.Topic, plan["sender"], plan["receiver"], plan["source_key"],
                plan["target_key"], plan["filename"], plan["destination"], plan["method"], plan["direction"], plan["digest"], state);
            CardReceipt(session, message, 0, "transfer", state == "failed" || state == "declined" ? "blocked" : "applied",
                "#" + plan.Number("offer") + " · " + detailText);
        }
    }
}
