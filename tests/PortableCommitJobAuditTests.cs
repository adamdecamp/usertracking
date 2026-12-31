using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Background Commit, BG-4: the job's COMMIT audit line (S4, PortableCommitJobAudit.cs). Exactly one line for each
// job, with the counts from the stored publication result, whatever point a run stops at, and the audit chain verifies
// after every step. All names and addresses are synthetic.
internal static partial class PortableStorageTests
{
    private const string CommitAuditEvidenceText =
        "published 2 verified evidence files; moved 2 local copies to the organization Complete folder; published 0"
        + " reports and 0 error-report files; 0 publication warnings";

    // The job's COMMIT lines in the audit log, read as the Audit Log viewer reads them.
    private static string[] CommitJobAuditLines(PortableStorage storage, string systemId, string jobId)
    {
        var log = (Dictionary<string, object>)Json.DeserializeObject(storage.ReadAuditLogs(systemId));
        return ((object[])log["recent"])
            .Select(entry => (string)((Dictionary<string, object>)entry)["action"])
            .Where(action => action.StartsWith("COMMIT LOCAL WORKSPACE: ", StringComparison.Ordinal))
            .Where(action => action.Contains("job " + jobId))
            .ToArray();
    }

    private static void AssertCommitAuditChain(PortableStorage storage, string systemId, string step)
    {
        var verified = (Dictionary<string, object>)Json.DeserializeObject(storage.VerifyAuditLogs(systemId));
        Assert(Equals(verified["healthy"], true), "The audit chain verifies " + step + ".");
    }

    private static PortableStorage.CommitJobRunResult RunCommitJobWith(
        PortableStorage storage,
        string systemId,
        int minutes
    )
    {
        return storage.RunCommitJobOnce(systemId, CommitJobOptions(CommitJobClock.AddMinutes(minutes)));
    }

    // The line's wording, and which lines name a job.
    private static void RunCommitJobAuditLineFormat()
    {
        var job = new PortableStorage.CommitJob
        {
            JobId = "0123456789abcdef0123456789abcdef",
            S3Result = new PortableStorage.CommitJobS3Result
            {
                PublishedFiles = 3,
                CompletedFiles = 2,
                PublishedReports = 1,
                PublishedErrorReports = 4,
                WarningCount = 5,
                Warnings = new[] { "first warning", "second warning", "third warning", "fourth warning" },
            },
        };
        string line = PortableStorage.CommitJobAuditLine(job);
        Assert(
            line
                == "COMMIT LOCAL WORKSPACE: published 3 verified evidence files; moved 2 local copies to the organization"
                    + " Complete folder; published 1 reports and 4 error-report files; 5 publication warnings; job "
                    + job.JobId
                    + "; first warning | second warning | third warning",
            "The job's COMMIT line is the page's line from the stored counts, with the job id before the details. "
                + line
        );
        job.S3Result.EvidenceFastPath = true;
        job.S3Result.Warnings = new string[0];
        job.S3Result.WarningCount = 0;
        line = PortableStorage.CommitJobAuditLine(job);
        Assert(
            line
                == "COMMIT LOCAL WORKSPACE: database-only change; no evidence processing required; published 1 reports"
                    + " and 4 error-report files; 0 publication warnings; job "
                    + job.JobId,
            "A records-only Commit is worded as the page words it. " + line
        );
        job.S3Result.NoChanges = true;
        Assert(PortableStorage.CommitJobAuditLine(job) == null, "A job that published nothing writes no line.");
        job.S3Result.Resumed = true;
        line = PortableStorage.CommitJobAuditLine(job);
        Assert(
            line.Contains("counts are unknown") && line.EndsWith("; job " + job.JobId) && !line.Contains(" 0 "),
            "No changes after an interrupted publish is recorded with unknown counts, never zeros. " + line
        );
        Assert(
            PortableStorage.IsCommitJobAuditLineFor("COMMIT LOCAL WORKSPACE: x; job abc", "abc")
                && PortableStorage.IsCommitJobAuditLineFor("COMMIT LOCAL WORKSPACE: x; job abc; detail", "abc")
                && !PortableStorage.IsCommitJobAuditLineFor("COMMIT LOCAL WORKSPACE: x; job abcd", "abc")
                && !PortableStorage.IsCommitJobAuditLineFor("COMMIT LOCAL WORKSPACE: x; job abcd; detail", "abc")
                && !PortableStorage.IsCommitJobAuditLineFor("SYNC: x; job abc", "abc"),
            "Only a COMMIT line naming exactly this job counts as the job's line."
        );
    }

