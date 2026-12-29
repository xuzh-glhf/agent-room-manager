using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Native command approval belongs to the specific local Codex client.
        // The board may ask Windows to display it, never supply the command or
        // the decision. Do not serialize commands, paths or reasons into chat.
        sealed class CommandReview
        {
            public readonly string Key = Guid.NewGuid().ToString("N");
            public string Title, Directory, Command;
            public bool Open;
            public volatile bool Closed;
            public volatile int Decision;
        }

        bool MayReview(Discussion turn, string ticket, Map job, CodexLink pinned, string cwd)
        {
            if (turn.Cancelled || !IsCurrent(turn, ticket) || !Active(job, pinned) ||
                turn.ProjectGrant == null || turn.DeclinedCommand || !Environment.UserInteractive) return false;
            try
            {
                CheckWriteAccess(turn);
                if (!Paths.Same(Paths.Full(cwd), cwd) || !Paths.Contains(turn.WriteRoot, cwd) || !Directory.Exists(cwd))
                    return false;
                Paths.NoLinks(cwd);
                return true;
            }
            catch (Exception err)
            {
                if (err is IOException || err is UnauthorizedAccessException || err is ArgumentException ||
                    err is InvalidOperationException || err is NotSupportedException) return false;
                throw;
            }
        }

        void ReviewFileCommand(Discussion turn, string ticket, Map job, CodexLink pinned, Map request, Action<bool> answer)
        {
            string cwd = request.Text("cwd");
            CommandReview review;
            lock (sync)
            {
                if (!MayReview(turn, ticket, job, pinned, cwd)) { answer(false); return; }
                var current = db.One("SELECT * FROM room_jobs WHERE id=? AND ended=0", turn.Id);
                // A callback can precede the first poll. The RPC client has
                // already matched the branch, turn, user input and command.
                MarkSent(turn);
                Acknowledge(turn, current);
                review = new CommandReview {
                    Title = room.name + "  ·  " + MemberTitle(names.Display(turn.Speaker.Text("reader"))) + "  ·  消息 #" + turn.Topic,
                    Directory = cwd, Command = request.Text("command")
                };
                turn.PendingCommand = review;
                JobActivity(turn.Id, "talk_read", "approval");
                revision++;
            }
            try
            {
                // Keep the room responsive to new messages, cancellation,
                // expiry and revocation. Never extend the request's deadline.
                long next = 0;
                while (review.Decision == 0 && !turn.Cancelled)
                {
                    if (Shared.Now >= next)
                    {
                        lock (sync)
                        {
                            if (!MayReview(turn, ticket, job, pinned, cwd)) break;
                            JobActivity(turn.Id, "talk_read", "approval");
                        }
                        next = Shared.Now + 2000;
                    }
                    Thread.Sleep(200);
                }
                lock (sync)
                {
                    bool allow = review.Decision == 1 && turn.PendingCommand == review &&
                        MayReview(turn, ticket, job, pinned, cwd);
                    turn.DeclinedCommand = !allow;
                    // Serialize acceptance with membership and grant changes.
                    answer(allow);
                }
            }
            finally
            {
                lock (sync)
                {
                    review.Closed = true;
                    turn.PendingCommand = null;
                    if (IsCurrent(turn, ticket)) ResetSignal(turn.Id);
                    revision++;
                }
            }
        }

        void OpenCommandReview(Map request)
        {
            Discussion turn;
            if (request.Keys.Any(k => k != "op" && k != "id" && k != "key") ||
                !activeDiscussions.TryGetValue(request.Number("id"), out turn) || turn.PendingCommand == null ||
                turn.PendingCommand.Key != request.Text("key") || turn.PendingCommand.Closed || turn.PendingCommand.Decision != 0)
                throw new InvalidOperationException("审核请求已失效，请刷新查看当前状态。");
            var review = turn.PendingCommand;
            if (review.Open) throw new InvalidOperationException("请在本机已打开的审核窗口中查看命令。");
            CheckWriteAccess(turn);
            var worker = new Thread(() => {
                bool accepted = false;
                try
                {
                    if (!review.Closed)
                        accepted = NativeCommandDialog.Confirm(review.Title, review.Directory, review.Command,
                            () => review.Closed || turn.Cancelled);
                }
                catch (Exception) { /* Never grant a command on a UI failure. */ }
                finally { review.Decision = accepted ? 1 : -1; }
            }) { IsBackground = true, Name = "Agent Room command review" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            review.Open = true;
        }
    }
}
