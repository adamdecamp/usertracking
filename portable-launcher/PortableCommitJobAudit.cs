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
// S4 does not read the lease fence: the records file already holds the job's records, so a lost lease must not leave
// that Commit out of the audit log. Appending takes no lease, as for any other audit line.
//
// The file move lines PublishWorkspace returned (PortableShareMovesRetire.cs) go in the same batch as the COMMIT line, so
// they are written exactly once with it.
internal sealed partial class PortableStorage
{
    private const string CommitAuditPrefix = "COMMIT LOCAL WORKSPACE: ";

    // Called with the system id just before S4 appends the line, and just after the append, before the job file
    // records it.
    internal static Action<string> BeforeCommitJobAuditForTests { get; set; }
    internal static Action<string> AfterCommitJobAuditForTests { get; set; }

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
        string line = CommitJobAuditLine(job);
        if (line != null)
            AppendAuditBatchIfAbsent(
                job.JobId,
                job.SystemId,
                new[] { String.IsNullOrEmpty(job.StartedUtc) ? job.CreatedUtc : job.StartedUtc, job.AuditFromUtc },
                line,
                job.S3Result.MoveAuditLines ?? new string[0]
            );
        if (AfterCommitJobAuditForTests != null)
            AfterCommitJobAuditForTests(job.SystemId);
        job.AuditRecorded = true;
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
        string details = String.Join(" | ", (s3.Warnings ?? new string[0]).Take(3));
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
            + ShareMoveAuditSuffix(s3.MovesApplied, s3.MovesHealed, s3.MovesReviewed, s3.MovesOldCopies)
            + jobText
            + (details.Length > 0 ? "; " + details : "");
    }

    private static string AuditCount(int value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    // Appends action, and moreActions (the file move lines) in the same batch, unless the audit log already has this
    // job's COMMIT line. Inside the same locks AppendAuditBatch takes (RootLock, then the audit file lock) and after
    // the chain is verified, it reads the daily audit files on disk from CommitJobAuditFirstFile on, so a line another
    // session appended meanwhile (a Read-Only operator on another computer, say) is read too and cannot hide the job's
    // line. fromUtc holds the job's start and the earliest time a run reached S4 (empty ones are skipped). True when it
    // appended.
    internal bool AppendAuditBatchIfAbsent(
        string jobId,
        string systemId,
        string[] fromUtc,
        string action,
        params string[] moreActions
    )
    {
        if (String.IsNullOrEmpty(jobId) || !jobId.All(IsCommitJobIdCharacter))
            throw new InvalidDataException("The job identifier is invalid.");
        if (!IsCommitJobAuditLineFor(CleanLine(action, 500), jobId))
            throw new InvalidDataException("The audit line does not name the job.");
        string first = CommitJobAuditFirstFile(DateTime.UtcNow, fromUtc);
        return AppendAuditBatch(
            systemId,
            new[] { action }.Concat(moreActions ?? new string[0]).ToArray(),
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
        if (!Directory.Exists(directory))
            return false;
        foreach (string path in ListAuditFiles(directory))
        {
            if (String.CompareOrdinal(Path.GetFileName(path), first) < 0)
                continue;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), true, 4096))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                    if (line.IndexOf(jobId, StringComparison.Ordinal) >= 0 && IsCommitJobAuditEntry(line, jobId))
                        return true;
            }
        }
        return false;
    }

    // An entry whose action is this job's COMMIT line and whose entry hash matches its fields. The chain itself was
    // verified just before, under the same lock.
    private bool IsCommitJobAuditEntry(string line, string jobId)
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
        if (!IsCommitJobAuditLineFor(action, jobId))
            return false;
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
            throw new InvalidDataException("An audit entry naming the background Commit failed its integrity check.");
        return true;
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

    // S3 keeps the file move counts and lines from PublishWorkspace's result for S4 (bounded like the warnings).
    private static void RecordShareMovesForAudit(CommitJobS3Result s3, Dictionary<string, object> result)
    {
        if (!result.ContainsKey("moves") || result["moves"] == null)
            return;
        Dictionary<string, object> moves = ObjectDictionary(result["moves"]);
        s3.MovesApplied = CommitJobCount(moves, "applied");
        s3.MovesHealed = CommitJobCount(moves, "healed");
        s3.MovesReviewed = CommitJobCount(moves, "reviewed");
        s3.MovesOldCopies = CommitJobCount(moves, "oldCopies");
        s3.MoveAuditLines = ObjectArray(moves.ContainsKey("auditLines") ? moves["auditLines"] : null)
            .Select(line => CleanLine(Convert.ToString(line, CultureInfo.InvariantCulture), 500))
            .Take(CommitJobWarningLimit)
            .ToArray();
    }

    private static bool CommitJobFlag(Dictionary<string, object> result, string key)
    {
        object value;
        return result.TryGetValue(key, out value) && value is bool && (bool)value;
    }
}
