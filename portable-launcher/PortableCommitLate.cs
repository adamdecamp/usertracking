using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// The late copies of a background Commit: what the job writes after the records file, its checksum and the COMMIT line.
// They are the copy of the catalog with the catalog heads, the backup and the daily CSV. The foreground Commit, a
// restore and a plain save write them where they always did. The order, what a stop after each step leaves, and who
// finishes it (each step ends with a save of the job file, but for the first):
//
// 1. Records file, checksum. The journal of the write stays. The next run writes the checksum again from the journal,
//    finds its records committed, and notes the backup and the CSV then. Anyone else who opens the system in Full
//    Access, with any release the records allow, does the checksum and the heads from the journal.
// 2. after-records-noted: the job file holds the final request and the copies still to do. From here to step 7 the next
//    run on this computer does the rest, also after a restart. Another computer that takes over, or an older release,
//    finishes the heads from the journal; the backup and the CSV of this Commit are then not made.
// 3. Reports, unarchived PDFs, old copies of moved files, the end of the local copy; then ManifestCommitted.
//    A job that has it never publishes again.
// 4. The COMMIT line, then AuditRecorded, in phase marker-clear-pending. An older release that finds the job now clears
//    the marker and removes the job.
// 5. after-records-heads: the heads name the new records, the journal is gone and unused sections are removed.
// 6. after-records-backup: the backup is there. Then the CSV.
// 7. The marker is cleared, Full Access goes back or is released, and the job file is removed.
//
// - The backup and the CSV come from the request stored in the job file, never from the local copy.
// - Before each copy, and before a later run queues one that failed, the job asks for the fence. Lost: no more copies;
//   the heads are left to the journal. Unknown: the job pauses. After a restart the job takes the lease again first.
// - A copy that fails gets one try, with the retries every write has. The backup and the CSV then go to the queue of the
//   launcher, the job gets a warning and an audit line of its own, and it ends: a full disk never holds the next Commit
//   back. The queue writes them only while the records in the system folder are still this Commit's (BackupStillWanted).
//   Heads that fail are left to the journal, which the next save or Commit finishes before it writes.
// - A job that ends for good after step 1 and before step 4 (another session took Full Access, or a check failed) says
//   in the same audit line that the backup and the CSV are missing, and mostly in its message too (TellLateStop).
// - The copies are written outside RootLock and the storage slot. While they are, RecoverTransactions and the complete
//   check pass the journal by (IsLateJournal), and the backup queue passes the system by. The GET routes that reach
//   RecoverTransactions on the system folder are scan and locations (complete); verify reaches the journals through
//   the complete check. catalog-recovery reads the heads, so it waits (lateCopiesGate).
//   Order: lateCopiesGate, then RootLock; the copies never take RootLock.
// - The page that started the Commit may edit again from the start of step 5 (PortableCommitEarlyEditing.cs).
internal sealed partial class PortableStorage
{
    private const string CommitCopiesPrefix = "COMMIT COPIES: ";

    // Every warning about the late copies starts with it, and no other (WarningsBeforeCopies).
    private const string LateWarningStart = "The records were committed, but ";
    private const string LateCopyFailedText =
        LateWarningStart + "the backup snapshot or daily CSV could not be written to System/backup.";
    private readonly object lateCopiesGate = new object();

    // The late copies of the run going on now, or null. Set under RootLock.
    private volatile LateStage lateStage;

    // Called with "heads", "backup" or "csv" before the lease check of that copy.
    internal static Action<string> BeforeLateCopyForTests { get; set; }

    private sealed class LateStage
    {
        internal string Journal = "";

        // Set once the copies are being written.
        internal volatile string SystemId;

        // This run wrote the records: nothing needs to be compared, and these are known.
        internal bool Wrote;
        internal CatalogRecoveryHead Previous;
        internal HashSet<string> Sections;
    }

    internal sealed partial class CommitJobWorkerOptions
    {
        // Called when the records and the COMMIT line of the job are in the system folder.
        public Action LateCopiesBegin { get; set; }

