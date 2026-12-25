using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;

namespace AgentRoom
{
    // A shared admin has one native queue, even when several room daemons
    // are running. Do not let a local review take the writer during a relay.
    internal sealed class CodexAdminTurn : IDisposable
    {
        readonly Mutex gate;

        public CodexAdminTurn(CodexLink link, Func<bool> current, Action<string> report)
        {
            Guid id;
            if (!Guid.TryParseExact(link.thread, "D", out id) || id == Guid.Empty)
                throw new InvalidOperationException("Codex RoomAdmin 对话 ID 无效。");
            gate = new Mutex(false, @"Local\AgentRoom-CodexAdmin-" + id.ToString("N"));
            try
            {
                bool reported = false;
                while (current())
                {
                    try { if (gate.WaitOne(500)) return; }
                    catch (AbandonedMutexException) { return; }
                    if (!reported) report("正在等待同一 Codex RoomAdmin 完成上一项请求。");
                    reported = true;
                }
                throw new OperationCanceledException();
            }
            catch
            {
                gate.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            gate.ReleaseMutex();
            gate.Dispose();
        }
    }

    internal sealed partial class CodexConnection
    {
        bool desktopOnly;
        int wakeAttempts, probeFailures;
        long lastWake;
        bool wakeAccepted;

        public void RequireDesktop()
        {
            desktopOnly = true;
        }

        // An app starting or taking ownership can temporarily interrupt a
        // read. Retry only these read-only probes, with a bounded budget.
        Map ProbeDesktop(Func<Map> read)
        {
            try { return read(); }
            catch (TimeoutException) { }
            catch (InvalidOperationException) { }
            if (++probeFailures >= 3)
                throw new InvalidOperationException("无法核对 Codex 桌面版的队列或回执。请检查客户端连接和原对话，未自动重发。");
            return null;
        }

        // First give a running desktop its normal chance to consume queue/add.
        // The URI selects a saved *local* admin only. No text, credentials,
        // host or remote address leave the validated queue via the URI.
        public string PickupDesktop(Func<bool> current)
        {
            long now = Shared.Now;
            if (!desktopOnly || queuedAt == 0 || now - queuedAt < 2000 || now < nextAttempt || !current()) return null;
            nextAttempt = now + 3500;
            var head = ProbeDesktop(QueueHead);
            if (head == null) return "等待 Codex 桌面版确认接收。";
            if (head.Text("clientUserMessageId") != queuedClientId)
                return "Codex RoomAdmin 队列中还有更早的请求，等待接收。";
            if (head.Text("id") == "" || (queuedId != null && head.Text("id") != queuedId))
                throw new InvalidOperationException("Codex 队列回执与原请求不一致，已停止唤醒。");
            queuedId = head.Text("id");
            var snapshot = ProbeDesktop(() => Request("thread/read", new { threadId = queuedThread, includeTurns = false }));
            if (snapshot == null) return "正在重新核对 Codex RoomAdmin 状态。";
            var thread = snapshot.Child("thread");
            if (!Paths.Same(thread.Text("id"), link.thread) || Describe(thread).Text("profile") != queuedProfile)
                throw new InvalidOperationException("Codex RoomAdmin 对话或模型已变化，已停止唤醒。");
            string state = thread.Child("status").Text("type");
            if (state != "notLoaded" && state != "idle")
                return "Codex RoomAdmin 正忙，等待桌面版接收。";

            // Only activation is retryable. Never add another input, start a
            // CLI turn or change the user's active queue to recover a relay.
            if (wakeAttempts != 0 && now - lastWake < (wakeAccepted ? 25000 : 6000)) return null;
            if (!current() || !OwnsHead(ProbeDesktop(QueueHead)) || !current()) return null;
            if (wakeAttempts >= 2)
            {
                if (now - lastWake < 60000) return "已请求唤醒 Codex 桌面版，等待接收原请求。";
                throw new InvalidOperationException("Codex 桌面版唤醒后仍未接收原请求。请检查桌面版登录状态和队列，未自动重发。");
            }
            lastWake = Shared.Now;
            wakeAttempts++;
            try
            {
                var uri = "codex://threads/" + Guid.ParseExact(queuedThread, "D").ToString("D");
                using (Process.Start(new ProcessStartInfo(uri) { Verb = "open", UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Minimized })) { }
                wakeAccepted = true;
                return "已请求唤醒 Codex 桌面版，等待 RoomAdmin 接收。";
            }
            catch (Win32Exception) { }
            catch (InvalidOperationException) { }
            if (!wakeAccepted && wakeAttempts >= 2)
                throw new InvalidOperationException("Windows 无法唤醒 Codex 桌面版。请检查桌面版安装和 codex:// 链接关联，未自动重发。");
            return wakeAccepted ? "等待 Codex 桌面版接收原请求。" : "正在重试唤醒 Codex 桌面版。";
        }
    }
}
