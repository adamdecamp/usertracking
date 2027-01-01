using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

// Background Commit, BG-6, for CommitJobRunner (PortableCommitJobRunner.cs): keeping a Commit going across a Windows
// sign-out, a sleep and the next sign-in.
// - Startup: ResumeAtStartup finds a pending job in this user's local copies and resumes it from the folder the job
//   stored; while that folder is on a mapped drive that has not reconnected, the job goes through the UNC path behind
//   it (PortableCommitJobShare.cs), and the runner retries on its schedule until one answers.
// - The startup entry (CommitJobStartupEntry): a value under HKCU\Software\Microsoft\Windows\CurrentVersion\Run that
//   starts R.A.P.T.O.R. in the tray, without the browser (LauncherInstance.TrayOnlyFlag), at the next sign-in while a
//   job is pending. Written when a job starts; deleted when it completes or ends for good, and at a start that finds no
//   job. A paused job, or one that could not be read, keeps it. A write that fails (policy, endpoint protection) is
//   ignored: the job then resumes the next time R.A.P.T.O.R. is opened on this computer. Windows can also delay the
//   entry, or the operator can turn it off in the Startup apps settings.
// - Keep awake (D10): RunOnceAsync.
// - Sleep and resume: RecheckAfterResume. Sign-out: PauseForSignOut (PortableCommitJobSession.cs calls both).
// - Offline Files: a run does not start while the system folder is served from the Offline Files cache
//   (PortableCommitJobOfflineFiles.cs); the job waits and retries instead.
internal sealed partial class CommitJobRunner
{
    internal const string SignOutPauseMessage =
        "Paused because Windows was signing out or shutting down. The Commit continues the next time you sign in to this computer or open R.A.P.T.O.R. on it.";
    private readonly object startupGate = new object();
    private CommitJobStartupEntry startup;
    private bool startupPending;
    private string uncPath = "";

    // The startup entry this runner writes and deletes; tests give it a key of their own.
    internal CommitJobStartupEntry Startup
    {
        get
        {
            lock (gate)
                return startup ?? (startup = CommitJobStartupEntry.ForThisLauncher());
        }
        set
        {
            lock (gate)
                startup = value;
        }
    }

    // At launcher start: resumes a job left in this user's local copies. Each job names its own system and the folder
    // it was started for, and is used only when its local copy is the one that folder names, so the run reads the same
    // job file, journal and evidence. A job for the saved mapping comes first. A job in a terminal phase is reported,
    // not run; its Commit pending marker is cleared if it is still in the system folder (a clear that failed when the
    // job ended), and retried on the marker timer while that fails. When no job is pending, a startup entry left by an
    // earlier job is deleted, unless a local copy or job file could not be read (it may hold a pending job). This runs
    // on a worker thread (PortableCommitJobTray.cs), so the system folder is never touched on the UI thread. With
    // background Commit switched off (PortableCommitJobWorker.cs) no job can run, so any startup entry is deleted.
    internal bool ResumeAtStartup()
    {
        if (!PortableStorage.BackgroundCommitEnabled)
        {
            Startup.Delete();
            return false;
        }
        PortableStorage.CommitJobScanResult scan = storage.ScanCommitJobWorkspaces();
        bool unreadable = scan.UnreadableRoots.Length > 0;
        PortableStorage.CommitJob ended = null;
        foreach (string root in SavedMappingFirst(scan.Roots))
        {
            PortableStorage.CommitJobLoadResult load = storage.LoadCommitJobAt(root, null);
            if (load.Status == PortableStorage.CommitJobLoadStatus.Unreadable)
                unreadable = true;
            if (load.Status != PortableStorage.CommitJobLoadStatus.Loaded || !IsWorkspaceOf(root, load.Job.MappedPath))
                continue;
            PortableStorage.CommitJob job = load.Job;
            if (!IsTerminal(job.Phase))
                return Start(
                    job.SystemId,
                    job.JobId,
                    job.MappedPath,
                    true,
                    null,
                    job.ResolvedUncPath,
                    published: job.ManifestCommitted ? job.S3Result : null
                );
            if (ended == null)
                ended = job;
        }
        if (!unreadable)
            SyncStartupEntry();
        if (ended == null)
            return false;
        lock (gate)
        {
            systemId = ended.SystemId;
            jobId = ended.JobId;
            phase = ended.Phase;
            outcome = ended.Phase;
            error = ended.LastError ?? "";
        }
        Raise("Commit needs attention: open R.A.P.T.O.R.", true);
        storage.ClearEndedCommitJobMarker(ended.SystemId, ended.JobId, ended.MappedPath);
        return false;
    }

