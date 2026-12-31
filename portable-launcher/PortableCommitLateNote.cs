using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// The note of the late copies in the background Commit's job file (PortableCommitLate.cs writes the copies and has the
// whole order), which journal of the system folder belongs to them, what the backup queue may still write for a job, and
// what is told when they are not made or when their run paused.
internal sealed partial class PortableStorage
{
    // In the job file: the copies still to do. An earlier release ignores it.
    internal sealed class CommitLateCopies
    {
        public bool Heads;
        public bool Backup;
        public bool Csv;

        // The file name of the journal that stays until the heads are done, or "".
        public string Journal = "";

        // When the backup was made, or "". The page shows it, also after a run that paused.
        public string BackupUtc = "";

        // "", "failed", "lost" or "stopped", and whether the audit line about it is written.
        public string Problem = "";
        public bool Told;
    }

    private static Dictionary<string, object> LateCopiesHeader(CommitLateCopies late)
    {
        return late == null
            ? null
            : new Dictionary<string, object>
            {
                { "heads", late.Heads },
                { "backup", late.Backup },
                { "csv", late.Csv },
                { "journal", late.Journal },
                { "backupUtc", late.BackupUtc },
                { "problem", late.Problem },
                { "told", late.Told },
            };
    }

    private static CommitLateCopies ParseLateCopies(Dictionary<string, object> header)
    {
        object value;
        if (!header.TryGetValue("lateCopies", out value) || value == null)
            return null;
        Dictionary<string, object> late = ObjectDictionary(value);
        return new CommitLateCopies
        {
            Heads = CommitJobBool(late, "heads"),
            Backup = CommitJobBool(late, "backup"),
            Csv = CommitJobBool(late, "csv"),
            Journal = CommitJobText(late, "journal"),
            BackupUtc = CommitJobText(late, "backupUtc"),
            Problem = CommitJobText(late, "problem"),
            Told = CommitJobBool(late, "told"),
        };
    }

    private static void ValidateLateCopies(CommitLateCopies late)
    {
        if (late == null)
            return;
        string name = late.Journal;
        if (
            name.Length > 0
            && (
                name.Length > 100
                || Path.GetFileName(name) != name
                || !name.StartsWith("transaction-", StringComparison.Ordinal)
                || !name.EndsWith(".json", StringComparison.Ordinal)
            )
        )
            throw new InvalidDataException("The journal the job names is invalid.");
        RequireCommitJobTime(late.BackupUtc, "backup time", false);
        if (!new[] { "", "failed", "lost", "stopped" }.Contains(late.Problem))
            throw new InvalidDataException("The state of the job's late copies is not recognized.");
    }

    // What PublishWorkspace calls for a background Commit once the records are written: NoteLateCopies for its job.
    private delegate void LateCopiesNote(Dictionary<string, object> database, string csv, bool heads, bool backup);

    private bool IsLateJournal(string path)
    {
        LateStage stage = lateStage;
        return stage != null
            && String.Equals(Path.GetFileName(path), stage.Journal, StringComparison.OrdinalIgnoreCase);
    }

    private bool LateCopiesRun(string systemId)
    {
        LateStage stage = lateStage;
        return stage != null && String.Equals(stage.SystemId, systemId, StringComparison.Ordinal);
    }

    // SaveManifest for a job, under RootLock, in place of the heads: they come later, and the journal stays.
    private void LeaveHeadsForLater(string journal, CatalogRecoveryHead previous, HashSet<string> sections)
    {
        lateStage = new LateStage
        {
            Journal = Path.GetFileName(journal),
            Previous = previous,
            Sections = sections,
            Wrote = true,
        };
    }

    // Step 2. database and csv are the request as published. The note only grows: a run after a stop finds its records
    // committed or unchanged, which says nothing of the copies the run before still had to do.
    private void NoteLateCopies(CommitJob job, Dictionary<string, object> database, string csv, bool heads, bool backup)
    {
        CommitLateCopies late = job.LateCopies ?? new CommitLateCopies();
        if (heads)
        {
            late.Heads = true;
            late.Journal = lateStage.Journal;
        }
        late.Backup |= backup;
        late.Csv = true;
        job.Envelope = Encoding.UTF8.GetBytes(
            json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", csv } })
        );
        job.RequestedStateHash = StateHash(database);
        job.LateCopies = late;
        SaveCommitJob(job);
        FailAfter("after-records-noted");
    }

    // The backup and the CSV of a job that could not write them. They are for the records the job committed.
    private void QueueLateBackup(CommitJob job)
    {
        Dictionary<string, object> request = LateRequest(job);
        lock (backupGate)
        {
            QueueBackup(job.SystemId, ObjectDictionary(request["database"]), LateCsv(request));
            pendingBackups[job.SystemId].RecordsSha256 = job.S3Result.FinalManifestSha256;
        }
    }

