using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        void AttachReception(Discussion session, string access, string primary)
        {
            var member = WorkSetting(MemberScope(session.Speaker));
            var config = SftpRoute.Unseal(member.Text("sftp_grant"), access);
            if (config == null) return;
            if (session.Peer && config.Text("partner") != MemberScope(session.Origin)) return;
            session.Reception = SftpRoute.From(config, primary);
            session.ReceiveGrant = access;
        }

        // An inbound handoff is much narrower than project access. Only a
        // first-hop question from the pinned sender on the very same owner's
        // dispatch to BOTH members can use it. A quote conveys no authority.
        bool SharedHandoff(Discussion child)
        {
            var request = child.Requester;
            if (child.Mode != "ask" || child.Depth != 1 || child.Review || child.RetryOf != 0 ||
                request == null || request.Mode != "direct" || request.RetryOf != 0 || request.Cancelled ||
                request.UserBindings == null || child.Origin == null || !CurrentMember(child.Origin) ||
                !CodexWorkspace.IsRemote(child.Origin.Text("workspace")) || !LocalCodex(child.Speaker) ||
                TaskContact(child.Origin) != TaskContact(request.Speaker)) return false;
            foreach (var person in new[] { child.Speaker, child.Origin })
            {
                string binding;
                if (!request.UserBindings.TryGetValue(TaskContact(person), out binding) ||
                    binding != WorkBinding(person, EffectiveWorkPaths(person))) return false;
            }
            return db.One("SELECT 1 FROM messages WHERE id=? AND agent='web'", request.Topic) != null;
        }

        void AttachPeerReception(Discussion child)
        {
            if (!SharedHandoff(child)) return;
            var paths = EffectiveWorkPaths(child.Speaker);
            string access = ProjectAccess(child.Speaker, paths);
            if (access != "") AttachReception(child, access, paths[0]);
        }

        void CheckProjectTurn(Discussion session)
        {
            if (!session.Peer) CheckWriteAccess(session);
            if (session.Reception == null && !session.Peer) return;
            var actor = session.Speaker;
            var paths = EffectiveWorkPaths(actor);
            if (session.Reception == null || !CurrentMember(actor) || paths.Length == 0 ||
                session.Reception.Primary != paths[0] || session.ReceiveGrant == "" ||
                session.ReceiveGrant != ProjectAccess(actor, paths) ||
                (session.Peer && (session.WriteRoot != null || !SharedHandoff(session) ||
                    session.Reception.Partner != MemberScope(session.Origin))))
                throw new InvalidOperationException("接收授权、目录或交接成员已变化。");
            CheckProjectRoot(paths[0]);
        }

        // Never install this tool in the original window or a global MCP file.
        // The unguessable handle is sent only to the helper, never to a prompt.
        Map FileToolSettings(Discussion session)
        {
            if (session.Reception == null) return null;
            session.FileToken = Shared.Secret();
            var server = new {
                command = typeof(RoomStore).Assembly.Location, args = new[] { "__receive" },
                env = new { ROOM_HOME = room.Home, AGENT_ROOM_RECEIVE = session.FileToken },
                enabled_tools = new[] { "room_sftp_pull" },
                tools = new { room_sftp_pull = new { approval_mode = "approve" } },
                startup_timeout_sec = 10, tool_timeout_sec = 140
            };
            return new Map { { "agent_room_files", server } };
        }

        bool MayReceive(Discussion session, string token, string ticket, CodexLink owner)
        {
            if (!IsCurrent(session, ticket) || session.Cancelled || session.FileToken != token ||
                session.Reception == null || !session.Sent || owner != link) return false;
            var job = db.One("SELECT id FROM room_jobs WHERE id=? AND ended=0 AND stage IN ('talk_wait','talk_read')", session.Id);
            if (job == null || !Active(job, owner)) return false;
            CheckProjectTurn(session);
            return true;
        }

        Map ReceiveSftp(Map request)
        {
            string token = request.Text("handle");
            string ticket;
            Discussion session;
            CodexLink owner;
            SftpRoute.Request file;
            lock (sync)
            {
                session = token.Length == 64 ? activeDiscussions.Values.FirstOrDefault(d => d.FileToken == token) : null;
                if (session == null || !MayReceive(session, token, session.Ticket, link))
                    throw new InvalidOperationException("接收工具只在已授权的当前回合有效。");
                if (session.Receiving || session.Pulls >= SftpRoute.CallLimit)
                    throw new InvalidOperationException("请串行接收，每条消息最多接收 6 个文件。");
                file = session.Reception.Parse(request.Child("file"));
                ticket = session.Ticket;
                owner = link;
                session.Pulls++;
                session.Receiving = true;
                revision++;
            }

            Func<bool> valid = () => { lock (sync) return MayReceive(session, token, ticket, owner); };
            Action<Action> commit = action => {
                lock (sync)
                {
                    if (!valid()) throw new InvalidOperationException("工作已取消或授权已变化，未写入目标。");
                    action();
                }
            };
            string detail = "SFTP 接收未完成";
            bool ok = false;
            try
            {
                bool fresh = SftpReceive.Pull(room.Home, session.Reception, file, valid, commit);
                ok = true;
                detail = (fresh ? "已接收 " : "已复用 ") + Short(file.Leaf, 76) + " · " + file.Bytes + " 字节 · SHA-256 一致";
                return new Map { { "state", fresh ? "received" : "verified_existing" }, { "bytes", file.Bytes },
                    { "sha256", file.Digest }, { "path", session.Reception.Inbox + "/" + file.Destination } };
            }
            catch (Exception ex)
            {
                detail = ex is InvalidOperationException ? ex.Message :
                    ex is IOException || ex is UnauthorizedAccessException ? "接收文件被占用、路径变化或无法写入。未覆盖已有文件。" :
                    "Windows OpenSSH 未能完成本次传输。";
                throw new InvalidOperationException(detail);
            }
            finally
            {
                lock (sync)
                {
                    session.Receiving = false;
                    if (!closed)
                    {
                        // Record the transfer even if the model later chooses
                        // silence, loses its connection, or its turn is stopped.
                        CardReceipt(session, session.Topic, 0, "sftp", ok ? "applied" : "rejected", detail);
                        revision++;
                    }
                }
            }
        }
    }
}
