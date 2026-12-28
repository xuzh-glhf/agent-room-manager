using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        const int ListenerLifetime = 16000;
        const int CodexLifetime = 30000;
        // Only changes to the listener protocol require a new managed
        // terminal and a paid handoff via both admins.
        static readonly Version MinimumListenerVersion = new Version(1, 7, 1);
        Version listenerRelease;
        string listenerVersion = "", listenerInstance = "";
        string listenerModels = "";
        long listenerSince;
        bool listenerReady, codexOnline, codexChecking;
        string codexLaunchError = "";
        long codexSeen, watchUntil, nextWatch;
        CodexLink watcher;

        bool ListenerNeedsUpdate
        {
            get { return online && (listenerRelease == null || listenerRelease < MinimumListenerVersion); }
        }

        // Earlier listeners still handle the original project. Never let one
        // deliver an invitation which requires cross-project validation.
        bool ProjectListener
        {
            get { return online && listenerRelease != null && listenerRelease >= new Version(1, 11, 0); }
        }

        // Final annotations still travel as part of the ordinary native
        // reply on older clients. Only live milestone forwarding is new.
        bool ProgressListener
        {
            get { return online && listenerRelease != null && listenerRelease >= new Version(1, 14, 0); }
        }

        // Older versions are compatible but stop watching a live turn when
        // a single tool fails. Upgrade them explicitly, never on a board read.
        bool TracksTurnOutcome
        {
            get { return online && listenerRelease != null && listenerRelease >= new Version(2, 0, 2); }
        }

        void ResetAdminHealth()
        {
            online = supportsAuto = listenerReady = codexOnline = codexChecking = false;
            codexLaunchError = "";
            listenerRelease = null;
            listenerInstance = listenerVersion = "";
            listenerModels = "";
            codexSeen = watchUntil = nextWatch = 0;
            watcher = null;
        }

        void ExpireAdminHealth(long now)
        {
            if (online && now - lastContact > ListenerLifetime)
            {
                online = listenerReady = false;
                revision++;
            }
            if (codexOnline && now - codexSeen > CodexLifetime) SetCodexOnline(false);
        }

        void SetCodexOnline(bool value, string launchError = "")
        {
            if (value) codexSeen = Shared.Now;
            if (!codexChecking && value == codexOnline && codexLaunchError == launchError) return;
            codexChecking = false;
            codexOnline = value;
            codexLaunchError = launchError;
            revision++;
        }

        // The management MCP server can be shared across multiple windows.
        // Its presence alone says nothing about the bound project's thread.
        // Keep one read-only connection warm only while someone views status.
        void MonitorCodex()
        {
            if (link == null || !link.HasAdmin) return;
            watchUntil = Shared.Now + 25000;
            if (watcher == link || Shared.Now < nextWatch) return;
            var pinned = watcher = link;
            if (!codexOnline && codexLaunchError == "") { codexChecking = true; revision++; }
            ThreadPool.QueueUserWorkItem(_ => {
                try
                {
                    bool packaged = CodexProgram.FromStore(pinned.program);
                    while (true)
                    using (var rpc = new CodexConnection(pinned))
                    {
                        while (true)
                        {
                            lock (sync)
                                if (closed || pinned != link || Shared.Now > watchUntil) return;
                            // thread/read with includeTurns=false never wakes the
                            // model or reads the contents of a conversation.
                            bool matches = rpc.Describe(pinned.thread).Text("profile") == pinned.profile;
                            bool desktop = CodexDesktopRunning(rpc.Executable, packaged);
                            lock (sync)
                            {
                                if (closed || pinned != link) return;
                                SetCodexOnline(matches && (desktop || Shared.Now - codexHello < CodexLifetime));
                            }
                            Thread.Sleep(10000);
                            // Replace only the read-only observer on a Store
                            // update. Active turns own independent connections.
                            lock (sync)
                                if (closed || pinned != link || Shared.Now > watchUntil) return;
                            if (packaged && !Paths.Same(rpc.Executable, CodexProgram.Resolve(pinned.program))) break;
                        }
                    }
                }
                catch (Exception error)
                {
                    lock (sync)
                    {
                        if (closed || pinned != link) return;
                        nextWatch = Shared.Now + 8000;
                        if (error is CodexLaunchException) SetCodexOnline(false, error.Message);
                        else if (Shared.Now - codexSeen >= CodexLifetime) SetCodexOnline(false);
                    }
                }
                finally
                {
                    lock (sync) if (watcher == pinned)
                    {
                        watcher = null;
                        if (codexChecking) { codexChecking = false; revision++; }
                    }
                }
            });
        }

        static bool CodexDesktopRunning(string executable, bool packaged)
        {
            bool running = false;
            using (var current = Process.GetCurrentProcess())
            {
                // The Windows desktop host may be ChatGPT.exe. Count it only
                // when this binding uses the CLI bundled with that exact host.
                foreach (string host in new[] { "Codex", "ChatGPT" })
                foreach (var app in Process.GetProcessesByName(host))
                    using (app)
                    {
                        try
                        {
                            if (running || app.SessionId != current.SessionId || app.MainWindowHandle == IntPtr.Zero) continue;
                            string folder = Path.GetDirectoryName(app.MainModule.FileName);
                            running = (host == "Codex" && !packaged) ||
                                Paths.Same(Path.Combine(folder, "resources", "codex.exe"), executable);
                        }
                        catch (InvalidOperationException) {}
                        catch (System.ComponentModel.Win32Exception) {}
                    }
            }
            return running;
        }

        // Accept only one delivering listener at a time. Older terminals
        // cannot steal a job or extend the new listener's lease.
        bool ListenerHeartbeat(Map req)
        {
            Version incoming;
            if (!Version.TryParse(req.Text("version"), out incoming)) incoming = null;
            string instance = req.Text("listener");
            bool auto = req.Flag("auto");
            if (online)
            {
                if (listenerRelease != null && (incoming == null || incoming < listenerRelease)) return false;
                if (incoming == listenerRelease && (supportsAuto && !auto ||
                    listenerInstance != "" && listenerInstance != instance && supportsAuto == auto)) return false;
            }
            lastContact = Shared.Now;
            if (req.Text("models") != listenerModels)
            {
                listenerModels = Short(req.Text("models"), 1024);
                revision++;
            }
            if (!online || listenerRelease != incoming || listenerInstance != instance || supportsAuto != auto)
            {
                online = true;
                listenerReady = false;
                listenerSince = lastContact;
                listenerRelease = incoming;
                listenerVersion = incoming == null ? "" : incoming.ToString();
                listenerInstance = instance;
                supportsAuto = auto;
                revision++;
            }
            else if (!listenerReady && lastContact - listenerSince >= 4000)
            {
                listenerReady = true;
                revision++;
                ConfirmListenerUpgrade();
            }
            return true;
        }

        // Both the MCP receipt and sustained contact from the upgraded
        // instance are required. Either may arrive first.
        void ConfirmListenerUpgrade()
        {
            if (!online || !listenerReady || !TracksTurnOutcome) return;
            var job = db.One("SELECT * FROM room_jobs WHERE category='connector' AND stage='ag_starting' AND ended=0");
            if (job == null) return;
            if (supportsAuto) Finish(job, "done", "Antigravity 监听器 v" + listenerVersion + " 已接管，支持 Auto。");
            else Finish(job, "failed", "新版已连接，但当前终端缺少 Auto 所需的客户端环境。请在指定的管理对话中恢复监听。");
        }
    }
}