        // Called once the job is about to write its late copies and still has the lease (PortableCommitEarlyEditing.cs).
        public Action<CommitJob> EditingMayBegin { get; set; }
    }

    // Steps 5 and 6, after the COMMIT line. Each part can run again. Errors of a copy end here; those of the lease, of
    // the job file and of the audit log pause the job.
    private void FinishLateCopies(CommitJob job, CommitJobWorkerOptions options)
    {
        if (options.LateCopiesBegin != null)
            options.LateCopiesBegin();
        CommitLateCopies late = job.LateCopies;
        if (late == null)
            return;
        try
        {
            if (late.Heads || late.Backup || late.Csv)
                WriteLateCopies(job, options);
            // A run after a stop has no copy left to try, but another session may have committed since.
            else if (late.Problem == "failed" && !(TakeLateLease(job, options) && LateLeaseHolds(job, options)))
                LoseLateCopies(job);
            if (late.Problem == "failed")
                QueueLateBackup(job);
        }
        finally
        {
            lateStage = null;
        }
        if (late.Problem != "" && !late.Told)
        {
            TellLateProblem(job);
            late.Told = true;
            SaveCommitJob(job);
        }
    }

    private Dictionary<string, object> LateRequest(CommitJob job)
    {
        return ObjectDictionary(json.DeserializeObject(Encoding.UTF8.GetString(job.Envelope)));
    }

    private static byte[] LateCsv(Dictionary<string, object> request)
    {
        return Encoding.UTF8.GetBytes(Convert.ToString(request["csv"], CultureInfo.InvariantCulture) ?? "");
    }

    private void WriteLateCopies(CommitJob job, CommitJobWorkerOptions options)
    {
        CommitLateCopies late = job.LateCopies;
        string systemId = job.SystemId;
        bool ours = TakeLateLease(job, options);
        LateStage stage;
        // A read or a flush of the queue that is going on ends first.
        lock (RootLock(systemId))
        {
            stage = lateStage ?? new LateStage { Journal = late.Journal };
            stage.SystemId = systemId;
            lateStage = stage;
        }
        Dictionary<string, object> request = LateRequest(job);
        string root = Root(systemId);
        // A later run: someone may have committed since. The heads make the same check themselves.
        if (ours && !stage.Wrote && !late.Heads)
            ours = LateRecordsInPlace(job, root);
        if (ours && options.EditingMayBegin != null)
            options.EditingMayBegin(job);
        Func<string, bool> next = copy =>
        {
            if (BeforeLateCopyForTests != null)
                BeforeLateCopyForTests(copy);
            return ours = ours && LateLeaseHolds(job, options);
        };
        lock (lateCopiesGate)
        {
            if (late.Heads && next("heads") && (ours = FinishLateHeads(job, stage)))
            {
                late.Heads = false;
                SaveCommitJob(job);
                FailAfter("after-records-heads");
            }
            if (late.Backup && next("backup"))
            {
                CommitStep("endBackup");
                try
                {
                    string created = CreateSnapshot(
                        SupportDirectory(root, "backup"),
                        ObjectDictionary(request["database"]),
                        stage.Wrote
                    );
                    FailAfter("commit-backup");
                    // What waited in the queue is older than this backup.
                    DropWaitingBackup(systemId);
                    late.BackupUtc = LateBackupTime(root, created);
                }
                catch (Exception error)
                {
                    LateCopyFailed(job, error);
                }
                late.Backup = false;
                SaveCommitJob(job);
                FailAfter("after-records-backup");
            }
            if (late.Csv && next("csv"))
            {
                CommitStep("endBackup");
                try
                {
                    WriteLateCsv(systemId, root, LateCsv(request), stage.Wrote);
                }
                catch (Exception error)
                {
                    LateCopyFailed(job, error);
                }
                late.Csv = false;
                SaveCommitJob(job);
            }
        }
        if (ours)
            return;
        if (late.Backup || late.Csv)
            LoseLateCopies(job);
        else
        {
            late.Heads = false;
            SaveCommitJob(job);
        }
    }

