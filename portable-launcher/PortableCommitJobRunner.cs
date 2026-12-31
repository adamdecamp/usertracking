using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Background Commit, BG-3: drives the saved Commit job (PortableCommitJobWorker.cs) while the tray app runs. It runs
// RunCommitJobOnce on a worker thread, waits out the retry schedule between runs (or until "Retry now"), resumes a job
// left in this user's local copies when the launcher starts, and stops at the next safe point when R.A.P.T.O.R. closes.
// BG-6 (PortableCommitJobStartup.cs) adds the startup entry, keep awake, the check after a sleep, the sign-out pause and
// the Offline Files check.
// The routes, the request gate, the shutdown rules and the tray read it (PortableCommitJobTray.cs). Nothing starts
// unless PortableStorage.BackgroundCommitEnabled is on (PortableCommitJobWorker.cs).
internal sealed partial class CommitJobRunner
{
    private static readonly string[] TerminalPhases = { "stopped", "needs-reconciliation", "failed" };
    private readonly PortableStorage storage;
    private readonly object gate = new object();
    private readonly SemaphoreSlim wake = new SemaphoreSlim(0, 1);
    private string systemId = "";
    private string mappedPath = "";
    private string jobId = "";
    private string handBackSession;
    private bool active;
    private bool resumed;
    private bool retryNow;
    private bool pauseNotified;
    private bool laterRun;
    private long requestStart;
    private int mapAttempts;
    private CancellationTokenSource cancel;
    private Task loop;
    private string phase = "";
    private string outcome = "none";
    private string error = "";
    private string nextRetryUtc = "";
    private string finishedUtc = "";
    private PortableStorage.CommitJobS3Result s3;
    private Dictionary<string, object> summary = new Dictionary<string, object>();

    internal CommitJobRunner(PortableStorage storage)
    {
        this.storage = storage;
        Options = () => new PortableStorage.CommitJobWorkerOptions();
        SystemName = id => id;
        SessionWantsLease = () => true;
    }

    // The worker options for each run; tests pass a fixed clock and short waits.
    internal Func<PortableStorage.CommitJobWorkerOptions> Options { get; set; }

    // The name the tray shows for a system.
    internal Func<string, string> SystemName { get; set; }

    // Whether the page session that started the job still wants Full Access back when it completes (the launcher
    // session is still in Full Access).
    internal Func<bool> SessionWantsLease { get; set; }

    // Called after the state changes, with a balloon message (null for none) and whether it is a warning.
    internal Action<string, bool> Notify { get; set; }

    // True while a job is pending on this computer: running, waiting to retry or paused.
    internal bool Active
    {
        get
        {
            lock (gate)
                return active;
        }
    }

    internal string ActiveSystemId
    {
        get
        {
            lock (gate)
                return active ? systemId : null;
        }
    }

    // The session id of the pending job's lease, or null when no job is pending.
    internal string ActiveJobId
    {
        get
        {
            lock (gate)
                return active && !String.IsNullOrEmpty(jobId) ? jobId : null;
        }
    }

    // The records of the pending job are in the system folder; it only has to be finished.
    internal bool RecordsPublished
    {
        get
        {
            lock (gate)
                return active && (s3 != null || phase == "marker-clear-pending");
        }
    }

    internal static bool IsTerminal(string jobPhase)
    {
        return TerminalPhases.Contains(jobPhase ?? "", StringComparer.Ordinal);
    }

    // Starts driving the system's job. False when a job is already being driven. handBack is the page session that
    // takes the lease back when the job completes (Commit Session); null releases it (Log Off, or a resumed job).
    // unc is the job's stored UNC path, used while the stored folder does not answer (BG-6). commitRequestStart is when
    // the launcher began the commit-start request, for the Commit's times. published is the stored result of a job whose
    // records are in the system folder already. Writes the startup entry.
    internal bool Start(
        string system,
        string job,
        string path,
        bool resumedAtStartup,
        string handBack = null,
        string unc = null,
        long commitRequestStart = 0,
        PortableStorage.CommitJobS3Result published = null
    )
    {
        lock (gate)
        {
            if (active)
                return false;
            active = true;
            startupPending = true;
            systemId = system;
            jobId = job ?? "";
            mappedPath = path ?? "";
            uncPath = unc ?? "";
            handBackSession = resumedAtStartup ? null : handBack;
            resumed = resumedAtStartup;
            retryNow = resumedAtStartup;
            laterRun = resumedAtStartup;
            requestStart = commitRequestStart;
            pauseNotified = false;
            mapAttempts = 0;
            phase = published == null ? "lease" : "marker-clear-pending";
            outcome = "running";
            error = "";
            nextRetryUtc = "";
            finishedUtc = "";
            s3 = published;
            summary = new Dictionary<string, object>();
            cancel = new CancellationTokenSource();
            CancellationToken token = cancel.Token;
            loop = Task.Run(() => Run(system, token));
        }
        SyncStartupEntry();
        Raise(resumedAtStartup ? "Resuming Commit for " + SystemName(system) : null, false);
        return true;
    }

