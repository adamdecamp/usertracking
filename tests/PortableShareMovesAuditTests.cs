using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The audit lines of Commit's file moves: the launcher writes each one to the shared audit log itself, for every caller
// of PublishWorkspace and for the background job, forgets it only once it is there, and never writes it twice. The
// fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveAuditLines(string parent)
    {
        RunShareMoveAuditEveryCaller(parent);
        RunShareMoveAuditFailedAppend(parent);
        RunShareMoveAuditRetry(parent);
        RunShareMoveAuditDamaged(parent);
        RunShareMoveAuditNoticeFails(parent);
        RunShareMoveJobResumedCounts(parent);
        RunShareMoveJobLinesOnce(parent);
    }

    // Every action in the shared audit log, oldest first.
    private static string[] AuditActions(MoveFixture fixture)
    {
        string directory = Path.Combine(fixture.Shared, "System", "Audit Logs");
        return Directory.Exists(directory)
            ? Directory
                .GetFiles(directory, "audit-*.jsonl")
                .OrderBy(path => path, StringComparer.Ordinal)
                .SelectMany(path => File.ReadAllLines(path))
                .Where(line => line.Length > 0)
                .Select(line => (string)Decode(line)["action"])
                .ToArray()
            : new string[0];
    }

    // The same count while another thread may be writing to the log: the read does not stand in the way of the write,
    // and a last line that is not finished yet does not count.
    private static int LoggedSoFar(MoveFixture fixture, string start)
    {
        string directory = Path.Combine(fixture.Shared, "System", "Audit Logs");
        int count = 0;
        foreach (string path in Directory.GetFiles(directory, "audit-*.jsonl"))
            using (
                var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                )
            )
            using (var reader = new StreamReader(stream))
            {
                string text = reader.ReadToEnd();
                count += text.Substring(0, text.LastIndexOf('\n') + 1)
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Count(line => ((string)Decode(line)["action"]).StartsWith(start, StringComparison.Ordinal));
            }
        return count;
    }

    private static int Logged(MoveFixture fixture, string start)
    {
        return AuditActions(fixture).Count(action => action.StartsWith(start, StringComparison.Ordinal));
    }

    private static string LoggedMoves(MoveFixture fixture)
    {
        return String.Join(
            " | ",
            AuditActions(fixture).Where(action => action.StartsWith("COMMIT ", StringComparison.Ordinal))
        );
    }

    private static string MoveAuditFile(MoveFixture fixture)
    {
        return (string)InvokePrivate(
            fixture.Storage,
            "ShareMoveAuditPath",
            fixture.Storage.LocalWorkspacePath(fixture.SystemId)
        );
    }

    private static void QueueArchive(MoveFixture fixture, Dictionary<string, object> artifact)
    {
        string archived = ArchivePath(fixture, artifact);
        Queue(fixture, (string)artifact["path"], archived, "archive", null);
        PointArtifact(artifact, archived);
    }

    // Log Off, the idle disconnect, shutdown, an access switch and a folder change all call PublishWorkspace and ignore
    // its moves: the launcher writes the lines, so none depends on the caller.
    private static void RunShareMoveAuditEveryCaller(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-every-caller");
        using (fixture.Storage)
        {
            Dictionary<string, object> applied = CommitDocument(fixture, "CallerApplied"),
                reviewed = CommitDocument(fixture, "CallerReviewed");
            string source = (string)reviewed["path"];
            QueueArchive(fixture, applied);
            QueueArchive(fixture, reviewed);
            using (Lock(fixture, source))
                Publish(fixture);
            Assert(
                Logged(fixture, "COMMIT FILE MOVE REVIEW: " + source) == 1
                    && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 (0 restored from the local copy)") == 1
                    && !File.Exists(MoveAuditFile(fixture)),
                "The launcher writes the lines of a foreground Commit itself: " + LoggedMoves(fixture)
            );
            Publish(fixture);
            Assert(
                AuditActions(fixture).Count(action => action.StartsWith("COMMIT FILE MOVE")) == 2,
                "A later Commit does not repeat them: " + LoggedMoves(fixture)
            );
        }
    }

    // Lines that could not be written wait for the next Commit, which writes them even when nothing else changed; lines
    // written just before a stop are not written again.
    private static void RunShareMoveAuditFailedAppend(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-append-fails");
        using (fixture.Storage)
        {
            foreach (bool written in new[] { false, true })
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, written ? "AppendStop" : "AppendFail");
                string source = (string)artifact["path"],
                    review = "COMMIT FILE MOVE REVIEW: " + source;
                QueueArchive(fixture, artifact);
                Action<string> stop = id =>
                {
                    throw new IOException("The audit log is busy.");
                };
                if (written)
                    PortableStorage.AfterShareMoveAuditAppendForTests = stop;
                else
                    PortableStorage.BeforeShareMoveAuditAppendForTests = stop;
                Dictionary<string, object> result;
                try
                {
                    using (Lock(fixture, source))
                        result = Publish(fixture);
                }
                finally
                {
                    PortableStorage.BeforeShareMoveAuditAppendForTests = null;
                    PortableStorage.AfterShareMoveAuditAppendForTests = null;
                }
                Assert(
                    Logged(fixture, review) == (written ? 1 : 0)
                        && File.Exists(MoveAuditFile(fixture))
                        && Strings(result["completionErrors"]).Any(error => error.Contains("The audit log is busy.")),
                    "A Commit whose lines were not confirmed succeeds, warns and keeps them: "
                        + String.Join(" | ", Strings(result["completionErrors"]))
                );
                PointArtifact(artifact, source);
                // The same records again, so the next Commit has nothing else to publish.
                fixture.Revision--;
                Dictionary<string, object> next = Publish(fixture);
                Assert(
                    Equals(next["noChanges"], true)
                        && Logged(fixture, review) == 1
                        && !File.Exists(MoveAuditFile(fixture)),
                    "The next Commit writes each line once, also with nothing else to publish: "
                        + next["noChanges"]
                        + " "
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    // A review line that was never written, then Try Again and a Commit that applies the move: the review did not last.
    private static void RunShareMoveAuditRetry(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-audit-retry");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "AuditRetry");
            string source = (string)artifact["path"];
            QueueArchive(fixture, artifact);
            AddLocalDocument(fixture, "AuditRetryEvidence");
            PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
            using (Lock(fixture, source))
                CommitFailure(fixture);
            PostReview(fixture, "retry", source, source);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && Logged(fixture, "COMMIT FILE MOVE REVIEW: ") == 0
                    && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == 1,
                "A move applied by Try Again is not reported as left for review: " + LoggedMoves(fixture)
            );
        }
    }

    // A damaged file of waiting lines, or one a later release wrote, never stops a Commit.
    private static void RunShareMoveAuditDamaged(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-audit-damaged");
        using (fixture.Storage)
        {
            int round = 0;
            foreach (string damage in new[] { "Truncated", "Later" })
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, damage);
                string source = (string)artifact["path"],
                    path = MoveAuditFile(fixture);
                QueueArchive(fixture, artifact);
                if (damage == "Truncated")
                    File.WriteAllText(path, "{\"version\":1,\"pro");
                else
                    InvokePrivate(
                        fixture.Storage,
                        "WriteProtectedLocalJson",
                        path,
                        "workspace-move-audit",
                        "{\"version\":99,\"entries\":[]}"
                    );
                using (Lock(fixture, source))
                    Publish(fixture);
                round++;
                Assert(
                    Logged(fixture, "COMMIT FILE MOVE REVIEW: " + source) == 1
                        && Logged(fixture, "WAITING AUDIT LINES: earlier audit lines") == round
                        && Directory.GetFiles(Path.GetDirectoryName(path), "workspace-move-audit.corrupt-*.json").Length
                            == round
                        && !File.Exists(path),
                    damage + ": the Commit sets the file aside, says so and goes on: " + LoggedMoves(fixture)
                );
                PointArtifact(artifact, source);
            }
        }
    }

    // The notice cannot be written at first: the disk is full, or another program holds the damaged file. The file stays,
    // with no copy next to it, so the next Commit still finds it, sets it aside and says so.
    private static void RunShareMoveAuditNoticeFails(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-audit-notice-fails");
        using (fixture.Storage)
        {
            string path = MoveAuditFile(fixture),
                folder = Path.GetDirectoryName(path);
            byte[] damaged = System.Text.Encoding.UTF8.GetBytes("{\"version\":1,\"pro");
            Func<string[]> aside = () => Directory.GetFiles(folder, "workspace-move-audit.corrupt-*.json");
            CommitDocument(fixture, "NoticeFails");
            File.WriteAllBytes(path, damaged);
            foreach (bool held in new[] { false, true })
            {
                string refusal;
                if (!held)
                    PortableStorage.BeforeShareMoveAuditNoticeForTests = file =>
                    {
                        throw new IOException("There is not enough space on the disk.");
                    };
                try
                {
                    using (held ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
                        refusal = RefusalMessage(() =>
                            InvokePrivate(
                                fixture.Storage,
                                "ReadShareMoveAudit",
                                fixture.Storage.LocalWorkspacePath(fixture.SystemId)
                            )
                        );
                }
                finally
                {
                    PortableStorage.BeforeShareMoveAuditNoticeForTests = null;
                }
                Assert(
                    refusal != null
                        && refusal.StartsWith("IOException: ", StringComparison.Ordinal)
                        && File.Exists(path)
                        && File.ReadAllBytes(path).SequenceEqual(damaged)
                        && aside().Length == 0,
                    "A damaged file whose notice cannot be written stays where it is: " + refusal + " " + aside().Length
                );
            }
            fixture.Revision--;
            Publish(fixture);
            Assert(
                Logged(fixture, "WAITING AUDIT LINES: earlier audit lines") == 1
                    && !File.Exists(path)
                    && aside().Length == 1
                    && File.ReadAllBytes(aside()[0]).SequenceEqual(damaged),
                "The next Commit sets it aside unchanged and says so: " + LoggedMoves(fixture)
            );
        }
    }

    private static void HandToJob(MoveFixture fixture)
    {
        PortableStorage.CommitJob job = fixture.Storage.CreateCommitJob(fixture.SystemId, MoveRequest(fixture));
        Assert(
            fixture.Storage.HandOffLeaseToCommitJob(fixture.SystemId, fixture.SystemId + "-session", job),
            "The page's lease is handed to the job."
        );
    }

    // A job that published, then stopped before it saved its result: the next run finds no changes, so the COMMIT line
    // says the counts are unknown instead of giving zeros, and the move lines are still written once.
    private static void RunShareMoveJobResumedCounts(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-job-counts");
        using (fixture.Storage)
        {
            Dictionary<string, object> applied = CommitDocument(fixture, "CountApplied"),
                reviewed = CommitDocument(fixture, "CountReviewed");
            string source = (string)reviewed["path"];
            QueueArchive(fixture, applied);
            QueueArchive(fixture, reviewed);
            AddLocalDocument(fixture, "CountEvidence");
            File.Delete(SharePath(fixture, source));
            HandToJob(fixture);
            PortableStorage.CommitJob job = fixture.Storage.LoadCommitJob(fixture.SystemId).Job;
            job.PublishStarted = true;
            InvokePrivate(fixture.Storage, "SaveCommitJob", job);
            fixture.Storage.PublishWorkspace(fixture.SystemId, job.Envelope, () => true);
            PortableStorage.CommitJobRunResult run = fixture.Storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock)
            );
            string[] commits = AuditActions(fixture)
                .Where(action => action.StartsWith("COMMIT LOCAL WORKSPACE: ", StringComparison.Ordinal))
                .ToArray();
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && commits.Length == 1
                    && commits[0].Contains("counts are unknown")
                    && Logged(fixture, "COMMIT FILE MOVE REVIEW: " + source) == 1
                    && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == 1,
                "The resumed job gives no false counts and writes the move lines: " + LoggedMoves(fixture)
            );
        }
    }

    // The job stops after its lines are in the audit log and before it forgot them: neither its next run nor a later
    // foreground Commit writes them again.
    private static void RunShareMoveJobLinesOnce(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-job-once");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "JobOnce");
            string source = (string)artifact["path"];
            QueueArchive(fixture, artifact);
            File.Delete(SharePath(fixture, source));
            HandToJob(fixture);
            PortableStorage.CommitJobRunResult first,
                second;
            PortableStorage.AfterShareMoveAuditAppendForTests = id =>
            {
                throw new IOException("Stopped after the move lines.");
            };
            try
            {
                first = fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.AfterShareMoveAuditAppendForTests = null;
            }
            bool waiting = File.Exists(MoveAuditFile(fixture));
            second = fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1)));
            Assert(
                first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && waiting
                    && second.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && !File.Exists(MoveAuditFile(fixture)),
                "The job keeps its lines until they are confirmed: " + first.Outcome + " " + second.Outcome
            );
            Assert(
                fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session"),
                "The page takes Full Access after the job."
            );
            PointArtifact(artifact, source);
            Publish(fixture);
            Assert(
                Logged(fixture, "COMMIT LOCAL WORKSPACE: ") == 1
                    && Logged(fixture, "COMMIT FILE MOVE REVIEW: " + source) == 1,
                "The job's lines are written exactly once: " + LoggedMoves(fixture)
            );
        }
    }
}
