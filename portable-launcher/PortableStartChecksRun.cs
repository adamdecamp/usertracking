using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

// The background run of the start-up checks: a thread of the launcher that runs the stages which have not passed yet
// (PortableStartChecksStages.cs), and what the lease heartbeat tells the page about them.
//
// A fast start (QuickOpen in PortableStartQuick.cs) starts it once Full Access is ready to open. The complete check
// (VerifyLatest) passes every stage itself and starts none.
//
// The run
// - takes no slot of the request queue. It reads without the system's lock (RootLock); it takes that lock to look at
//   the audit checkpoint on this computer, to finish the audit history, to make a missing backup and to repeat a
//   part that failed;
// - goes on while this launcher holds Full Access to the same folder, for a page session or a background Commit. Once
//   Full Access is released it stops at the next file it would open. The thread never keeps the launcher open;
// - reports a problem only when the part that failed fails again under the system's lock and the system folder still
//   lists its records file. A file or network error is no pass and no problem: after three tries the stage is unread.
//
// One run for each system folder. A second request joins it, and so does Commit (EnsureStartChecks), which waits
// for it and then runs what is still missing on its own thread, as the active run.
//
// Locks, always taken in this order: RootLock, audit-chain.lock, startChecksSaveGate, startChecksGate. The run never
// takes LeaseLock: mapping a folder takes RootLock inside LeaseLock. Commit waits for the run before it takes
// RootLock, so the run can always get it.
internal sealed partial class PortableStorage
{
    // The first audited actions of a session come first.
    internal static readonly TimeSpan DefaultStartChecksDelay = TimeSpan.FromSeconds(10);
    private const int StartCheckAttempts = 3;

    // How often a Commit that waits for the run asks whether it still holds Full Access.
    private static readonly TimeSpan StartChecksWaitStep = TimeSpan.FromSeconds(5);

    // Tests shorten both. The second try of a stage waits the retry delay once, the third twice.
    internal TimeSpan StartChecksDelay = DefaultStartChecksDelay;
    internal TimeSpan StartChecksRetryDelay = TimeSpan.FromSeconds(5);

    // Called on the run's thread for each file it reads: "opening" before it is opened and "open" while it is, with the
    // path. A test may wait there or throw.
    internal static Action<string, string> StartChecksFileForTests { get; set; }

    // Set on the thread of a background run only: called before a file of the system folder is opened, which is then
    // opened so that it can be appended to, replaced and deleted meanwhile (ReadFileBytes, ReadFileText).
    [ThreadStatic]
    private static Action<string> startChecksFileOpening;

    private readonly object startChecksSaveGate = new object();

    // One run in progress: the background thread, or a Commit that runs the stages itself. Its fields are read and
    // written under startChecksGate.
    private sealed class ActiveStartChecks
    {
        public int Stage = -1;

        // The information system a second ScheduleStartChecks asked for while this run was active.
        public string AskedAgain;

        // Set to begin without the delay, and when the run has ended.
        public readonly ManualResetEventSlim Begin = new ManualResetEventSlim(false);
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
    }

    private sealed class StartChecksStoppedException : Exception
    {
        public StartChecksStoppedException()
            : base("The start-up checks stopped because Full Access was released.") { }
    }

    // Starts the background run unless one is active, every stage has passed, a failure is remembered or this launcher
    // does not hold Full Access. True when a run is active after the call. The start counts as unfinished until a run
    // ends with every stage passed (UnfinishedStarts).
    internal bool ScheduleStartChecks(string systemId, string logicalSystemId)
    {
        ValidateSystemId(logicalSystemId);
        string root = Root(systemId),
            keyRoot = LocalWorkspaceKeyRoot(systemId);
        if (!StartChecksMayRun(systemId, root))
            return false;
        StartChecksRun run = StartChecksRunFor(keyRoot);
        var active = new ActiveStartChecks();
        lock (startChecksGate)
        {
            if (run.Active != null)
            {
                run.Active.AskedAgain = logicalSystemId;
                return true;
            }
            if (run.Failure != null || run.Passed)
                return false;
            run.Active = active;
            run.Record = run.Record ?? new StartChecksRecord();
            run.Record.UnfinishedStarts++;
        }
        SaveRememberedStartChecks(keyRoot, run);
        var checks = new DeferredStartChecks
        {
            SystemId = systemId,
            LogicalSystemId = logicalSystemId,
            Root = root,
            KeyRoot = keyRoot,
            Manifest = SystemFilePath(root, ManifestFilename),
            Run = run,
        };
        try
        {
            new Thread(() => RunStartChecksThread(checks, active))
            {
                IsBackground = true,
                Name = "R.A.P.T.O.R. start-up checks",
            }.Start();
            return true;
        }
        catch
        {
            EndStartChecks(systemId, keyRoot, run, active, false);
            throw;
        }
    }