    // created is null when a run before this one made the backup and stopped before the job file said so.
    private string LateBackupTime(string root, string created)
    {
        if (created != null)
            return created;
        try
        {
            created = LatestCreated(SupportDirectory(root, "backup")) ?? "";
            RequireCommitJobTime(created, "backup time", false);
            return created;
        }
        catch (Exception)
        {
            return "";
        }
    }

    private void DropWaitingBackup(string systemId)
    {
        lock (backupGate)
            pendingBackups.Remove(systemId);
    }

    // The queue leaves a system alone until its start-up checks have passed. A job that goes on after a restart writes
    // its copies before anyone opens the system, so what it queued is tried too, unless the checks found a problem.
    private bool QueueMayWrite(PendingBackupState pending)
    {
        if (StartChecksAllowWrites(pending.SystemId))
            return true;
        if (pending.RecordsSha256 == null)
            return false;
        try
        {
            StartChecksRun run = StartChecksRunFor(LocalWorkspaceKeyRoot(pending.SystemId));
            lock (startChecksGate)
                return run.Failure == null;
        }
        catch
        {
            return false;
        }
    }

    // Call under RootLock. False when a restore or a newer backup took this entry out while the queue waited for the
    // lock, and when the system folder has other records than those the job committed: the entry is then dropped, for it
    // would become the newest backup with older records.
    private bool BackupStillWanted(PendingBackupState pending)
    {
        lock (backupGate)
        {
            PendingBackupState current;
            if (!pendingBackups.TryGetValue(pending.SystemId, out current) || !Object.ReferenceEquals(current, pending))
                return false;
        }
        if (
            pending.RecordsSha256 == null
            || String.Equals(
                Sha256Bytes(ReadAllBytesWithRetry(SystemFile(Root(pending.SystemId), ManifestFilename), ManifestLimit)),
                pending.RecordsSha256,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return true;
        DropWaitingBackup(pending.SystemId);
        return false;
    }

    // EndCommitJob: the message of a job that ends for good. When its records are in the system folder and the backup or
    // the CSV is not, one audit line says so, and the message too. The message of a failed job ends with what to do next
    // (CommitRecordsCheckEndsJob), so it stays as it is, and its line waits on this computer for the next Commit: the
    // check may have found the audit log damaged, and an entry added to it would be missing from the log once repaired.
    private string TellLateStop(CommitJob job, string phase, string message)
    {
        CommitLateCopies late = job.LateCopies;
        if (late == null ? !RecordsWrittenWithoutNote(job) : !late.Backup && !late.Csv)
            return message;
        job.LateCopies = late = late ?? new CommitLateCopies();
        late.Heads = late.Backup = late.Csv = false;
        late.Problem = "stopped";
        DropWaitingBackup(job.SystemId);
        if (!late.Told)
            TellLateProblem(job, phase == "failed");
        late.Told = true;
        return phase == "failed"
            ? message
            : message + " The records were committed, but not all of the backup and the daily CSV were written.";
    }

    // A stop between the records file and the note. The records of before are known by their hash, so that a job that
    // had nothing to change is not taken for one that wrote. Records saved by someone else since cannot be told apart
    // from a job that never wrote its own: then nothing is said.
    private bool RecordsWrittenWithoutNote(CommitJob job)
    {
        if (!job.PublishStarted || job.ManifestCommitted)
            return false;
        try
        {
            string hash = TryFileHash(SystemFile(Root(job.SystemId), ManifestFilename));
            return hash != null
                && !String.Equals(hash, job.BaseSharedSha256, StringComparison.OrdinalIgnoreCase)
                && CommitJobRecordsMayBeCommitted(job, false);
        }
        catch
        {
            return false;
        }
    }

    // A completed job: its texts are not needed any more. When this run wrote or found its line, what came after it is
    // kept for the next line. A run that paused after the line keeps its part, and the next run adds to it. A job that
    // wrote no line leaves the times of the one before as they are.
    private void KeepCommitEnding(CommitJobRunResult result, CommitTimes times)
    {
        CommitJob job = result.Job;
        bool completed = result.Outcome == CommitJobRunOutcome.Completed;
        if (job == null || !completed && !(result.Outcome == CommitJobRunOutcome.Paused && job.AuditRecorded))
            return;
        lock (commitEndings)
        {
            if (completed)
                commitTexts.Remove(job.JobId);
            CommitEnding ending;
            bool begun = commitEndings.TryGetValue(job.SystemId, out ending) && ending.JobId == job.JobId;
            if (!begun && !times.Reached("endAudit"))
                return;
            long[] ticks = times.Ending();
            commitEndings[job.SystemId] = new CommitEnding
            {
                JobId = job.JobId,
                Ticks = begun ? ticks.Zip(ending.Ticks, (now, before) => now + before).ToArray() : ticks,
            };
        }
    }
}
