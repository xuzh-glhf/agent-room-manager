using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // No web turn, admin credentials or active task are needed. Only
        // an accepted member can initiate paid native work with its token.
        void MemberTool(string op, string reader, Map request, Map result)
        {
            var contacts = Speakers();
            var member = contacts.SingleOrDefault(a => Paths.Same(a.Text("reader"), reader));
            if (member == null || !CurrentMember(member) ||
                request.Text("source_thread") != "" && !Paths.Same(member.Text("target"), request.Text("source_thread")))
                throw new InvalidOperationException("发起协作需要已入房成员本人的会话和房间身份。");
            if (op == "answers")
            {
                int id = request.Number("id");
                var question = db.One(@"SELECT m.id FROM messages m WHERE m.id=? AND m.agent=? AND EXISTS
                    (SELECT 1 FROM room_jobs j WHERE j.source=m.id AND j.category='discussion' AND j.mode IN ('ask','discuss'))", id, reader);
                if (question == null) throw new ArgumentException("只能查看自己发出的协作问题。");
                var rows = db.Query(@"SELECT j.profile AS member,j.stage,j.detail,j.answer_id AS answer
                    FROM room_jobs j
                    WHERE j.source=? AND j.category='discussion' AND j.mode IN ('ask','discuss')
                    AND NOT EXISTS(SELECT 1 FROM room_delivery_routes WHERE retry_of=j.id) ORDER BY j.id", id);
                int remaining = ReferenceChars;
                foreach (var row in rows.Where(r => r.Number("answer") > 0))
                {
                    var source = SourceRecord(row.Number("answer"));
                    if (source.Text("body").Length > remaining) { row["fetch_required"] = true; continue; }
                    remaining -= source.Text("body").Length;
                    row["original"] = source;
                    MarkRead(row.Number("answer"), reader, context: true);
                }
                result["answers"] = rows;
                result["pending"] = rows.Any(row => row.Text("stage").StartsWith("talk_") || row.Text("stage") == "peer_wait");
                return;
            }
            var scope = new PeerScope(contacts);
            if (op == "peers")
            {
                result["discussion"] = Preferences().Flag("discussion");
                result["peers"] = PeerDirectory(scope, reader);
                return;
            }
            if (ChannelTurns().Any(d => Paths.Same(d.Speaker.Text("reader"), reader)))
                throw new InvalidOperationException("当前有房间投递。请使用当轮协作标记，遵循该消息的讨论设置。");
            var recent = db.Query(@"SELECT DISTINCT m.id FROM messages m JOIN room_jobs j ON j.source=m.id
                WHERE j.category='discussion' AND j.mode IN ('ask','discuss') AND m.agent=? AND m.created_at>?
                ORDER BY m.id DESC LIMIT 4", reader, Shared.Now - 300000);
            if (recent.Count >= 4) throw new InvalidOperationException("5 分钟内已主动发起 4 次协作，请先查看已有答复。");
            result["item"] = AskPeers(scope, null, reader, op, request);
            BeginNextDiscussion();
        }

        void AttachSources(List<Map> messages)
        {
            if (messages.Count == 0) return;
            var sources = db.Query("SELECT message_id,source FROM room_peer_sources WHERE message_id IN (" +
                string.Join(",", messages.Select(m => m.Number("id"))) + ") ORDER BY source")
                .ToLookup(row => row.Number("message_id"), row => row.Number("source"));
            foreach (var message in messages.Where(m => sources.Contains(m.Number("id"))))
                message["refs"] = sources[message.Number("id")].ToArray();
        }
    }
}