    private void RunStartChecksThread(DeferredStartChecks checks, ActiveStartChecks active)
    {
        bool nothingToCheck = false;
        try
        {
            active.Begin.Wait(StartChecksDelay);
            startChecksFileOpening = path => BeforeStartChecksFile(checks, path, true);
            nothingToCheck = RunDeferredStages(checks);
        }
        catch (StartChecksStoppedException) { }
        catch (Exception error)
        {
            WriteStartChecksError("Start-up checks", error);
        }
        finally
        {
            startChecksFileOpening = null;
            EndStartChecks(checks.SystemId, checks.KeyRoot, checks.Run, active, nothingToCheck);
        }
        // After the run has ended, so that a Commit does not wait for it.
        AppendLeftWorkAudit(checks.SystemId, checks.Root, checks.AskedUtc);
    }

    private static void WriteStartChecksError(string context, Exception error)
    {
        try
        {
            Program.WriteLocalError(context, error);
        }
        catch { }
    }

    // Ends the active run and lets everyone who waits for it go on. A start whose checks have all passed, here or in a
    // Commit, is no longer counted as unfinished. A run that was asked for while this one was ending is started.
    private void EndStartChecks(
        string systemId,
        string keyRoot,
        StartChecksRun run,
        ActiveStartChecks active,
        bool nothingToCheck
    )
    {
        bool finished;
        string again;
        try
        {
            lock (startChecksGate)
            {
                // Not the active run when Commit could not wait for the one that is (JoinStartChecks).
                if (Object.ReferenceEquals(run.Active, active))
                    run.Active = null;
                again = active.AskedAgain;
                finished =
                    (nothingToCheck || run.Passed)
                    && run.Failure == null
                    && run.Record != null
                    && run.Record.UnfinishedStarts != 0;
                if (finished)
                    run.Record.UnfinishedStarts = 0;
                if (nothingToCheck || run.Passed || run.Failure != null)
                    again = null;
            }
            if (finished)
                SaveRememberedStartChecks(keyRoot, run);
        }
        finally
        {
            active.Done.Set();
        }
        if (again == null)
            return;
        try
        {
            ScheduleStartChecks(systemId, again);
        }
        catch (Exception error)
        {
            WriteStartChecksError("Start-up checks could not be started again", error);
        }
    }

    // Saves the record as memory holds it now. Saves are made one at a time, so the file never keeps an older state
    // than memory. When it cannot be saved, memory still holds for this launcher run.
    private void SaveRememberedStartChecks(string root, StartChecksRun run)
    {
        try
        {
            lock (startChecksSaveGate)
            {
                StartChecksRecord record;
                lock (startChecksGate)
                    record =
                        run.Record == null
                            ? null
                            : new StartChecksRecord
                            {
                                Failure = run.Record.Failure,
                                UnfinishedStarts = run.Record.UnfinishedStarts,
                                CompleteCheckNeeded = run.Record.CompleteCheckNeeded,
                            };
                SaveStartChecksRecord(root, record);
            }
        }
        catch { }
    }

    // For Commit, which holds the system's queue slot and no lock here. Waits for the active run, which then begins at
    // once if it had not. Every few seconds it asks for Full Access, so a Commit that lost it, or a background Commit
    // that is stopped, waits no longer. Returns the run Commit now has to make itself, or null when a run was waited for
    // and what it left has to be looked at again.
    private ActiveStartChecks JoinStartChecks(string systemId, StartChecksRun run, Action requireLease)
    {
        ActiveStartChecks active;
        // A caller that already holds the system's lock would wait for a run that needs it. It makes its own checks.
        bool mayWait = !Monitor.IsEntered(RootLock(systemId));
        lock (startChecksGate)
        {
            active = run.Active;
            if (active == null || !mayWait)
            {
                var own = new ActiveStartChecks();
                if (active == null)
                    run.Active = own;
                return own;
            }
        }
        active.Begin.Set();
        while (!active.Done.Wait(StartChecksWaitStep))
            requireLease();
        return null;
    }

    private bool StartChecksMayRun(string systemId, string root)
    {
        lock (mapGate)
            return heldLeases.ContainsKey(systemId) && StartChecksFolderMapped(systemId, root);
    }