    private void LoseLateCopies(CommitJob job)
    {
        CommitLateCopies late = job.LateCopies;
        late.Heads = late.Backup = late.Csv = false;
        // The line about a copy that failed promises another try, so a second line takes that back.
        late.Told &= late.Problem != "failed";
        late.Problem = "lost";
        // The queue must not write what is older than the records of the session that took over.
        DropWaitingBackup(job.SystemId);
        AddLateWarning(
            job,
            LateWarningStart
                + "not all of the backup and the daily CSV were written, because another session took Full Access or changed the records."
        );
        SaveCommitJob(job);
    }

    private void WriteLateCsv(string systemId, string root, byte[] csv, bool changed)
    {
        string path = Path.Combine(
            SupportDirectory(root, "backup"),
            "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".csv"
        );
        if (
            changed
            || !File.Exists(path)
            || !String.Equals(TryFileHash(path), Sha256Bytes(csv), StringComparison.OrdinalIgnoreCase)
        )
            AtomicWrite(path, csv);
        lock (backupGate)
        {
            PendingBackupState pending;
            if (pendingBackups.TryGetValue(systemId, out pending))
                pending.CsvBytes = null;
        }
    }

    // Step 5. False when the records in the system folder are not this Commit's any more. When the heads cannot be
    // written the journal stays, and no section is removed.
    private bool FinishLateHeads(CommitJob job, LateStage stage)
    {
        CommitStep("endCatalog");
        try
        {
            string root = Root(job.SystemId),
                manifest = SystemFile(root, ManifestFilename),
                journal = job.LateCopies.Journal.Length == 0
                    ? null
                    : Path.Combine(SupportDirectory(root, "Storage Transactions"), job.LateCopies.Journal);
            byte[] catalog = ReadAllBytesWithRetry(manifest, ManifestLimit);
            string hash = Sha256Bytes(catalog);
            if (!String.Equals(hash, job.S3Result.FinalManifestSha256, StringComparison.OrdinalIgnoreCase))
                return false;
            if (stage.Wrote)
                CommitCatalogRecoveryHeads(root, catalog, hash, stage.Previous, journal);
            else
                EnsureCatalogRecoveryHeads(root, manifest);
            // Another launcher that finished this write may have saved since, with sections this one does not know. A
            // later run does not know the sections in use either; the next Commit removes the ones left.
            if (journal != null && CompleteTransaction(journal) && stage.Wrote)
                PruneManifestShardFiles(root, stage.Sections);
        }
        catch (Exception error)
        {
            Program.WriteLocalError("Commit: the catalog copies were left to the next save", error);
        }
        return true;
    }

    // After a restart nobody here holds the lease. False when it is certain that another session had it since.
    private bool TakeLateLease(CommitJob job, CommitJobWorkerOptions options)
    {
        options.Cancellation.ThrowIfCancellationRequested();
        lock (mapGate)
            if (heldLeases.ContainsKey(job.SystemId))
                return true;
        string reason;
        CommitJobLeaseState state = EnsureCommitJobLease(job, out reason);
        CommitStep("endLock");
        if (state == CommitJobLeaseState.Unknown)
            throw new IOException(reason);
        if (state == CommitJobLeaseState.Lost)
            return false;
        SaveCommitJob(job);
        // The marker is still there from before the restart; from now on this launcher keeps it fresh.
        PendingPublicationMarker marker = ReadPendingPublicationMarker(job.SystemId);
        if (marker != null && marker.Readable && String.Equals(marker.JobId, job.JobId, StringComparison.Ordinal))
            lock (pendingPublicationGate)
            {
                marker.FenceGeneration = job.FenceGeneration;
                pendingPublicationHeartbeats[job.SystemId] = marker;
                EnsurePendingPublicationTimer();
            }
        return true;
    }