    private IEnumerable<string> SavedMappingFirst(string[] roots)
    {
        KeyValuePair<string, string>? mapping = storage.SavedCommitJobMapping();
        return roots.OrderBy(root => mapping.HasValue && IsWorkspaceOf(root, mapping.Value.Value) ? 0 : 1);
    }

    private bool IsWorkspaceOf(string workspace, string sharedRoot)
    {
        try
        {
            return SamePath(storage.LocalWorkspaceFolder(sharedRoot), workspace);
        }
        catch
        {
            return false;
        }
    }

    // Writes the startup entry while a job is pending on this computer and deletes it otherwise. Serialized, and it
    // reads the state when it runs, so the last call leaves the entry matching the state.
    private void SyncStartupEntry()
    {
        lock (startupGate)
        {
            bool pending;
            lock (gate)
                pending = startupPending;
            if (pending)
                Startup.Write();
            else
                Startup.Delete();
        }
    }

    // One run of the job on its own thread. A run does not start while Offline Files serves the system folder from its
    // cache: it reports the folder as not available yet, so the runner waits and retries. Keep awake (D10):
    // SetThreadExecutionState holds for the thread that calls it, so the request is made and cleared on the thread
    // that runs the whole publish, around the run; between runs (waiting to retry) the computer may sleep as usual. It
    // stops sleep when idle only: closing the lid, the power button or a sleep the operator chooses still sleep.
    private Task<PortableStorage.CommitJobRunResult> RunOnceAsync(
        string system,
        PortableStorage.CommitJobWorkerOptions options
    )
    {
        return Task.Factory.StartNew(
            () =>
            {
                string offline = storage.OfflineFilesRefusal(system, true);
                if (offline != null)
                    return new PortableStorage.CommitJobRunResult
                    {
                        Outcome = PortableStorage.CommitJobRunOutcome.NotMapped,
                        Message = "The background Commit waits: " + offline + " It retries on its own.",
                    };
                CommitJobKeepAwake.Hold();
                try
                {
                    return storage.RunCommitJobOnce(system, options);
                }
                finally
                {
                    CommitJobKeepAwake.Release();
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
    }

    // After the computer wakes (PortableCommitJobSession.cs: the session window's WM_POWERBROADCAST, or
    // PowerModeChanged Resume). The lock file handle may not have survived the sleep (an SMB session can drop), so the
    // job's lease is checked with a real fence read. Only a lease that is certainly lost because its lock handle closed
    // ("lock-lost") is released: a run in progress then stops at its next lease check, and the next run, due at once,
    // takes the lease again, which checks that the fence still stands for the job's lease and the Commit pending marker
    // (AcquireLease), instead of going on with a handle that is dead. A fence that cannot be read (Wi-Fi or VPN not
    // back yet) keeps the lease, which may have survived the sleep, and a fence that names someone else is left to the
    // next run's lease check, which stops the job; both run again at once. True when the job still owns its lease, or
    // no job is pending.
    internal bool RecheckAfterResume()
    {
        string system,
            id;
        lock (gate)
        {
            if (!active || String.IsNullOrEmpty(jobId))
                return true;
            system = systemId;
            id = jobId;
        }
        LeaseFenceState state;
        string reason;
        try
        {
            state = storage.CommitJobLeaseFence(system, id, out reason);
        }
        catch
        {
            state = LeaseFenceState.Unknown;
            reason = "unreadable";
        }
        if (state == LeaseFenceState.Current)
            return true;
        if (state == LeaseFenceState.Lost && reason == "lock-lost")
            try
            {
                storage.CloseCommitJobLease(system, id);
            }
            catch { }
        RetryNow();
        return false;
    }

    // WM_ENDSESSION: Windows is ending the session and may end this process as soon as the window returns, so this
    // makes no system-folder operation and returns within the budget. The job is asked to stop at its next safe point
    // (no new run starts), and its local job file records the pause when no run holds the job. A run that holds it saves
    // its own pause at its safe point if it gets there in time; if not, the job file keeps its last step, which resumes
    // the same way. The lease is not released and the Commit pending marker is not changed here (both are in the system
    // folder); Windows closes the lock file with the process. The startup entry stays. True when the pause was saved
    // or the run stopped within the budget.
    internal bool PauseForSignOut(TimeSpan budget)
    {
        CancellationTokenSource source;
        Task running;
        string system;
        lock (gate)
        {
            if (!active)
                return false;
            source = cancel;
            running = loop;
            system = systemId;
        }
        Stopwatch clock = Stopwatch.StartNew();
        source.Cancel();
        Task<bool> note = Task.Run(() => storage.PauseCommitJobForSignOut(system, SignOutPauseMessage));
        try
        {
            if (note.Wait(budget) && note.Result)
                return true;
            TimeSpan left = budget - clock.Elapsed;
            return left > TimeSpan.Zero && running.Wait(left);
        }
        catch
        {
            return false;
        }
    }
}

// The per-user startup value (see CommitJobRunner above). A test build never touches the real Run key: under
// RAPTOR_E2E the default key is a per-process key under HKCU\Software\RAPTOR-Tests-<guid>, which the tests delete.
internal sealed class CommitJobStartupEntry
{
    internal const string ValueName = "R.A.P.T.O.R. Background Commit";
#if RAPTOR_E2E
    internal static readonly string TestKeyRoot = @"Software\RAPTOR-Tests-" + Guid.NewGuid().ToString("N");
    internal static readonly string DefaultKeyPath = TestKeyRoot + @"\Run";
#else
    internal const string DefaultKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
#endif
    private readonly string keyPath;
    private readonly string command;

    internal CommitJobStartupEntry(string keyPath, string command)
    {
        this.keyPath = keyPath;
        this.command = command;
    }

    internal string Command
    {
        get { return command; }
    }

    // The quoted path of this R.A.P.T.O.R.exe and the tray-only flag.
    internal static CommitJobStartupEntry ForThisLauncher()
    {
        return new CommitJobStartupEntry(
            DefaultKeyPath,
            "\"" + Application.ExecutablePath + "\" " + LauncherInstance.TrayOnlyFlag
        );
    }

    // Best effort: true when the value is in place. Never throws.
    internal bool Write()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath))
            {
                if (key == null)
                    return false;
                if (!String.Equals(key.GetValue(ValueName) as string, command, StringComparison.Ordinal))
                    key.SetValue(ValueName, command, RegistryValueKind.String);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    // Deletes the value when it is there; the key is opened for writing only then. True when no value is left. Never
    // throws.
    internal bool Delete()
    {
        try
        {
            if (Read() == null)
                return true;
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, true))
            {
                if (key != null)
                    key.DeleteValue(ValueName, false);
            }
            return Read() == null;
        }
        catch
        {
            return false;
        }
    }

    // The value, or null when there is none or it cannot be read.
    internal string Read()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, false))
                return key == null ? null : key.GetValue(ValueName) as string;
        }
        catch
        {
            return null;
        }
    }
}

// Keep awake (D10). SetThreadExecutionState is per thread: Hold and Release are called on the same thread.
internal static class CommitJobKeepAwake
{
    internal const uint Continuous = 0x80000000;
    internal const uint SystemRequired = 0x00000001;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    // Tests replace it to record the calls and the threads that make them.
    internal static Func<uint, uint> SetExecutionState = SetThreadExecutionState;

    internal static void Hold()
    {
        Set(Continuous | SystemRequired);
    }

    internal static void Release()
    {
        Set(Continuous);
    }

    private static void Set(uint flags)
    {
        try
        {
            SetExecutionState(flags);
        }
        catch { }
    }
}
