using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// Background Commit, BG-6: the startup entry, keep awake, the sign-out window, the check after a sleep, the UNC path
// for a mapped drive that has not reconnected, Offline Files, and one launcher per Windows user. The startup entry is
// written only under HKCU\Software\RAPTOR-Tests-<guid> (CommitJobStartupEntry.TestKeyRoot), which Main deletes; the
// real Run key is never written. A refusal by another Windows user's process cannot be tested on one account: the
// pipe's access list is checked instead. All names and addresses are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class FakeShutdownBlock : CommitJobSessionWindow.IShutdownBlock
    {
        public readonly List<string> Calls = new List<string>();

        public bool Create(IntPtr window, string reason)
        {
            Calls.Add("create " + reason);
            return true;
        }

        public bool Destroy(IntPtr window)
        {
            Calls.Add("destroy");
            return true;
        }
    }

    private sealed class FakeOfflineFiles : PortableStorage.IOfflineFilesDetector
    {
        public bool Active = true;
        public bool ActiveThrows;
        public PortableStorage.OfflineFilesAnswer Answer = PortableStorage.OfflineFilesAnswer.NotCached;
        public int Probes;

        public bool ServiceActive()
        {
            if (ActiveThrows)
                throw new InvalidOperationException("Synthetic Offline Files failure.");
            return Active;
        }

        public PortableStorage.OfflineFilesAnswer Probe(string folder)
        {
            Interlocked.Increment(ref Probes);
            return Answer;
        }
    }

    private static CommitJobStartupEntry TestStartupEntry(string name)
    {
        return new CommitJobStartupEntry(
            CommitJobStartupEntry.TestKeyRoot + "\\" + name + "\\Run",
            "\"C:\\Synthetic\\RAPTOR.exe\" " + LauncherInstance.TrayOnlyFlag
        );
    }

    // Main calls it when the tests end, passed or not.
    internal static void DeleteStartupEntryTestKey()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(CommitJobStartupEntry.TestKeyRoot, false);
        }
        catch { }
    }

    private static void WaitUntil(Func<bool> condition, int seconds, string message)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new Exception("Timed out: " + message);
            Thread.Sleep(50);
        }
    }

    private static Dictionary<string, object> RunnerStatus(CommitJobRunner runner, string systemId)
    {
        return (Dictionary<string, object>)Json.DeserializeObject(runner.StatusJson(systemId));
    }

    // A job that a network error paused with a retry time, and a runner that waits for it: no run is in progress.
    private static CommitJobRunner WaitingRunner(
        PortableStorage storage,
        CommitJobFixture fixture,
        PortableStorage.CommitJob job,
        CommitJobStartupEntry entry
    )
    {
        PortableStorage.BeforeCommitJobPublishForTests = system =>
        {
            throw new IOException("Synthetic network error.");
        };
        PortableStorage.CommitJobRunResult paused;
        try
        {
            paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
        }
        finally
        {
            PortableStorage.BeforeCommitJobPublishForTests = null;
        }
        Assert(paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused, "A network error pauses the job.");
        var runner = new CommitJobRunner(storage) { Options = () => CommitJobOptions(CommitJobClock), Startup = entry };
        Assert(runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false), "The runner takes the job.");
        WaitUntil(
            () => Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "paused" && runner.Active,
            30,
            "the runner waits for the job's retry time"
        );
        return runner;
    }

    private static Message SendToWindow(CommitJobSessionWindow window, int message, IntPtr wParam)
    {
        MethodInfo wndProc = typeof(CommitJobSessionWindow).GetMethod(
            "WndProc",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        object[] arguments = { Message.Create(window.Handle, message, wParam, IntPtr.Zero) };
        wndProc.Invoke(window, arguments);
        return (Message)arguments[0];
    }

    // The startup entry: written when a job starts, still there while it publishes, deleted when it completes, and
    // deleted at a start that finds no job (also with background Commit switched off), kept for a job file that cannot
    // be read; a write that fails is silent. Keep awake is requested and cleared on the thread that runs the publish.
    private static void RunCommitJobStartupEntry(string parent)
    {
        Assert(
            CommitJobStartupEntry.DefaultKeyPath.StartsWith("Software\\RAPTOR-Tests-", StringComparison.Ordinal)
                && CommitJobStartupEntry.ForThisLauncher().Command
                    == "\"" + Application.ExecutablePath + "\" " + LauncherInstance.TrayOnlyFlag,
            "A test build keeps the startup entry under its own test key, and the entry is the quoted program path and"
                + " the tray-only flag."
        );
        CommitJobStartupEntry entry = TestStartupEntry("lifecycle");
        Assert(entry.Read() == null && entry.Delete() && entry.Read() == null, "Deleting no value succeeds.");
        Assert(entry.Write() && entry.Write() && entry.Read() == entry.Command, "Writing twice leaves one value.");
        Assert(entry.Delete() && entry.Read() == null, "The value is deleted.");
        var blocked = new CommitJobStartupEntry(
            CommitJobStartupEntry.TestKeyRoot + "\\" + new string('k', 300) + "\\Run",
            entry.Command
        );
        Assert(!blocked.Write() && blocked.Read() == null && blocked.Delete(), "A write that fails throws nothing.");

        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-startup-entry", out storage);
        Func<uint, uint> setExecutionState = CommitJobKeepAwake.SetExecutionState;
        var calls = new List<Tuple<uint, int>>();
        string duringPublish = null;
        int publishThread = 0;
        using (storage)
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.BackgroundCommitEnabledForTests = true;
            CommitJobKeepAwake.SetExecutionState = flags =>
            {
                lock (calls)
                    calls.Add(Tuple.Create(flags, Thread.CurrentThread.ManagedThreadId));
                return CommitJobKeepAwake.Continuous;
            };
            PortableStorage.BeforeCommitJobPublishForTests = system =>
            {
                duringPublish = entry.Read();
                publishThread = Thread.CurrentThread.ManagedThreadId;
            };
            try
            {
                var runner = new CommitJobRunner(storage)
                {
                    Options = () => CommitJobOptions(CommitJobClock),
                    Startup = entry,
                };
                Assert(runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false), "The job starts.");
                WaitUntil(() => !runner.Active, 90, "the job completes");
                Assert(
                    Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "completed"
                        && duringPublish == entry.Command
                        && entry.Read() == null,
                    "The entry is in place while the job publishes and goes when it completes."
                );
                Tuple<uint, int>[] recorded;
                lock (calls)
                    recorded = calls.ToArray();
                Assert(
                    recorded.Length == 2
                        && recorded[0].Item1 == (CommitJobKeepAwake.Continuous | CommitJobKeepAwake.SystemRequired)
                        && recorded[1].Item1 == CommitJobKeepAwake.Continuous
                        && recorded.All(call => call.Item2 == publishThread)
                        && publishThread != Thread.CurrentThread.ManagedThreadId,
                    "Keep awake is requested before the run and cleared after it, on the thread that publishes. "
                        + String.Join(", ", recorded.Select(call => call.Item1.ToString("x") + "@" + call.Item2))
                );

                entry.Write();
                var restarted = new CommitJobRunner(storage) { Startup = entry };
                Assert(
                    !restarted.ResumeAtStartup() && entry.Read() == null,
                    "A start that finds no job deletes the entry left behind."
                );
                PortableStorage.BackgroundCommitEnabledForTests = false;
                entry.Write();
                Assert(
                    !restarted.ResumeAtStartup() && entry.Read() == null,
                    "With background Commit switched off, a start deletes the entry too."
                );
                PortableStorage.BackgroundCommitEnabledForTests = true;
                string jobFile = Path.Combine(
                    storage.LocalWorkspaceFolder(fixture.Shared),
                    PortableStorage.CommitJobFilename
                );
                File.WriteAllText(jobFile, "not a protected job file");
                entry.Write();
                Assert(
                    !restarted.ResumeAtStartup() && entry.Read() == entry.Command,
                    "A job file that cannot be read keeps the entry: it may hold a pending job."
                );
                File.Delete(jobFile);
                entry.Delete();
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
                PortableStorage.BackgroundCommitEnabledForTests = false;
                CommitJobKeepAwake.SetExecutionState = setExecutionState;
            }
        }
    }

    // One launcher per Windows user: a later launch hands its request (open, or tray only) to the running launcher
    // and closes; a launch that gets no answer, or is refused by a launcher that is closing, waits for the running one
    // to close (released or abandoned), and starts once it has; a launch that did not get the mutex takes it in Listen
    // once it is free.
    private static void RunLauncherSingleInstance()
    {
        string name = "RAPTOR-Tests-" + Guid.NewGuid().ToString("N"),
            mutexName = "Local\\" + name;
        Func<string[], TimeSpan, LauncherInstance> claimElsewhere = (arguments, wait) =>
        {
            LauncherInstance claimed = null;
            var thread = new Thread(() => claimed = LauncherInstance.Claim(arguments, mutexName, name, wait));
            thread.Start();
            thread.Join();
            return claimed;
        };
        LauncherInstance program = LauncherInstance.Claim(
            new[] { LauncherInstance.TrayOnlyFlag },
            mutexName + "-flag",
            name + "-flag",
            TimeSpan.Zero
        );
        Assert(!program.TrayOnly && program.Owned, "The program's own path is not read as the flag.");
        program.Dispose();
        var launches = new List<bool>();
        bool closing = false;
        LauncherInstance first = LauncherInstance.Claim(new[] { "RAPTOR.exe" }, mutexName, name, TimeSpan.Zero);
        try
        {
            Assert(first.Owned && !first.Forwarded && !first.TrayOnly, "The first launch holds the mutex.");
            first.Listen(trayOnly =>
            {
                lock (launches)
                {
                    if (closing)
                        return false;
                    launches.Add(trayOnly);
                    return true;
                }
            });
            LauncherInstance open = null;
            WaitUntil(
                () =>
                {
                    open = claimElsewhere(new[] { "RAPTOR.exe" }, TimeSpan.Zero);
                    if (!open.Forwarded)
                        open.Dispose();
                    return open.Forwarded;
                },
                20,
                "the running launcher answers on its pipe"
            );
            LauncherInstance tray = claimElsewhere(
                new[] { "RAPTOR.exe", LauncherInstance.TrayOnlyFlag.ToUpperInvariant() },
                TimeSpan.Zero
            );
            bool[] seen;
            lock (launches)
                seen = launches.ToArray();
            Assert(
                !open.Owned
                    && tray.Forwarded
                    && tray.TrayOnly
                    && !tray.Owned
                    && seen.Length == 2
                    && !seen[0]
                    && seen[1],
                "A later launch asks the running launcher to open R.A.P.T.O.R., a tray-only launch asks for nothing more,"
                    + " and both close."
            );
            Assert(
                !LauncherInstance.Forward(name, "bogus") && launches.Count == 2,
                "Any other request is not accepted."
            );
            lock (launches)
                closing = true;
            LauncherInstance refused = claimElsewhere(new[] { "RAPTOR.exe" }, TimeSpan.FromMilliseconds(300));
            Assert(
                !refused.Forwarded && !refused.Owned && launches.Count == 2,
                "A launcher that is closing for good refuses a later launch, which then waits for the mutex."
            );
            refused.Dispose();
            first.StopListening();
            LauncherInstance unanswered = claimElsewhere(new[] { "RAPTOR.exe" }, TimeSpan.FromMilliseconds(300));
            Assert(
                !unanswered.Forwarded && !unanswered.Owned,
                "A launch that gets no answer and does not get the mutex is not forwarded."
            );
            open.Dispose();
            tray.Dispose();
            // The first launcher closes (releases the mutex on its own thread) while a later launch waits for it.
            LauncherInstance next = null;
            var waiting = new Thread(() =>
                next = LauncherInstance.Claim(new[] { "RAPTOR.exe" }, mutexName, name, TimeSpan.FromSeconds(15))
            );
            waiting.Start();
            Thread.Sleep(4000);
            Assert(waiting.IsAlive, "The later launch is still waiting while the first launcher runs.");
            first.Dispose();
            waiting.Join();
            Assert(
                next.Owned && !next.Forwarded,
                "Once the first launcher closed, the waiting launch holds the mutex and starts."
            );
            next.Dispose();
            unanswered.Dispose();
        }
        finally
        {
            first.Dispose();
        }

        // A launcher that ends without releasing the mutex (its thread ends): the waiting launch takes the abandoned one.
        LauncherInstance ended = claimElsewhere(new[] { "RAPTOR.exe" }, TimeSpan.Zero);
        Assert(ended.Owned, "The launch on a thread that then ends holds the mutex.");
        LauncherInstance afterAbandon = claimElsewhere(new[] { "RAPTOR.exe" }, TimeSpan.FromSeconds(5));
        Assert(
            afterAbandon.Owned && !afterAbandon.Forwarded,
            "A launcher that ended without releasing the mutex leaves it to the next launch."
        );
        afterAbandon.Dispose();
        ended.Dispose();

        // A launch that did not get the mutex in Claim (the old launcher closed just after the wait) takes it in Listen
        // and answers later launches.
        bool holderCreated;
        var holder = new Mutex(true, mutexName, out holderCreated);
        Assert(holderCreated, "Every earlier launcher closed its mutex.");
        LauncherInstance late = null;
        bool lateListening = false;
        var lateClaimed = new ManualResetEvent(false);
        var released = new ManualResetEvent(false);
        var done = new ManualResetEvent(false);
        var lateThread = new Thread(() =>
        {
            late = LauncherInstance.Claim(new[] { "RAPTOR.exe" }, mutexName, name, TimeSpan.FromMilliseconds(200));
            lateClaimed.Set();
            released.WaitOne();
            late.Listen(trayOnly => true);
            lateListening = late.Owned;
            done.WaitOne();
            late.Dispose();
        });
        lateThread.Start();
        lateClaimed.WaitOne();
        Assert(!late.Owned && !late.Forwarded, "The launch did not get the mutex in Claim.");
        holder.ReleaseMutex();
        holder.Dispose();
        released.Set();
        WaitUntil(() => lateListening, 10, "the launch takes the mutex in Listen");
        LauncherInstance forwardedToLate = null;
        WaitUntil(
            () =>
            {
                forwardedToLate = claimElsewhere(new[] { "RAPTOR.exe" }, TimeSpan.Zero);
                if (!forwardedToLate.Forwarded)
                    forwardedToLate.Dispose();
                return forwardedToLate.Forwarded;
            },
            20,
            "the launcher that took the mutex in Listen answers on its pipe"
        );
        forwardedToLate.Dispose();
        done.Set();
        lateThread.Join();
        LauncherInstance last = claimElsewhere(new[] { "RAPTOR.exe" }, TimeSpan.FromSeconds(1));
        Assert(last.Owned && !last.Forwarded, "Once every launcher closed, the next launch holds the mutex.");

        // The pipe's access list: this user only, never over the network, nothing inherited.
        PipeSecurity security = LauncherInstance.CurrentUserPipeSecurity();
        AuthorizationRule[] rules = security
            .GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<AuthorizationRule>()
            .ToArray();
        SecurityIdentifier user;
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            user = identity.User;
        Assert(
            security.AreAccessRulesProtected
                && user.Equals(security.GetOwner(typeof(SecurityIdentifier)))
                && rules.Length == 2
                && rules
                    .OfType<PipeAccessRule>()
                    .Any(rule =>
                        rule.AccessControlType == AccessControlType.Deny
                        && rule.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.NetworkSid, null))
                    )
                && rules
                    .OfType<PipeAccessRule>()
                    .Any(rule =>
                        rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Equals(user)
                    ),
            "Only the current user, who owns the pipe, may open it, and not over the network."
        );
        last.Dispose();
    }

    // The hidden top-level window: with a job pending it answers WM_QUERYENDSESSION with 0 and puts the block reason
    // in place; without one it answers as a window does. WM_ENDSESSION pauses only when the session really ends.
    private static void RunCommitJobSessionWindow()
    {
        bool pending = false;
        int pauses = 0,
            wakes = 0;
        var block = new FakeShutdownBlock();
        var window = new CommitJobSessionWindow(() => pending, () => pauses++, block, () => wakes++);
        try
        {
            Message idle = SendToWindow(window, CommitJobSessionWindow.QueryEndSession, IntPtr.Zero);
            Assert(
                idle.Result != IntPtr.Zero && block.Calls.Count == 0 && !window.Blocked,
                "With no job pending, the window lets the session end."
            );
            pending = true;
            Message busy = SendToWindow(window, CommitJobSessionWindow.QueryEndSession, IntPtr.Zero);
            Assert(
                busy.Result == IntPtr.Zero
                    && window.Blocked
                    && block.Calls.SequenceEqual(new[] { "create " + CommitJobSessionWindow.BlockReason }),
                "With a job pending, the window asks Windows to wait and gives the reason."
            );
            window.Block(true);
            Assert(block.Calls.Count == 1, "The reason is made once while the job is pending.");
            SendToWindow(window, CommitJobSessionWindow.EndSession, IntPtr.Zero);
            Assert(pauses == 0, "A sign-out that was cancelled pauses nothing.");
            SendToWindow(window, CommitJobSessionWindow.EndSession, new IntPtr(1));
            Assert(pauses == 1, "A session that ends pauses the job.");
            pending = false;
            window.Block(false);
            Assert(!window.Blocked && block.Calls.Last() == "destroy", "The reason goes when the job ends.");
            int calls = block.Calls.Count;
            window.Block(true);
            Assert(
                !window.Blocked && block.Calls.Count == calls,
                "A late tray update that read the job as pending does not put the reason back after it ended."
            );
            SendToWindow(window, CommitJobSessionWindow.EndSession, new IntPtr(1));
            Assert(pauses == 1, "With no job pending, the end of the session pauses nothing.");
            SendToWindow(
                window,
                CommitJobSessionWindow.PowerBroadcast,
                new IntPtr(CommitJobSessionWindow.ResumeAutomatic)
            );
            SendToWindow(
                window,
                CommitJobSessionWindow.PowerBroadcast,
                new IntPtr(CommitJobSessionWindow.ResumeSuspend)
            );
            SendToWindow(window, CommitJobSessionWindow.PowerBroadcast, new IntPtr(0x0004));
            Assert(
                wakes == 2,
                "An unattended wake and a wake after input are both heard; going to sleep (PBT_APMSUSPEND) is not."
            );
            var gate = new CommitJobResumeGate();
            long window30 = (long)(CommitJobResumeGate.Window.TotalSeconds * Stopwatch.Frequency);
            Assert(
                gate.TryEnter(1000)
                    && !gate.TryEnter(1000 + window30 / 2)
                    && gate.TryEnter(1000 + window30 + 1)
                    && !gate.TryEnter(1000 + window30 + 2),
                "The notices of one wake run the check once; a later wake runs it again."
            );
            Assert(
                TrackerContext.AcceptsLaterLaunch(false, null)
                    && TrackerContext.AcceptsLaterLaunch(false, "browser-closed")
                    && !TrackerContext.AcceptsLaterLaunch(false, "operator-exit")
                    && !TrackerContext.AcceptsLaterLaunch(false, "logoff")
                    && !TrackerContext.AcceptsLaterLaunch(false, "idle")
                    && !TrackerContext.AcceptsLaterLaunch(true, null),
                "A launcher that is closing for good refuses later launches; a browser-closed close does not."
            );
        }
        finally
        {
            window.Dispose();
        }
    }

    // WM_ENDSESSION during a pending job: the job file records the pause within the budget, nothing in the system
    // folder is read or written (the marker and the lease stay as they were), and the startup entry stays.
    private static void RunCommitJobSignOutPause(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-sign-out", out storage);
        CommitJobStartupEntry entry = TestStartupEntry("sign-out");
        using (storage)
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.BackgroundCommitEnabledForTests = true;
            try
            {
                CommitJobRunner runner = WaitingRunner(storage, fixture, job, entry);
                byte[] marker = File.ReadAllBytes(PendingPublicationFile(fixture));
                var block = new FakeShutdownBlock();
                var window = new CommitJobSessionWindow(
                    () => runner.Active,
                    () => runner.PauseForSignOut(TimeSpan.FromMilliseconds(1500)),
                    block
                );
                string[] touches;
                Stopwatch clock = Stopwatch.StartNew();
                ShareTouchProbe.Start();
                try
                {
                    SendToWindow(window, CommitJobSessionWindow.EndSession, new IntPtr(1));
                    clock.Stop();
                    WaitUntil(() => !runner.Active, 10, "the runner stops");
                }
                finally
                {
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                    window.Dispose();
                }
                PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
                Assert(
                    clock.Elapsed < TimeSpan.FromSeconds(2)
                        && touches.Length == 0
                        && File.ReadAllBytes(PendingPublicationFile(fixture)).SequenceEqual(marker)
                        && saved.Phase == "paused"
                        && saved.NextRetryUtc == ""
                        && saved.LastError == CommitJobRunner.SignOutPauseMessage
                        && storage.HoldsLease(fixture.SystemId, job.JobId)
                        && entry.Read() == entry.Command,
                    "The sign-out pause is local only and quick, and the job resumes at the next sign-in. "
                        + clock.ElapsedMilliseconds
                        + " ms; "
                        + String.Join("; ", touches)
                );
            }
            finally
            {
                PortableStorage.BackgroundCommitEnabledForTests = false;
                entry.Delete();
            }
        }
    }

    // After a sleep: a job that still owns its lease goes on waiting; one whose fence moved meanwhile has its lease
    // released and is run again at once, and the run's lease check stops it (a terminal end deletes the entry).
    private static void RunCommitJobResumeAfterSleep(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-after-sleep", out storage);
        CommitJobStartupEntry entry = TestStartupEntry("after-sleep");
        using (storage)
        {
            storage.OfflineFiles = new FakeOfflineFiles();
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            string before = CommitJobManifestHash(fixture);
            PortableStorage.BackgroundCommitEnabledForTests = true;
            try
            {
                CommitJobRunner runner = WaitingRunner(storage, fixture, job, entry);
                Assert(
                    runner.RecheckAfterResume()
                        && runner.Active
                        && storage.HoldsLease(fixture.SystemId, job.JobId)
                        && entry.Read() == entry.Command,
                    "A job that still owns its lease after the sleep goes on waiting."
                );
                string fencePath = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json");
                using (new FileStream(fencePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Assert(
                        !runner.RecheckAfterResume()
                            && runner.Active
                            && storage.HoldsLease(fixture.SystemId, job.JobId),
                        "A fence that cannot be read yet after the sleep (the network not back) keeps the lease."
                    );
                    // The run made at once meets the same unreadable fence and pauses (Unknown), keeping the lease.
                    WaitUntil(
                        () =>
                            Convert
                                .ToString(RunnerStatus(runner, fixture.SystemId)["error"])
                                .Contains("could not be checked"),
                        30,
                        "the run made at once pauses on the unreadable fence"
                    );
                }
                Assert(
                    runner.RecheckAfterResume() && storage.HoldsLease(fixture.SystemId, job.JobId),
                    "Once the fence answers, the job still owns its lease."
                );
                MoveCommitJobFence(fixture);
                Assert(!runner.RecheckAfterResume(), "A fence that moved during the sleep fails the check.");
                WaitUntil(() => !runner.Active, 60, "the job is run again and stops");
                Dictionary<string, object> status = RunnerStatus(runner, fixture.SystemId);
                Assert(
                    Convert.ToString(status["outcome"]) == "stopped"
                        && CommitJobManifestHash(fixture) == before
                        && Convert.ToString(CommitJobFence(fixture)["sessionId"]) == "other-workstation-session"
                        && entry.Read() == null,
                    "The job's next run checks the lease instead of going on, stops before the records file, and its entry goes. "
                        + Json.Serialize(status)
                );
            }
            finally
            {
                PortableStorage.BackgroundCommitEnabledForTests = false;
                entry.Delete();
            }
        }
    }

    // A job started on a mapped drive (here a junction standing in for Z:) resumes after the drive stopped answering:
    // with no path answering it waits and retries; once the drive's UNC path answers it maps that, keeps the local copy
    // named from the stored path, and completes. The stored UNC path is used when the drive's own answer is gone.
    private static void RunCommitJobUncResume(string parent)
    {
        string target = Path.Combine(parent, "commit-job-unc-target"),
            link = Path.Combine(parent, "commit-job-unc-drive"),
            unc = Path.Combine(target, "share"),
            missing = Path.Combine(parent, "commit-job-unc-missing", "share");
        Directory.CreateDirectory(target);
        MakeShareJunction(link, target);
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(
            parent,
            "commit-job-unc",
            out storage,
            Path.Combine(link, "share")
        );
        PortableStorage.CommitJob job;
        using (storage)
        {
            storage.MappedDriveUnc = path => missing;
            job = StartCommitJob(storage, fixture);
            Assert(
                job.MappedPath == Path.GetFullPath(fixture.Shared) && job.ResolvedUncPath == missing,
                "The job stores the folder as mapped and the UNC path behind it."
            );
        }
        Directory.Delete(link, false);
        CommitJobStartupEntry entry = TestStartupEntry("unc");
        string answer = null;
        PortableStorage.BackgroundCommitEnabledForTests = true;
        try
        {
            using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
            {
                restarted.OfflineFiles = new FakeOfflineFiles();
                restarted.MappedDriveUnc = path => answer;
                var runner = new CommitJobRunner(restarted)
                {
                    Options = () => CommitJobOptions(CommitJobClock),
                    Startup = entry,
                };
                Assert(runner.ResumeAtStartup(), "The startup scan finds the job from its stored folder.");
                WaitUntil(
                    () => Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "paused",
                    30,
                    "the job waits for the drive"
                );
                Assert(
                    runner.Active
                        && Convert.ToString(RunnerStatus(runner, fixture.SystemId)["error"]).Contains("not available")
                        && entry.Read() == entry.Command,
                    "With no path answering, the job waits and retries, and the entry stays."
                );
                answer = unc;
                runner.RetryNow();
                WaitUntil(() => !runner.Active, 90, "the job completes through the UNC path");
                Dictionary<string, object> status = RunnerStatus(runner, fixture.SystemId);
                var throughUnc = new CommitJobFixture
                {
                    SystemId = fixture.SystemId,
                    Shared = unc,
                    Cache = fixture.Cache,
                    Filenames = fixture.Filenames,
                };
                MethodInfo rootOf = typeof(PortableStorage).GetMethod(
                    "Root",
                    BindingFlags.NonPublic | BindingFlags.Instance
                );
                string listed = restarted.CachedMappings(true, true);
                string standIn = (string)rootOf.Invoke(restarted, new object[] { fixture.SystemId });
                Assert(
                    listed.Contains(fixture.SystemId)
                        && String.Equals(standIn.TrimEnd('\\'), unc, StringComparison.OrdinalIgnoreCase),
                    "The local-first mappings list does not put the unavailable drive back in place of the UNC path. "
                        + standIn
                );
                restarted.CachedMappings(false, false);
                standIn = (string)rootOf.Invoke(restarted, new object[] { fixture.SystemId });
                Assert(
                    String.Equals(standIn.TrimEnd('\\'), unc, StringComparison.OrdinalIgnoreCase),
                    "Nor does the shared mappings list while the drive does not answer. " + standIn
                );
                Assert(
                    Convert.ToString(status["outcome"]) == "completed"
                        && ReadOnlySeesCommit(throughUnc)
                        && !Directory.Exists(restarted.LocalWorkspaceFolder(unc))
                        && !File.Exists(
                            Path.Combine(
                                restarted.LocalWorkspaceFolder(fixture.Shared),
                                PortableStorage.CommitJobFilename
                            )
                        )
                        && entry.Read() == null,
                    "The job completes through the UNC path with its own local copy, which is never re-keyed. "
                        + Json.Serialize(status)
                );
            }
            using (
                var stored = new PortableStorage("DOMAIN\\unc-fallback", Path.Combine(parent, "unc-fallback", "m.json"))
            )
            {
                stored.MappedDriveUnc = path => null;
                stored.MapForCommitJob("unc-fallback", Path.Combine(link, "elsewhere"), target);
                string root = (string)
                    typeof(PortableStorage)
                        .GetMethod("Root", BindingFlags.NonPublic | BindingFlags.Instance)
                        .Invoke(stored, new object[] { "unc-fallback" });
                Assert(
                    String.Equals(root.TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase),
                    "Without an answer from the drive, the job's stored UNC path is used. " + root
                );
            }
        }
        finally
        {
            PortableStorage.BackgroundCommitEnabledForTests = false;
            entry.Delete();
        }
    }

    // Offline Files: background Commit is refused while the system folder is served from the offline cache or that
    // cannot be ruled out, workspace-status stops offering it for the answer's lifetime, and a pending job waits
    // instead of running until the folder is reached on the network again.
    private static void RunCommitJobOfflineFiles(string parent)
    {
        Assert(
            new PortableStorage.WindowsOfflineFiles().Probe(parent) == PortableStorage.OfflineFilesAnswer.NotCached,
            "A folder on a local disk is never served from the offline cache."
        );
        new PortableStorage.WindowsOfflineFiles().ServiceActive();
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-offline-files", out storage);
        byte[] statusRequest = System.Text.Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}");
        CommitJobStartupEntry entry = TestStartupEntry("offline-files");
        using (storage)
        {
            var detector = new FakeOfflineFiles { Answer = PortableStorage.OfflineFilesAnswer.Cached };
            DateTime now = CommitJobClock;
            storage.OfflineFiles = detector;
            storage.OfflineFilesClock = () => now;
            PortableStorage.BackgroundCommitEnabledForTests = true;
            try
            {
                Assert(
                    storage.OfflineFilesAllowBackgroundCommit(fixture.SystemId)
                        && storage
                            .WorkspaceStatus(fixture.SystemId, statusRequest)
                            .Contains("\"backgroundCommit\":true")
                        && detector.Probes == 0,
                    "workspace-status never opens the folder and does not refuse before any answer."
                );
                string refusal = storage.OfflineFilesRefusal(fixture.SystemId, true);
                Assert(
                    refusal != null
                        && refusal.Contains("offline cache")
                        && detector.Probes == 1
                        && storage
                            .WorkspaceStatus(fixture.SystemId, statusRequest)
                            .Contains("\"backgroundCommit\":false"),
                    "A folder served from the offline cache is refused, and workspace-status stops offering it."
                );
                now = now.Add(PortableStorage.OfflineFilesAnswerLifetime).AddMinutes(1);
                Assert(storage.OfflineFilesAllowBackgroundCommit(fixture.SystemId), "An old answer is not used.");
                detector.Answer = PortableStorage.OfflineFilesAnswer.Unknown;
                Assert(
                    (storage.OfflineFilesRefusal(fixture.SystemId, true) ?? "").Contains("could not confirm"),
                    "While Offline Files runs, a folder that cannot be confirmed as on the network is refused."
                );
                detector.Answer = PortableStorage.OfflineFilesAnswer.NotCached;
                Assert(
                    storage.OfflineFilesRefusal(fixture.SystemId, true) == null
                        && storage.OfflineFilesAllowBackgroundCommit(fixture.SystemId),
                    "A folder reached on the network is allowed."
                );
                detector.Active = false;
                detector.Answer = PortableStorage.OfflineFilesAnswer.Cached;
                int probes = detector.Probes;
                Assert(
                    storage.OfflineFilesRefusal(fixture.SystemId, true) == null && detector.Probes == probes,
                    "With the Offline Files service not running, the folder is not opened to ask."
                );
                detector.Active = true;
                detector.ActiveThrows = true;
                Assert(
                    storage.OfflineFilesRefusal(fixture.SystemId, true) != null && detector.Probes == probes + 1,
                    "A service state that cannot be read counts as running."
                );
                detector.ActiveThrows = false;

                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                string before = CommitJobManifestHash(fixture);
                var runner = new CommitJobRunner(storage)
                {
                    Options = () => CommitJobOptions(CommitJobClock),
                    Startup = entry,
                };
                Assert(runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false), "The job starts.");
                WaitUntil(
                    () => Convert.ToString(RunnerStatus(runner, fixture.SystemId)["error"]).Contains("Offline Files"),
                    30,
                    "the job waits for Offline Files"
                );
                Assert(
                    runner.Active
                        && CommitJobManifestHash(fixture) == before
                        && !File.Exists(PendingPublicationFile(fixture)),
                    "A pending job does not run while the folder is served from the offline cache."
                );
                detector.Answer = PortableStorage.OfflineFilesAnswer.NotCached;
                runner.RetryNow();
                WaitUntil(() => !runner.Active, 90, "the job completes once the folder is on the network");
                Assert(
                    Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "completed",
                    "The job runs once the folder is reached on the network again."
                );
            }
            finally
            {
                PortableStorage.BackgroundCommitEnabledForTests = false;
                entry.Delete();
            }
        }
    }
}