    // AppendAuditBatchIfAbsent on its own: the second append is skipped, another job's line or a later line from
    // another session does not hide this job's line, and the chain verifies.
    private static void RunCommitJobAuditIfAbsent(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-audit-if-absent", out storage);
        string systemId = fixture.SystemId,
            job = "11112222333344445555666677778888",
            other = "1111222233334444555566667777888";
        string[] from = { DateTime.UtcNow.ToString("o") };
        using (storage)
        using (var reader = new PortableStorage("DOMAIN\\reader", Path.Combine(parent, systemId + "-r", "m.json")))
        {
            reader.MapReadOnly(systemId, fixture.Shared);
            string line = "COMMIT LOCAL WORKSPACE: y; job " + job + "; a warning";
            Assert(storage.AppendAuditBatchIfAbsent(job, systemId, from, line), "The job's line is appended.");
            Assert(
                storage.AppendAuditBatchIfAbsent(other, systemId, from, "COMMIT LOCAL WORKSPACE: x; job " + other),
                "A job whose id begins another job's id does not take that job's line for its own."
            );
            reader.AppendAudit(systemId, "READ-ONLY SESSION END: operator logoff");
            Assert(
                !storage.AppendAuditBatchIfAbsent(job, systemId, from, line)
                    && !reader.AppendAuditBatchIfAbsent(job, systemId, from, line),
                "The job's line is found under the audit lock after another session appended, from either session."
            );
            Assert(CommitJobAuditLines(storage, systemId, job).Length == 1, "The job has one line.");
            AssertCommitAuditChain(storage, systemId, "after the skipped appends");
            bool refused = false;
            try
            {
                storage.AppendAuditBatchIfAbsent(job, systemId, from, "COMMIT LOCAL WORKSPACE: no id");
            }
            catch (InvalidDataException)
            {
                refused = true;
            }
            Assert(refused, "A line that does not name the job is refused.");
        }
    }

