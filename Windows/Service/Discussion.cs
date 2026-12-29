using System;
using System.Collections.Generic;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // One delivery always belongs to one conversation. A continuation
        // keeps its job and task IDs, but receives a new native turn ticket.
        sealed class Discussion
        {
            public int Id, Index, Topic, Parent, TaskId, RetryOf;
            public string Mode, Ticket;
            public volatile bool Cancelled;
            public List<Map> Members;
            public List<Map> Addressees, FilePlans;
            public Dictionary<string, string[]> WorkDirectories;
            public string WriteRoot, ProjectGrant;
            public Dictionary<string, string> UserBindings;
            public SftpRoute Reception;
            public string ReceiveGrant, FileToken;
            public bool Receiving, UsingParent;
            public int Pulls;
            public CommandReview PendingCommand;
            public bool DeclinedCommand;
            public bool Optional, Skipped, Sent, FromCard;
            public bool NativePrepared, NativeQueued;
            public bool Alignment { get { return Mode == "align_share" || Mode == "align_join"; } }
            public bool Synchronizing { get { return Mode == "task_sync"; } }
            public bool Peer { get { return Mode == "ask" || Mode == "discuss"; } }
            public bool Direct { get { return !Peer; } }
            public List<Map> TaskUpdates, DecisionUpdates, Candidates, OpenTasks, MyRecords;
            public bool MoreOpenTasks, CardActionsAllowed;
            public string BoardMarker;
            public string AnnotationError;
            public bool TransferError;
            public int TaskVersion, FeedbackMessage;
            public FullBoardSync FullSync;
            public Map FollowUp;
            public readonly HashSet<string> Milestones = new HashSet<string>();
            public AlignmentBrief Brief;
            public Map Speaker { get { return Members[0]; } }
            public int ReplyTo { get { return Topic; } }

            public PeerScope Scope;
            public Discussion Requester;
            public Map Origin;
            public int Depth, AnswerId, RelatedTask;
            public bool Review;
            public int ContextTask
            {
                get { return TaskId > 0 ? TaskId : FollowUp != null ? FollowUp.Number("id") : RelatedTask; }
            }
            public int[] References = new int[0];
            public readonly HashSet<int> Outstanding = new HashSet<int>();
            public readonly HashSet<int> InterleavedTopics = new HashSet<int>();
            public int[] RecentPeerRefs = new int[0];
            public readonly List<Map> Incoming = new List<Map>();
            public List<Map> Received = new List<Map>();
            public readonly HashSet<string> Lookups = new HashSet<string>();
            // Each explicit read consumes budget, including a replacement for
            // a long original dropped between isolated project branches.
            public readonly List<int> Fetched = new List<int>();
            public readonly HashSet<int> DroppedReads = new HashSet<int>();
            public readonly HashSet<string> SentQuestions = new HashSet<string>();
            public readonly HashSet<string> ContactRoutes = new HashSet<string>();
            public bool Yielding, WaitClarified;
            public int InvalidRequests;

            public string Contribution(string text)
            {
                // Never publish a control marker as a member's answer.
                Skipped = text.Trim('`').Trim().Equals("[[room:pass]]", StringComparison.OrdinalIgnoreCase);
                return Skipped ? "" : text;
            }
        }
    }
}
