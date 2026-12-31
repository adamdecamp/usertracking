using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Background Commit, BG-2: the worker that runs a saved Commit job (PortableCommitJob.cs) through S1 (the lease,
// PortableCommitJobLease.cs, then the shared marker, BG-5, PortableCommitJobMarker.cs), S3 (publish), S4 (the COMMIT
// audit line, BG-4, PortableCommitJobAudit.cs), the late copies (PortableCommitLate.cs) and S5 (finish, which clears the
// marker). S2, the queued file moves, runs inside S3 (BG-7): before hand-off the page records each move in the local
// copy's move ledger (app/application/commit-preparation.ts), and PublishWorkspace copies the moved files on the system
// folder, writes the records and removes the old copies (PortableShareMovesCommit.cs, PortableShareMovesStage.cs and
// PortableShareMovesRetire.cs), for this job exactly as for the foreground Commit. The job never writes the reserved
// queued-moves phase. The launcher drives RunCommitJobOnce through CommitJobRunner (PortableCommitJobRunner.cs), and
// only while BackgroundCommitEnabled is on.
//
// One run loads the job, does what is due and saves the job after every step, so a run stopped at any point resumes
// from the job file and the publication journal. PublishWorkspace is reused as it is: a re-run after the records file
// was committed takes its manifestAlreadyCommitted or noChanges path, or finds the records unchanged (SaveManifest
// never rewrites the same records), so the records file is not written again; evidence already in the system folder
// is reused, not copied twice.
internal sealed partial class PortableStorage
{
    internal static readonly TimeSpan CommitJobDiskFullDelay = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan[] CommitJobRetryDelays =
    {
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(15),
    };
    private readonly object commitJobRunGate = new object();

    // The switch for background Commit (BG-3). It is on. workspace-status offers background Commit only for a system
    // whose records file passes the version gate (D9, BackgroundCommitOffered in PortableCommitJobMarker.cs) and whose
    // folder is not served from the Offline Files cache; Commit Session and Log Off then hand the Commit to the job,
    // and everywhere else the page commits in the foreground as before. Set to false, it turns background Commit off
    // again: workspace-status reports backgroundCommit false, commit-start and commit-status are refused, and a
    // launcher start deletes the startup entry (PortableCommitJobStartup.cs).
    private const bool BackgroundCommitReleased = true;

    // Tests only: runs the switched-off paths with the switch on.
    internal static bool BackgroundCommitDisabledForTests { get; set; }

    internal static bool BackgroundCommitEnabled
    {
        get { return BackgroundCommitReleased && !BackgroundCommitDisabledForTests; }
    }

    // Called with the system id just before the publish step calls PublishWorkspace, and just before the finish step.
    internal static Action<string> BeforeCommitJobPublishForTests { get; set; }
    internal static Action<string> BeforeCommitJobFinishForTests { get; set; }

    internal sealed partial class CommitJobWorkerOptions
    {
        // The clock for the retry schedule; tests pass a fixed one.
        public Func<DateTime> UtcNow = () => DateTime.UtcNow;

        // The wait before the next run after the given attempt, and the wait after a full disk.
        public Func<int, TimeSpan> RetryDelay = CommitJobRetryDelay;
        public TimeSpan DiskFullDelay = CommitJobDiskFullDelay;

        // How long the publish step waits for the system's storage slot before pausing.
        public TimeSpan SlotWait = TimeSpan.FromMinutes(2);

        // Run now even if the next retry is not due yet ("Retry now").
        public bool IgnoreRetryTime { get; set; }

        // Keep the job's Full Access lease when the job finishes, instead of releasing it.
        public bool KeepLease { get; set; }

        // Set when R.A.P.T.O.R. is closing (tray Exit). Checked before the run starts, while it waits for the storage
        // slot and before each evidence file and the records file; the job then pauses there and resumes later.
        public CancellationToken Cancellation { get; set; }
    }

    internal enum CommitJobRunOutcome
    {
        NoJob,
        NotMapped,
        Unreadable,
        Waiting,
        Completed,
        Paused,
        Stopped,
        NeedsReconciliation,
        Failed,
    }

    internal sealed class CommitJobRunResult
    {
        public CommitJobRunOutcome Outcome;
        public string Message = "";
        public string NextRetryUtc = "";

        // The job as last saved, or as it was when finished; null when no job could be loaded.
        public CommitJob Job;

        // PublishWorkspace's answer when this run published; empty when the run did not reach the publish.
        public string PublishResponse = "";
    }

    // 30 seconds, 1, 2, 5 and 10 minutes, then 15 minutes for every later attempt. attempt counts from 1.
    internal static TimeSpan CommitJobRetryDelay(int attempt)
    {
        return CommitJobRetryDelays[Math.Max(0, Math.Min(attempt, CommitJobRetryDelays.Length) - 1)];
    }

    // One pass over the system's job. Blocks for as long as the publish runs: call it from a worker thread, never the
    // UI thread (CommitJobRunner runs it on a dedicated thread, PortableCommitJobStartup.cs). A job that cannot be
    // read is left untouched and reported. A stopped, needs-reconciliation or failed job is reported and not run again.
    // RunCommitJobOnce (PortableCommitJobAudit.cs) calls it and times it.
    private CommitJobRunResult RunCommitJobPass(string systemId, CommitJobWorkerOptions options)
    {
        ValidateSystemId(systemId);
        lock (mapGate)
            if (!roots.ContainsKey(systemId))
                return CommitJobRun(CommitJobRunOutcome.NotMapped, null, "The system folder is not mapped.");
        if (!Monitor.TryEnter(commitJobRunGate))
            return CommitJobRun(CommitJobRunOutcome.Waiting, null, "The background Commit is already running.");
        try
        {
            CommitJobLoadResult load = LoadCommitJob(systemId);
            if (load.Status == CommitJobLoadStatus.None)
                return CommitJobRun(CommitJobRunOutcome.NoJob, null, "");
            if (load.Status == CommitJobLoadStatus.Unreadable)
                return CommitJobRun(CommitJobRunOutcome.Unreadable, null, load.Reason);
            CommitJob job = load.Job;
            if (job.Phase == "stopped")
                return CommitJobRun(CommitJobRunOutcome.Stopped, job, job.LastError);
            if (job.Phase == "needs-reconciliation")
                return CommitJobRun(CommitJobRunOutcome.NeedsReconciliation, job, job.LastError);
            if (job.Phase == "failed")
                return CommitJobRun(CommitJobRunOutcome.Failed, job, job.LastError);
            if (options.Cancellation.IsCancellationRequested)
                return CommitJobRun(CommitJobRunOutcome.Waiting, job, job.LastError);
            if (!options.IgnoreRetryTime && !String.IsNullOrEmpty(job.NextRetryUtc))
            {
                DateTime due = DateTime.Parse(
                    job.NextRetryUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
                );
                if (due > options.UtcNow())
                    return CommitJobRun(CommitJobRunOutcome.Waiting, job, job.LastError);
            }
            try
            {
                if (!job.ManifestCommitted)
                {
                    job.Phase = "lease";
                    SaveCommitJob(job);
                    string reason;
                    CommitJobLeaseState lease = EnsureCommitJobLease(job, out reason);
                    if (lease == CommitJobLeaseState.Lost)
                        return EndCommitJob(job, "stopped", CommitJobRunOutcome.Stopped, reason);
                    if (lease == CommitJobLeaseState.Unknown)
                        return PauseCommitJob(job, options, reason, false);
                    WritePendingPublicationMarker(job);
                    PublishCommitJob(job, options);
                }
                if (!job.AuditRecorded)
                    AuditCommitJob(job);
                FinishLateCopies(job, options);
                FinishCommitJob(job, options);
                return CommitJobRun(CommitJobRunOutcome.Completed, job, "");
            }
            catch (Exception error)
            {
                return CommitJobFailure(job, options, error);
            }
        }
        finally
        {
            lateStage = null;
            Monitor.Exit(commitJobRunGate);
        }
    }

    // S3. Takes the system's storage slot (PortableStorageQueue.cs), the one the HTTP workspace-publish takes, so the
    // local preparation and save inside PublishWorkspace never race an HTTP mutation. Every lease check inside
    // PublishWorkspace is OwnsLease, a real fence read. The result is saved before anything else happens.
    private void PublishCommitJob(CommitJob job, CommitJobWorkerOptions options)
    {
        string systemId = job.SystemId;
        SemaphoreSlim slot = StorageQueue(systemId);
        if (!slot.Wait(options.SlotWait, options.Cancellation))
        {
            string active = ActiveStorageOperation(systemId);
            throw new TimeoutException(
                "This information system is busy completing "
                    + (String.IsNullOrWhiteSpace(active) ? "another verified operation" : active)
                    + "; the background Commit will retry."
            );
        }
        SetActiveStorageOperation(systemId, "background commit");
        try
        {
            bool resumed = job.PublishStarted;
            job.Phase = "publish";
            job.PublishStarted = true;
            SaveCommitJob(job);
            if (BeforeCommitJobPublishForTests != null)
                BeforeCommitJobPublishForTests(systemId);
            string response = PublishWorkspace(
                systemId,
                job.Envelope,
                () =>
                {
                    options.Cancellation.ThrowIfCancellationRequested();
                    return OwnsLease(systemId, job.JobId);
                },
                null,
                (database, csv, heads, backup) => NoteLateCopies(job, database, csv, heads, backup)
            );
            job.PublishResponse = response;
            Dictionary<string, object> result = ObjectDictionary(json.DeserializeObject(response));
            string manifestHash = Convert.ToString(
                result.ContainsKey("manifestSha256") ? result["manifestSha256"] : null,
                CultureInfo.InvariantCulture
            );
            if (!IsSha256(manifestHash))
            {
                string sharedManifest = SystemFile(Root(systemId), ManifestFilename);
                manifestHash = File.Exists(sharedManifest)
                    ? ReadManifestChecksumHash(sharedManifest, false)
                    : AbsentSharedManifestHash;
            }
            object[] warnings = result.ContainsKey("completionErrors")
                ? ObjectArray(result["completionErrors"])
                : new object[0];
            job.S3Result = new CommitJobS3Result
            {
                PublishedFiles = CommitJobCount(result, "publishedFiles"),
                CompletedFiles = CommitJobCount(result, "completedFiles"),
                Warnings = BoundCommitJobWarnings(
                    warnings.Select(item => Convert.ToString(item, CultureInfo.InvariantCulture))
                ),
                FinalManifestSha256 = manifestHash.ToLowerInvariant(),
                // A resumed run that published nothing must not report zeros for what an earlier run published.
                NoChanges =
                    CommitJobFlag(result, "noChanges") || (resumed && CommitJobFlag(result, "nothingPublished")),
                EvidenceFastPath = CommitJobFlag(result, "evidenceFastPath"),
                PublishedReports = CommitJobCount(result, "publishedReports"),
                PublishedErrorReports = CommitJobCount(result, "publishedErrorReports"),
                WarningCount = warnings.Length,
                Resumed = resumed,
            };
            job.ManifestCommitted = true;
            job.Attempt = 0;
            job.NextRetryUtc = "";
            job.LastError = "";
            SaveCommitJob(job);
        }
        finally
        {
            ClearActiveStorageOperation(systemId);
            slot.Release();
        }
    }

    // S5. Each part can run again: clearing a marker already gone, releasing a lease the job no longer holds and
    // flushing no backups do nothing. A marker clear that fails (share unavailable) throws, so the job pauses and the
    // next run, in marker-clear-pending, clears it; the take-over notice for the job goes too. The job file goes last.
    private void FinishCommitJob(CommitJob job, CommitJobWorkerOptions options)
    {
        if (job.Phase != "marker-clear-pending")
        {
            job.Phase = "marker-clear-pending";
            job.NextRetryUtc = "";
            SaveCommitJob(job);
        }
        if (BeforeCommitJobFinishForTests != null)
            BeforeCommitJobFinishForTests(job.SystemId);
        FinishPendingPublication(job);
        if (!options.KeepLease)
            ReleaseLease(job.SystemId, job.JobId);
        FlushBackupsAfterJob(job);
        DeleteCommitJob(job.SystemId);
    }

    // Sorts a failure into the retry table. A lost lease is checked again so that only a certain loss stops the job; a
    // changed records file needs reconciliation; a full disk pauses, a path that is too long fails the job
    // (PortablePathLength.cs says when it pauses), a check that fails before Commit's first write fails the job as
    // CommitRecordsCheckEndsJob says (PortableStartChecksGate.cs), and any other file, network or busy error pauses.
    // An evidence file that failed validation or SHA-256 verification pauses until the job has made as many attempts
    // as the retry table has steps (every pause since the last publish counts), then fails the job. Any other error
    // fails the job, unless the records file may already hold the job's records: then the job pauses, and its next
    // run takes PublishWorkspace's already-committed path or goes on to the finish step. A stopped,
    // needs-reconciliation or failed job is kept, not deleted.
    private CommitJobRunResult CommitJobFailure(CommitJob job, CommitJobWorkerOptions options, Exception error)
    {
        string message = CleanLine(error.Message, 1000);
        if (error is OperationCanceledException && options.Cancellation.IsCancellationRequested)
            return SaveCommitJobOutcome(StopCommitJobAtCheckpoint(job), CommitJobRunOutcome.Paused);
        if (error is PublicationLeaseLostException)
        {
            string reason;
            CommitJobLeaseState state = CommitJobLeaseAfterStop(job, out reason);
            return state == CommitJobLeaseState.Lost
                ? EndCommitJob(job, "stopped", CommitJobRunOutcome.Stopped, message + " " + reason)
                : PauseCommitJob(job, options, message + " " + reason, false);
        }
        if (IsPublicationBaseMoved(error))
            return EndCommitJob(job, "needs-reconciliation", CommitJobRunOutcome.NeedsReconciliation, message);
        if (IsDiskFull(error))
            return PauseCommitJob(job, options, message, true);
        if (CommitRecordsCheckEndsJob(job, error, ref message) || PathLengthEndsCommitJob(job, error, ref message))
            return EndCommitJob(job, "failed", CommitJobRunOutcome.Failed, message);
        if (IsPublicationEvidenceUnverified(error) && job.Attempt + 1 >= CommitJobRetryDelays.Length)
            return EndCommitJob(job, "failed", CommitJobRunOutcome.Failed, message);
        if (error is IOException || error is UnauthorizedAccessException || error is TimeoutException)
            return PauseCommitJob(job, options, message, false);
        if (CommitJobRecordsMayBeCommitted(job))
            return PauseCommitJob(job, options, message, false);
        return EndCommitJob(job, "failed", CommitJobRunOutcome.Failed, message);
    }

    // True when the job's records may already be in the system folder: the job saved its publish result, the
    // publication journal reached manifest-committed, or the records file's state hash is the job's or the journal's
    // target. unknown when this cannot be told (the records file or the journal could not be read): true, so that an
    // unknown never ends a job whose records were published.
    private bool CommitJobRecordsMayBeCommitted(CommitJob job, bool unknown = true)
    {
        if (job.ManifestCommitted)
            return true;
        try
        {
            string journalPath = LocalWorkspacePublicationPath(LocalWorkspaceRoot(job.SystemId)),
                journalPhase = "",
                journalTarget = "";
            if (File.Exists(journalPath))
            {
                Dictionary<string, object> journal = ObjectDictionary(
                    json.DeserializeObject(ReadProtectedLocalJson(journalPath, "workspace-publication", JournalLimit))
                );
                journalPhase = Convert.ToString(journal["phase"], CultureInfo.InvariantCulture);
                journalTarget = Convert.ToString(journal["targetStateHash"], CultureInfo.InvariantCulture);
            }
            if (journalPhase == "manifest-committed")
                return true;
            string shared = ReadManifest(job.SystemId);
            if (shared == null)
                return false;
            string sharedHash = StateHash(ValidateDatabase(shared));
            return String.Equals(sharedHash, job.RequestedStateHash, StringComparison.OrdinalIgnoreCase)
                || String.Equals(sharedHash, journalTarget, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return unknown;
        }
    }

    private static bool IsDiskFull(Exception error)
    {
        for (Exception current = error; current != null; current = current.InnerException)
        {
            // ERROR_DISK_FULL (112) and ERROR_HANDLE_DISK_FULL (39).
            int code = current.HResult & 0xFFFF;
            if (current is IOException && (code == 112 || code == 39))
                return true;
        }
        return false;
    }

    // R.A.P.T.O.R. is closing: the job stopped between files, before the records file, and runs again as soon as the
    // launcher next starts. Its marker says "paused" first; then the caller releases the lease.
    private CommitJob StopCommitJobAtCheckpoint(CommitJob job)
    {
        job.Phase = "paused";
        job.NextRetryUtc = "";
        job.LastError =
            "Paused because R.A.P.T.O.R. was closed. The Commit continues the next time R.A.P.T.O.R. opens on this computer.";
        PausePendingPublicationMarker(job);
        return job;
    }

    // Keeps the lease and schedules the next run: by default the retry table, or 15 minutes when the disk is full.
    private CommitJobRunResult PauseCommitJob(
        CommitJob job,
        CommitJobWorkerOptions options,
        string message,
        bool diskFull
    )
    {
        job.Attempt = job.Attempt + 1;
        TimeSpan delay = diskFull ? options.DiskFullDelay : options.RetryDelay(job.Attempt);
        job.NextRetryUtc = options.UtcNow().Add(delay).ToString("o", CultureInfo.InvariantCulture);
        job.Phase = "paused";
        job.LastError = (diskFull ? "Not enough disk space. " : "") + message;
        SetPendingPublicationPhase(job.SystemId, "paused");
        return SaveCommitJobOutcome(job, CommitJobRunOutcome.Paused);
    }

    // A terminal phase for automation. The job is kept for the operator; its own marker is cleared (best effort) and
    // its lease released so the next interactive Full Access can reconcile; a stopped job gets a Recovery Center entry.
    private CommitJobRunResult EndCommitJob(CommitJob job, string phase, CommitJobRunOutcome outcome, string message)
    {
        message = TellLateStop(job, phase, message);
        message = EndCommitJobMarker(job, phase, message);
        job.Phase = phase;
        job.NextRetryUtc = "";
        job.LastError = message;
        CommitJobRunResult result = SaveCommitJobOutcome(job, outcome);
        try
        {
            ReleaseLease(job.SystemId, job.JobId);
        }
        catch { }
        return result;
    }

    private CommitJobRunResult SaveCommitJobOutcome(CommitJob job, CommitJobRunOutcome outcome)
    {
        try
        {
            SaveCommitJob(job);
            return CommitJobRun(outcome, job, job.LastError);
        }
        catch (Exception error)
        {
            return CommitJobRun(
                outcome,
                job,
                job.LastError + " The job file could not be updated: " + CleanLine(error.Message, 300)
            );
        }
    }

    private static CommitJobRunResult CommitJobRun(CommitJobRunOutcome outcome, CommitJob job, string message)
    {
        return new CommitJobRunResult
        {
            Outcome = outcome,
            Job = job,
            Message = message ?? "",
            NextRetryUtc = job == null ? "" : job.NextRetryUtc ?? "",
            PublishResponse = job == null ? "" : job.PublishResponse ?? "",
        };
    }
}