    private bool LateLeaseHolds(CommitJob job, CommitJobWorkerOptions options)
    {
        options.Cancellation.ThrowIfCancellationRequested();
        CommitStep("endLock");
        string reason;
        CommitJobLeaseState state = CommitJobLeaseAfterStop(job, out reason);
        if (state == CommitJobLeaseState.Unknown)
            throw new IOException(reason);
        return state == CommitJobLeaseState.Owned;
    }

    private static void LateCopyFailed(CommitJob job, Exception error)
    {
        if (job.LateCopies.Problem == "")
            AddLateWarning(
                job,
                LateCopyFailedText
                    + " R.A.P.T.O.R. tries again in the background and at logoff. "
                    + CleanLine(error.Message, 240)
            );
        job.LateCopies.Problem = "failed";
    }

    // First, so that a long list never cuts it. A copy that failed and is then lost is not tried again, so the earlier
    // warning goes.
    private static void AddLateWarning(CommitJob job, string warning)
    {
        string[] others = job
            .S3Result.Warnings.Where(item => !item.StartsWith(LateCopyFailedText, StringComparison.Ordinal))
            .ToArray();
        job.S3Result.WarningCount += 1 - (job.S3Result.Warnings.Length - others.Length);
        job.S3Result.Warnings = BoundCommitJobWarnings(new[] { warning }.Concat(others));
    }

    // One line for each problem of the job: a copy that failed can be lost later. When the log cannot be written now, the
    // line waits on this computer for the next Commit (PortableWaitingAudit.cs); a job that stopped before it noted that
    // finds it there. keepHere: it waits there at once.
    private void TellLateProblem(CommitJob job, bool keepHere = false)
    {
        CommitStep("endAudit");
        string jobText = "; job " + job.JobId,
            line =
                CommitCopiesPrefix
                + (
                    job.LateCopies.Problem == "lost"
                        ? "not all of the backup and the daily CSV were written after the records were committed, because another session took Full Access or changed the records"
                    : job.LateCopies.Problem == "stopped"
                        ? "not all of the backup and the daily CSV were written after the records were committed, because the Commit stopped before that"
                    : "the backup or the daily CSV could not be written after the records were committed; R.A.P.T.O.R. tries again on this computer while it is open and these records are in place"
                )
                + jobText,
            first = CommitJobAuditFirstFile(DateTime.UtcNow, new[] { job.CreatedUtc, job.AuditFromUtc });
        Func<string, bool> same = action => action.StartsWith(line, StringComparison.Ordinal);
        Exception error = new IOException(line);
        try
        {
            // The page may be adding lines of its own to the same file, here and below.
            lock (RootLock(job.SystemId))
                if (ReadShareMoveAudit(LocalWorkspaceRoot(job.SystemId)).Any(item => same(item.Line)))
                    return;
            if (!keepHere)
            {
                AppendAuditBatch(
                    job.SystemId,
                    new[] { line },
                    directory => AuditActionsFrom(directory, first, job.JobId, same).Any()
                );
                return;
            }
        }
        catch (Exception failure)
        {
            error = failure;
        }
        ShareMoveAuditLine kept = NewShareMoveAuditLine(WaitingWorkKey, line);
        kept.Key += kept.Id;
        kept.Move = kept.Id;
        kept.Actor = actor;
        bool waits;
        lock (RootLock(job.SystemId))
            waits = TryKeepWorkLines(job.SystemId, new List<ShareMoveAuditLine> { kept }, DateTime.UtcNow);
        if (!waits)
            Program.WriteLocalError("Commit: the audit line about the backup was not written", error);
    }

    // Step 7. Backups that failed now, or that waited and fail again, stay in the queue and do not hold the job back.
    private void FlushBackupsAfterJob(CommitJob job)
    {
        if (job.LateCopies != null && job.LateCopies.Problem == "failed")
            return;
        try
        {
            FinalizePendingBackups();
        }
        catch (Exception)
        {
            CommitStep("ended");
        }
    }
}