    // False once the information system was mapped to another folder than the one the run began with.
    private bool StartChecksFolderMapped(string systemId, string root)
    {
        string mapped;
        lock (mapGate)
            return roots.TryGetValue(systemId, out mapped)
                && String.Equals(mapped, root, StringComparison.OrdinalIgnoreCase);
    }

    private static void TellStartChecksTest(string moment, string path)
    {
        Action<string, string> test = StartChecksFileForTests;
        if (test != null)
            test(moment, path);
    }

    private void BeforeStartChecksFile(DeferredStartChecks checks, string path, bool mayStop)
    {
        TellStartChecksTest("opening", path);
        if (mayStop)
            RequireStartChecksRunning(checks);
    }

    private void RequireStartChecksRunning(DeferredStartChecks checks)
    {
        if (!StartChecksMayRun(checks.SystemId, checks.Root))
            throw new StartChecksStoppedException();
    }

    // For the parts of the run that write the system folder or its record on this computer: a release of Full Access
    // does not cut them off between two files, or between a write and the read that proves it.
    private void WithoutStopping(DeferredStartChecks checks, Action action)
    {
        Action<string> opening = startChecksFileOpening;
        startChecksFileOpening = path => BeforeStartChecksFile(checks, path, false);
        try
        {
            action();
        }
        finally
        {
            startChecksFileOpening = opening;
        }
    }

    // How the background run shares a file it reads: another program may append to it, replace it or delete it.
    private const FileShare StartChecksFileShare = FileShare.ReadWrite | FileShare.Delete;

    // File.ReadAllBytes, except on the thread of a background run.
    private static byte[] ReadFileBytes(string path)
    {
        Action<string> opening = startChecksFileOpening;
        if (opening == null)
            return File.ReadAllBytes(path);
        opening(path);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, StartChecksFileShare))
        using (var bytes = new MemoryStream())
        {
            TellStartChecksTest("open", path);
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }
    }

    // File.ReadAllText in UTF-8, except on the thread of a background run.
    private static string ReadFileText(string path)
    {
        if (startChecksFileOpening == null)
            return File.ReadAllText(path, Encoding.UTF8);
        using (var reader = new StreamReader(new MemoryStream(ReadFileBytes(path)), Encoding.UTF8, true))
            return reader.ReadToEnd();
    }

    // For the lease heartbeat: startChecks of the lease-renew answer. It reads memory only, never the saved record or
    // the system folder, and answers null rather than failing the renewal. In order:
    //   failed   a failure is remembered; stage and failure say which;
    //   passed   every stage has passed in this launcher run, in a run, in a Commit or in the complete check;
    //   running  a run is active (stage is empty until it reads its first file);
    //   unread   no run is active and a stage could not be read, which stage names;
    //   none     otherwise: nothing has run, or a run stopped before it ended.
    // backup, filename and backupRecoveryWarning are those of the backup stage and empty until it has passed.
    private Dictionary<string, object> StartChecksHeartbeat(string systemId)
    {
        try
        {
            string key = StartChecksKey(LocalWorkspaceKeyRoot(systemId));
            lock (startChecksGate)
            {
                StartChecksRun run = StartChecksRunInMemory(key);
                StartCheckFailure failure = run.Failure;
                int unread = Array.IndexOf(run.Stages, StartCheckState.Unread);
                string state = "none",
                    stage = "";
                if (failure != null)
                {
                    state = "failed";
                    stage = failure.Stage;
                }
                else if (run.Passed)
                    state = "passed";
                else if (run.Active != null)
                {
                    state = "running";
                    stage = run.Active.Stage < 0 ? "" : StartCheckStageNames[run.Active.Stage];
                }
                else if (unread >= 0)
                {
                    state = "unread";
                    stage = StartCheckStageNames[unread];
                }
                StartCheckBackupResult backup = run.Backup ?? new StartCheckBackupResult();
                return new Dictionary<string, object>
                {
                    { "state", state },
                    { "stage", stage },
                    { "backup", backup.Created },
                    { "filename", backup.Filename },
                    { "auditEntries", run.AuditEntries },
                    { "backupRecoveryWarning", backup.Warning },
                    {
                        "failure",
                        failure == null
                            ? null
                            : new Dictionary<string, object>
                            {
                                { "stage", failure.Stage },
                                { "message", failure.Message },
                                { "atUtc", failure.AtUtc },
                            }
                    },
                };
            }
        }
        catch
        {
            return null;
        }
    }
}
