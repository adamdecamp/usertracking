using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// Background Commit, BG-4: S4, the job's COMMIT audit line. The worker (PortableCommitJobWorker.cs) runs it after S3
// saved the publication result with ManifestCommitted, and before S5. The line is worded as the page's foreground
// COMMIT line, with "job <id>" added, and its counts always come from the stored result: a re-run after the local
// finalize gets PublishWorkspace's noChanges answer with 0 files, and a re-run between the records file and the local
// finalize takes its manifestAlreadyCommitted path, so neither may decide the counts.
//
// AppendAuditBatchIfAbsent looks for the job's line inside the locks every append takes (RootLock, then the audit
// file lock), so a run stopped after the append but before the job file recorded it never writes a second line.
//
// The file move lines that wait in the local copy (PortableShareMovesAudit.cs) follow the COMMIT line, each written
// once; the step ends only when they are in the log too.
//
// S4 does not read the lease fence: the records file already holds the job's records, so a lost lease must not leave
// that Commit out of the audit log. Appending takes no lease, as for any other audit line.
internal sealed partial class PortableStorage
{
    private const string CommitAuditPrefix = "COMMIT LOCAL WORKSPACE: ";

    // Called with the system id just before S4 appends the line, and just after the append, before the job file
    // records it.
    internal static Action<string> BeforeCommitJobAuditForTests { get; set; }
    internal static Action<string> AfterCommitJobAuditForTests { get; set; }

    // One pass over the system's job (RunCommitJobPass, PortableCommitJobWorker.cs), timed.
    internal CommitJobRunResult RunCommitJobOnce(string systemId, CommitJobWorkerOptions options)
    {
        options = options ?? new CommitJobWorkerOptions();
        string root;
        lock (mapGate)
            roots.TryGetValue(systemId ?? "", out root);
        if (root == null)
            return RunCommitJobPass(systemId, options);
        var times = new CommitTimes(root, true, options.RequestStart) { LaterRun = options.LaterRun };
        commitTimes = times;
        try
        {
            CommitJobRunResult result = RunCommitJobPass(systemId, options);
            times.Enter("ended");
            if (result.Outcome == CommitJobRunOutcome.Completed)
                KeepCommitEnding(result.Job, times);
            return result;
        }
        finally
        {
            commitTimes = null;
        }
    }

    // S4. The job file records the step as done only after the line is in the audit log (or the job needed none), so a
    // stop anywhere in it repeats only this step, and AppendAuditBatchIfAbsent keeps it to one line.
    private void AuditCommitJob(CommitJob job)
    {
        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        bool earlier =
            String.IsNullOrEmpty(job.AuditFromUtc) || CommitJobAuditTime(now) < CommitJobAuditTime(job.AuditFromUtc);
        if (job.Phase != "audit" || earlier)
        {
            job.Phase = "audit";
            if (earlier)
                job.AuditFromUtc = now;
            SaveCommitJob(job);
        }
        if (BeforeCommitJobAuditForTests != null)
            BeforeCommitJobAuditForTests(job.SystemId);
        string line = WithCommitTimes(CommitJobAuditLine(job), job);
        if (line != null)
            AppendAuditBatchIfAbsent(
                job.JobId,
                job.SystemId,
                new[] { String.IsNullOrEmpty(job.StartedUtc) ? job.CreatedUtc : job.StartedUtc, job.AuditFromUtc },
                line
            );
        AppendWaitingShareMoveAudit(job.SystemId);
        if (AfterCommitJobAuditForTests != null)
            AfterCommitJobAuditForTests(job.SystemId);
        job.AuditRecorded = true;
        // The late copies and the finish step begin with nothing more to save.
        job.Phase = "marker-clear-pending";
        job.Attempt = 0;
        job.NextRetryUtc = "";
        job.LastError = "";
        SaveCommitJob(job);
    }

    // The page's foreground line (app/page.tsx, commitSession) from the stored result, with "; job <id>" before the
    // warning details, so the 500-character cut an audit line gets never removes the job id. Null when the job
    // published nothing, which the page does not audit either. A noChanges answer after an earlier run of the job had
    // already started the publish is different: that run may have committed the records and stopped before it saved
    // its result, so the line says the counts are unknown rather than give zeros.
    internal static string CommitJobAuditLine(CommitJob job)
    {
        CommitJobS3Result s3 = job.S3Result;
        if (s3 == null || s3.NoChanges && !s3.Resumed)
            return null;
        string jobText = "; job " + job.JobId;
        if (s3.NoChanges)
            return CommitAuditPrefix
                + "the background Commit resumed and found no changes left to publish; an earlier attempt that stopped"
                + " before it saved its result may have committed them, so its evidence and report counts are unknown"
                + jobText;
        string details = WithoutPathLengthFile(String.Join(" | ", (s3.Warnings ?? new string[0]).Take(3)));
        return CommitAuditPrefix
            + (
                s3.EvidenceFastPath
                    ? "database-only change; no evidence processing required"
                    : "published "
                        + AuditCount(s3.PublishedFiles)
                        + " verified evidence files; moved "
                        + AuditCount(s3.CompletedFiles)
                        + " local copies to the organization Complete folder"
            )
            + "; published "
            + AuditCount(s3.PublishedReports)
            + " reports and "
            + AuditCount(s3.PublishedErrorReports)
            + " error-report files; "
            + AuditCount(s3.WarningCount)
            + " publication warnings"
            + jobText
            + (details.Length > 0 ? "; " + details : "");
    }