    // "Retry now": the next run starts at once and ignores the retry time.
    internal void RetryNow()
    {
        lock (gate)
        {
            if (!active)
                return;
            retryNow = true;
            if (wake.CurrentCount == 0)
                wake.Release();
        }
    }

    // Tray Exit (D7): asks the job to stop at its next safe point (before the next evidence file or the records file),
    // waits for it, then releases the job's lease. The job file stays, so the Commit resumes at the next launch.
    // False when the job did not stop within the timeout.
    internal bool StopAtCheckpoint(TimeSpan timeout)
    {
        Task running;
        string system;
        CancellationTokenSource source;
        lock (gate)
        {
            if (!active)
                return true;
            running = loop;
            system = systemId;
            source = cancel;
        }
        source.Cancel();
        if (!running.Wait(timeout))
            return false;
        string id;
        lock (gate)
            id = jobId;
        if (!String.IsNullOrEmpty(id))
            try
            {
                storage.ReleaseLease(system, id);
            }
            catch { }
        return true;
    }

    private async Task Run(string system, CancellationToken token)
    {
        while (true)
        {
            PortableStorage.CommitJobRunResult result;
            try
            {
                if (token.IsCancellationRequested)
                    result = new PortableStorage.CommitJobRunResult
                    {
                        Outcome = PortableStorage.CommitJobRunOutcome.Waiting,
                    };
                else
                {
                    // Registers the folder only: no shared write happens before S1 holds the lease.
                    storage.MapForCommitJob(system, mappedPath, uncPath);
                    PortableStorage.CommitJobWorkerOptions options = Options();
                    options.Cancellation = token;
                    options.LateCopiesBegin = () =>
                    {
                        lock (gate)
                            phase = "marker-clear-pending";
                    };
                    string handBack;
                    lock (gate)
                    {
                        handBack = handBackSession;
                        options.KeepLease = handBack != null;
                        options.IgnoreRetryTime = retryNow;
                        retryNow = false;
                        options.LaterRun = laterRun;
                        options.RequestStart = requestStart;
                        laterRun = true;
                        requestStart = 0;
                        outcome = "running";
                        phase = s3 == null ? "publish" : "marker-clear-pending";
                    }
                    Raise(null, false);
                    result = await RunOnceAsync(system, options).ConfigureAwait(false);
                    if (options.KeepLease)
                    {
                        long handedBack = System.Diagnostics.Stopwatch.GetTimestamp();
                        HandLeaseBack(system, result, handBack);
                        storage.AddCommitLockEnding(system, result.Job, handedBack);
                    }
                }
            }
            catch (Exception failure)
            {
                result = new PortableStorage.CommitJobRunResult
                {
                    Outcome = PortableStorage.CommitJobRunOutcome.NotMapped,
                    Message = "The system folder is not available yet. " + failure.Message,
                };
            }
            TimeSpan? wait = Record(system, result, token.IsCancellationRequested);
            if (!wait.HasValue)
                return;
            try
            {
                await wake.WaitAsync(wait.Value, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
    }

    // S5 for Commit Session: a completed job's lease goes back to the page session, so nobody can take Full Access in
    // between and the page keeps its session. A run that did not complete keeps the lease as usual. When the launcher
    // session left Full Access meanwhile, or the hand-back fails, the lease is released as the worker would have.
    private void HandLeaseBack(string system, PortableStorage.CommitJobRunResult result, string session)
    {
        string id = result.Job == null ? null : result.Job.JobId;
        if (String.IsNullOrEmpty(id) || result.Outcome != PortableStorage.CommitJobRunOutcome.Completed)
            return;
        try
        {
            if (SessionWantsLease() && storage.HandCommitJobLeaseBack(system, id, session))
                return;
        }
        catch { }
        try
        {
            storage.ReleaseLease(system, id);
        }
        catch { }
    }

    // Records one run and says how long to wait before the next, or null when the loop ends.
    private TimeSpan? Record(string system, PortableStorage.CommitJobRunResult result, bool stopping)
    {
        Dictionary<string, object> published = PublishSummary(result.PublishResponse);
        string message = null;
        bool warning = false;
        TimeSpan? wait = null;
        lock (gate)
        {
            PortableStorage.CommitJob job = result.Job;
            if (job != null)
            {
                jobId = job.JobId;
                phase = job.Phase;
                nextRetryUtc = job.NextRetryUtc ?? "";
                if (job.S3Result != null)
                    s3 = job.S3Result;
            }
            if (published != null)
                summary = published;
            // The backup is made after the publish, perhaps by a later run (PortableCommitLate.cs).
            if (job != null && job.LateCopies != null && job.LateCopies.BackupUtc != "")
                summary["backup"] = job.LateCopies.BackupUtc;
            error = result.Message ?? "";
            switch (result.Outcome)
            {
                case PortableStorage.CommitJobRunOutcome.Completed:
                    outcome = "completed";
                    phase = "completed";
                    error = "";
                    nextRetryUtc = "";
                    message = resumed
                        ? "Commit completed at "
                            + DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)
                            + " (resumed when R.A.P.T.O.R. started): "
                            + SystemName(system)
                        : "Commit complete: " + SystemName(system);
                    break;
                case PortableStorage.CommitJobRunOutcome.Paused:
                case PortableStorage.CommitJobRunOutcome.Waiting:
                case PortableStorage.CommitJobRunOutcome.NotMapped:
                    outcome = "paused";
                    // Stopped at the safe point for tray Exit: the loop ends and the job resumes at the next launch.
                    if (stopping)
                        break;
                    wait = Until(result.Outcome == PortableStorage.CommitJobRunOutcome.NotMapped);
                    if (!pauseNotified && result.Outcome != PortableStorage.CommitJobRunOutcome.Waiting)
                    {
                        pauseNotified = true;
                        message = PausedMessage(system, wait.Value);
                    }
                    break;
                case PortableStorage.CommitJobRunOutcome.NoJob:
                    outcome = "none";
                    break;
                default:
                    outcome =
                        result.Outcome == PortableStorage.CommitJobRunOutcome.Unreadable ? "unreadable"
                        : job != null && IsTerminal(job.Phase) ? job.Phase
                        : "failed";
                    message = "Commit needs attention: open R.A.P.T.O.R.";
                    warning = true;
                    break;
            }
            if (!wait.HasValue)
            {
                active = false;
                finishedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                // The startup entry goes with a job that completed or ended for good; a paused (stopped at its safe
                // point) or unreadable job keeps it (BG-6, PortableCommitJobStartup.cs).
                startupPending = outcome == "paused" || outcome == "unreadable";
            }
        }
        if (!wait.HasValue)
            SyncStartupEntry();
        Raise(message, warning || (message != null && wait.HasValue));
        return wait;
    }

    // Call under the gate. The wait until the job's next retry time, at least a second and at most 15 minutes. A
    // folder that could not be mapped is retried on the job's own schedule.
    private TimeSpan Until(bool notMapped)
    {
        if (notMapped)
            return PortableStorage.CommitJobRetryDelay(++mapAttempts);
        DateTime due;
        if (
            !DateTime.TryParse(
                nextRetryUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out due
            )
        )
            return TimeSpan.FromSeconds(1);
        TimeSpan left = due - Options().UtcNow();
        return left < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1)
            : left > PortableStorage.CommitJobDiskFullDelay ? PortableStorage.CommitJobDiskFullDelay
            : left;
    }

    // Call under the gate. The paused balloon (Part 3 of the plan), worded by what the worker reported.
    private string PausedMessage(string system, TimeSpan wait)
    {
        string after =
            wait < TimeSpan.FromMinutes(1)
                ? ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture) + " sec"
                : ((int)Math.Ceiling(wait.TotalMinutes)).ToString(CultureInfo.InvariantCulture) + " min";
        if (error.StartsWith("Not enough disk space.", StringComparison.Ordinal))
            return "Not enough disk space: the Commit for " + SystemName(system) + " retries in " + after;
        if (error.StartsWith("This information system is busy", StringComparison.Ordinal))
            return "Commit paused: another operation is running, retrying in " + after;
        if (error.StartsWith(PortableStorage.CommitCheckStoppedSentence, StringComparison.Ordinal))
            return "Commit paused: a check of the system folder found a problem, retrying in "
                + after
                + ". Open R.A.P.T.O.R. for the details.";
        if (error.StartsWith(PortableStorage.LocalCopyBusySentence, StringComparison.Ordinal))
            return "Commit paused: the local copy on this computer could not be read, retrying in " + after;
        return "Commit paused: network unavailable, retrying in " + after;
    }

    private void Raise(string message, bool warning)
    {
        Action<string, bool> notify = Notify;
        if (notify != null)
            notify(message, warning);
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return String.Equals(
                Path.GetFullPath(left).TrimEnd('\\', '/'),
                Path.GetFullPath(right).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase
            );
        }
        catch
        {
            return false;
        }
    }
}