    // A crash inside the publish after the records file was written (SaveSharedSystemState), then a resume from a
    // restarted launcher: the re-run takes the manifestAlreadyCommitted path and the job writes one line.
    private static void RunCommitJobAuditAfterManifestCrash(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-audit-manifest", out storage);
        PortableStorage.CommitJob job;
        using (storage)
        {
            job = StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
            PortableStorage.CommitJobRunResult paused;
            try
            {
                paused = RunCommitJobWith(storage, fixture.SystemId, 0);
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && !paused.Job.ManifestCommitted
                    && ReadOnlySeesCommit(fixture)
                    && CommitJobAuditLines(storage, fixture.SystemId, job.JobId).Length == 0,
                "The crash after the records file leaves the job paused with no COMMIT line. " + paused.Message
            );
            AssertCommitAuditChain(storage, fixture.SystemId, "after the crash");
        }
        using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            restarted.Map(fixture.SystemId, fixture.Shared);
            PortableStorage.CommitJobRunResult done = RunCommitJobWith(restarted, fixture.SystemId, 1);
            string[] lines = CommitJobAuditLines(restarted, fixture.SystemId, job.JobId);
            Assert(
                done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && lines.Length == 1
                    && WithoutCommitTimes(lines[0], true)
                        == "COMMIT LOCAL WORKSPACE: " + CommitAuditEvidenceText + "; job " + job.JobId,
                "The resume writes exactly one COMMIT line with the job's counts. "
                    + done.Message
                    + " "
                    + String.Join(" / ", lines)
            );
            AssertCommitAuditChain(restarted, fixture.SystemId, "after the resume");
        }
    }

    // Stops before the append, after the append and before the job file deletion, with another session appending in
    // between: one line throughout, its counts from the stored result even though a publish now answers noChanges.
    private static void RunCommitJobAuditCrashPoints(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-audit-crash", out storage);
        string readerCache = Path.Combine(parent, fixture.SystemId + "-audit-reader", "m.json");
        using (storage)
        using (var reader = new PortableStorage("DOMAIN\\reader", readerCache))
        {
            reader.MapReadOnly(fixture.SystemId, fixture.Shared);
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            Func<string[]> lines = () => CommitJobAuditLines(storage, fixture.SystemId, job.JobId);
            int beforeFails = 1,
                afterFails = 1,
                finishFails = 1;
            PortableStorage.BeforeCommitJobAuditForTests = id =>
            {
                if (beforeFails-- > 0)
                    throw new IOException("Injected stop before the audit append.");
            };
            PortableStorage.AfterCommitJobAuditForTests = id =>
            {
                if (afterFails-- > 0)
                    throw new IOException("Injected stop after the audit append.");
            };
            PortableStorage.BeforeCommitJobFinishForTests = id =>
            {
                if (finishFails-- > 0)
                    throw new IOException("Injected stop before the job file is deleted.");
            };
            try
            {
                PortableStorage.CommitJobRunResult first = RunCommitJobWith(storage, fixture.SystemId, 0);
                PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
                Assert(
                    first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && saved.ManifestCommitted
                        && !saved.AuditRecorded
                        && saved.S3Result.PublishedFiles == 2
                        && saved.S3Result.CompletedFiles == 2
                        && lines().Length == 0,
                    "A stop before the append keeps the stored result and writes no line. " + first.Message
                );
                AssertCommitAuditChain(storage, fixture.SystemId, "after the stop before the append");
                string again = storage.PublishWorkspace(fixture.SystemId, job.Envelope);
                var answer = (Dictionary<string, object>)Json.DeserializeObject(again);
                Assert(
                    Equals(answer["noChanges"], true) && Convert.ToInt32(answer["publishedFiles"]) == 0,
                    "A publish of the same request now answers noChanges with 0 files. " + again
                );
                reader.AppendAudit(fixture.SystemId, "READ-ONLY SESSION START: synthetic reader");
                PortableStorage.CommitJobRunResult second = RunCommitJobWith(storage, fixture.SystemId, 1);
                Assert(
                    second.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && !storage.LoadCommitJob(fixture.SystemId).Job.AuditRecorded
                        && lines().Length == 1,
                    "A stop after the append leaves one line, not yet recorded in the job. " + second.Message
                );
                AssertCommitAuditChain(storage, fixture.SystemId, "after the stop after the append");
                reader.AppendAudit(fixture.SystemId, "READ-ONLY SESSION END: synthetic reader");
                PortableStorage.CommitJobRunResult third = RunCommitJobWith(storage, fixture.SystemId, 2);
                PortableStorage.CommitJob recorded = storage.LoadCommitJob(fixture.SystemId).Job;
                Assert(
                    third.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && recorded.AuditRecorded
                        && recorded.Phase == "paused"
                        && lines().Length == 1,
                    "The resume after another session's append finds the line and does not add a second. "
                        + third.Message
                );
                AssertCommitAuditChain(storage, fixture.SystemId, "after the stop before the job file deletion");
                PortableStorage.CommitJobRunResult done = RunCommitJobWith(storage, fixture.SystemId, 3);
                string[] final = lines();
                Assert(
                    done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None
                        && final.Length == 1
                        && WithoutCommitTimes(final[0], true)
                            == "COMMIT LOCAL WORKSPACE: " + CommitAuditEvidenceText + "; job " + job.JobId,
                    "The job completes with one line whose counts are the stored ones. " + String.Join(" / ", final)
                );
                AssertCommitAuditChain(storage, fixture.SystemId, "after the job completed");
            }
            finally
            {
                PortableStorage.BeforeCommitJobAuditForTests = null;
                PortableStorage.AfterCommitJobAuditForTests = null;
                PortableStorage.BeforeCommitJobFinishForTests = null;
            }
        }
    }

    // A job whose first publish answers noChanges writes no line, as the page does not; the same answer after an
    // earlier run had started the publish (and stopped before saving its result) writes the unknown-counts line.
    private static void RunCommitJobAuditNoChanges(string parent)
    {
        foreach (bool interrupted in new[] { false, true })
        {
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(
                parent,
                "commit-job-audit-unchanged-" + (interrupted ? "resumed" : "first"),
                out storage
            );
            using (storage)
            {
                storage.PublishWorkspace(fixture.SystemId, fixture.Request);
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                if (interrupted)
                {
                    job = storage.LoadCommitJob(fixture.SystemId).Job;
                    job.PublishStarted = true;
                    job.Phase = "publish";
                    storage.SaveCommitJob(job);
                }
                PortableStorage.CommitJobRunResult done = RunCommitJobWith(storage, fixture.SystemId, 0);
                string[] lines = CommitJobAuditLines(storage, fixture.SystemId, job.JobId);
                Assert(
                    done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && done.Job.S3Result.NoChanges
                        && done.Job.S3Result.Resumed == interrupted
                        && lines.Length == (interrupted ? 1 : 0)
                        && (!interrupted || lines[0].Contains("counts are unknown")),
                    (interrupted ? "An interrupted publish" : "A first publish")
                        + " that answers noChanges is audited accordingly. "
                        + done.Message
                        + " "
                        + String.Join(" / ", lines)
                );
                AssertCommitAuditChain(storage, fixture.SystemId, "after the noChanges job");
            }
        }
    }

    // Which daily audit files the check reads, across UTC day boundaries: from the day before the earliest of the
    // job's start, its earliest S4 run and now, so a job started on an earlier day finds its line in a later day's file,
    // and a start time ahead of the clock (a clock set back since) does not skip the file the append named.
    private static void RunCommitJobAuditDays(string parent)
    {
        var now = new DateTime(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc);
        Func<string[], string> first = from => PortableStorage.CommitJobAuditFirstFile(now, from);
        Assert(
            first(new[] { "2026-03-02T00:00:01.0000000Z" }) == "audit-2026-03-01.jsonl"
                && first(new[] { "2026-03-01T23:59:59.9999999Z" }) == "audit-2026-02-28.jsonl"
                && first(new[] { "2026-03-02T01:00:00+02:00" }) == "audit-2026-02-28.jsonl"
                && first(new[] { "2026-03-09T00:00:00Z" }) == "audit-2026-03-04.jsonl"
                && first(new[] { "2026-03-09T00:00:00Z", "2026-03-03T23:59:59Z" }) == "audit-2026-03-02.jsonl"
                && first(new[] { "2026-03-04T00:00:00Z", "", null }) == "audit-2026-03-03.jsonl",
            "The first file read is the UTC day before the earliest of the times given and now."
        );
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-audit-days", out storage);
        using (storage)
        {
            int index = 0;
            foreach (int days in new[] { -1, -2, 3 })
            {
                string job = "2222333344445555666677778888999" + (index++).ToString(),
                    line = "COMMIT LOCAL WORKSPACE: z; job " + job;
                string[] from = { DateTime.UtcNow.AddDays(days).ToString("o") };
                Assert(
                    storage.AppendAuditBatchIfAbsent(job, fixture.SystemId, from, line)
                        && !storage.AppendAuditBatchIfAbsent(job, fixture.SystemId, from, line)
                        && CommitJobAuditLines(storage, fixture.SystemId, job).Length == 1,
                    "A job started " + days + " days from today finds its line in today's audit file."
                );
            }
            AssertCommitAuditChain(storage, fixture.SystemId, "after the appends across days");

            // A job whose start is ahead of the clock: a stop after the append, then two resumes, one line.
            PortableStorage.CommitJob started = StartCommitJob(storage, fixture);
            PortableStorage.CommitJob ahead = storage.LoadCommitJob(fixture.SystemId).Job;
            ahead.StartedUtc = DateTime.UtcNow.AddDays(3).ToString("o");
            storage.SaveCommitJob(ahead);
            int afterFails = 2;
            PortableStorage.AfterCommitJobAuditForTests = id =>
            {
                if (afterFails-- > 0)
                    throw new IOException("Injected stop after the audit append.");
            };
            try
            {
                RunCommitJobWith(storage, fixture.SystemId, 0);
                string recordedFrom = storage.LoadCommitJob(fixture.SystemId).Job.AuditFromUtc;
                Assert(
                    !String.IsNullOrEmpty(recordedFrom)
                        && DateTime.Parse(recordedFrom).ToUniversalTime() <= DateTime.UtcNow
                        && CommitJobAuditLines(storage, fixture.SystemId, started.JobId).Length == 1,
                    "The first S4 run saves its time before the append, and the append writes one line."
                );
                RunCommitJobWith(storage, fixture.SystemId, 1);
                Assert(
                    storage.LoadCommitJob(fixture.SystemId).Job.AuditFromUtc == recordedFrom
                        && CommitJobAuditLines(storage, fixture.SystemId, started.JobId).Length == 1,
                    "A later S4 run keeps the earliest time and finds the line written before."
                );
                PortableStorage.CommitJobRunResult done = RunCommitJobWith(storage, fixture.SystemId, 2);
                Assert(
                    done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && CommitJobAuditLines(storage, fixture.SystemId, started.JobId).Length == 1,
                    "The job completes with one COMMIT line. " + done.Message
                );
                AssertCommitAuditChain(storage, fixture.SystemId, "after the job whose start is ahead of the clock");
            }
            finally
            {
                PortableStorage.AfterCommitJobAuditForTests = null;
            }
        }
    }
}