    private static string AuditCount(int value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    // Appends action unless the audit log already has this job's COMMIT line. Inside the same locks AppendAuditBatch
    // takes (RootLock, then the audit file lock) and after the chain is verified, it reads the daily audit files on
    // disk from CommitJobAuditFirstFile on, so a line another session appended meanwhile (a Read-Only operator on
    // another computer, say) is read too and cannot hide the job's line. fromUtc holds the job's start and the earliest
    // time a run reached S4 (empty ones are skipped). True when it appended.
    internal bool AppendAuditBatchIfAbsent(string jobId, string systemId, string[] fromUtc, string action)
    {
        if (String.IsNullOrEmpty(jobId) || !jobId.All(IsCommitJobIdCharacter))
            throw new InvalidDataException("The job identifier is invalid.");
        if (!IsCommitJobAuditLineFor(CleanLine(action, 500), jobId))
            throw new InvalidDataException("The audit line does not name the job.");
        string first = CommitJobAuditFirstFile(DateTime.UtcNow, fromUtc);
        return AppendAuditBatch(
            systemId,
            new[] { action },
            directory => CommitJobAuditLinePresent(directory, jobId, first)
        );
    }

    // The first daily audit file that can hold the job's line. AppendAuditBatch names a file from the clock at the
    // append (or later, after the last entry's time), so the line is in a file dated no earlier than the earliest of
    // the job's start, the earliest S4 run (saved before its append) and now; the day before that allows for a clock
    // set back by up to a day between saving that time and appending.
    internal static string CommitJobAuditFirstFile(DateTime utcNow, string[] fromUtc)
    {
        DateTime earliest = utcNow.ToUniversalTime();
        foreach (string value in fromUtc ?? new string[0])
            if (!String.IsNullOrEmpty(value) && CommitJobAuditTime(value) < earliest)
                earliest = CommitJobAuditTime(value);
        return "audit-" + earliest.Date.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl";
    }

    private static DateTime CommitJobAuditTime(string value)
    {
        return DateTime.Parse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
        );
    }

    private bool CommitJobAuditLinePresent(string directory, string jobId, string first)
    {
        return AuditActionsFrom(directory, first, jobId, action => IsCommitJobAuditLineFor(action, jobId)).Any();
    }

    // The actions that wanted accepts, in the daily audit files on disk from first on. Only lines that contain text are
    // parsed. The caller holds the audit file lock.
    private IEnumerable<string> AuditActionsFrom(string directory, string first, string text, Func<string, bool> wanted)
    {
        if (!Directory.Exists(directory))
            yield break;
        foreach (string path in ListAuditFiles(directory))
        {
            if (String.CompareOrdinal(Path.GetFileName(path), first) < 0)
                continue;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), true, 4096))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string action =
                        line.IndexOf(text, StringComparison.Ordinal) >= 0 ? VerifiedAuditAction(line, wanted) : null;
                    if (action != null)
                        yield return action;
                }
            }
        }
    }

    // The entry's action when wanted accepts it and the entry hash matches its fields; null when it is another action.
    // The chain itself is verified by the append, under RootLock and the audit file lock.
    private string VerifiedAuditAction(string line, Func<string, bool> wanted)
    {
        Dictionary<string, object> entry;
        try
        {
            entry = ObjectDictionary(json.DeserializeObject(line));
        }
        catch (Exception)
        {
            throw new InvalidDataException("An audit entry is not valid JSON.");
        }
        string action = Convert.ToString(
            entry.ContainsKey("action") ? entry["action"] : null,
            CultureInfo.InvariantCulture
        );
        if (!wanted(action ?? ""))
            return null;
        string entryHash = Convert.ToString(entry["entryHash"], CultureInfo.InvariantCulture);
        string expected = AuditEntryHash(
            Convert.ToInt32(entry["version"], CultureInfo.InvariantCulture),
            Convert.ToInt64(entry["sequence"], CultureInfo.InvariantCulture),
            Convert.ToString(entry["timestampUtc"], CultureInfo.InvariantCulture),
            Convert.ToString(entry["actor"], CultureInfo.InvariantCulture),
            action,
            Convert.ToString(entry["previousHash"], CultureInfo.InvariantCulture)
        );
        if (!String.Equals(entryHash, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An audit entry of a Commit failed its integrity check.");
        return action;
    }

    // A COMMIT line that names the job: "; job <id>" at the end or followed by "; " and the warning details.
    internal static bool IsCommitJobAuditLineFor(string action, string jobId)
    {
        if (action == null || !action.StartsWith(CommitAuditPrefix, StringComparison.Ordinal))
            return false;
        string marker = "; job " + jobId;
        return action.EndsWith(marker, StringComparison.Ordinal)
            || action.IndexOf(marker + "; ", StringComparison.Ordinal) >= 0;
    }

    private static int CommitJobCount(Dictionary<string, object> result, string key)
    {
        object value;
        return result.TryGetValue(key, out value) && value != null
            ? Convert.ToInt32(value, CultureInfo.InvariantCulture)
            : 0;
    }

    private static bool CommitJobFlag(Dictionary<string, object> result, string key)
    {
        object value;
        return result.TryGetValue(key, out value) && value is bool && (bool)value;
    }
}
