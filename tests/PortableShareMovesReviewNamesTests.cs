using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Names a request may still give a Document after its move was left for review or done outside Commit: the planned
// archive name Commit gave up for a free _N, the intended name of a dismissed move, and a name the file was really moved
// to by an immediate share move. Also a damaged file of move names, which keeps Commit stopped until the system is
// opened again. The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveReviewNames(string parent)
    {
        RunShareMoveReservedThenReviewed(parent);
        RunShareMoveImmediateAfterReview(parent);
        RunShareMoveNamesDamagedStaysStopped(parent);
        RunShareMoveNamesDamagedJob(parent);
    }

    // The planned archive name is taken by an unrecorded file, so Commit reserves _1, and then P cannot be moved (locked
    // or missing). The Commit stops after the review. The request that still names the planned name, Keep Where It Is
    // and Try Again each end with the one record naming the Document's own file, never the unrecorded one.
    private static void RunShareMoveReservedThenReviewed(string parent)
    {
        int index = 0;
        foreach (bool missing in new[] { false, true })
        foreach (string stage in new[] { "publication-evidence-copy", "publication-local-finalize" })
        foreach (string then in new[] { "resend", "dismiss", "retry" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-reserved-review-" + index++);
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "ReservedReview");
                string source = (string)artifact["path"],
                    planned = ArchivePath(fixture, artifact),
                    reserved = ArchivePath(fixture, artifact, "_1"),
                    evidence = DocumentPath("ReservedReviewEvidence"),
                    where = (missing ? "missing" : "locked") + " P, " + stage + ", " + then + ": ";
                byte[] foreign = AddSharedFile(fixture, planned, "unrecorded file at the planned name"),
                    own = File.ReadAllBytes(SharePath(fixture, source));
                QueueArchive(fixture, artifact);
                AddLocalDocument(fixture, "ReservedReviewEvidence");
                if (missing)
                    File.Delete(SharePath(fixture, source));
                using (missing ? null : Lock(fixture, source))
                    StopAfterRecords(fixture, stage);
                Assert(ReviewOf(fixture, source) != null, where + "the move is left for review.");
                if (then != "resend")
                {
                    Dictionary<string, object> answer = PostReview(fixture, then, source, source);
                    // The page points its records from each path the launcher names (retargetArtifactPath).
                    foreach (string from in new[] { "from", "alsoFrom" }.Where(answer.ContainsKey))
                        if ((string)artifact["path"] == (string)answer[from])
                            PointArtifact(artifact, (string)answer["to"]);
                    fixture.Revision++;
                }
                if (then == "retry" && missing)
                    File.WriteAllBytes(SharePath(fixture, source), own);
                Publish(fixture);
                string recorded = ReadOnlyPaths(fixture).Single(path => path != evidence),
                    expected = then == "retry" ? reserved : source;
                Assert(
                    recorded == expected
                        && File.ReadAllBytes(SharePath(fixture, planned)).SequenceEqual(foreign)
                        && (
                            !File.Exists(SharePath(fixture, recorded))
                            || RecordedHash(fixture, recorded)
                                == Sha256(File.ReadAllBytes(SharePath(fixture, recorded)))
                        ),
                    where + "the record names " + expected + ", not the unrecorded file: " + recorded
                );
            }
        }
    }

    // A move left for review because P was locked, then done by an immediate share move to the same name (as the
    // immediate archive does, outside Commit), with the review still waiting or after Keep Where It Is. The record that
    // names the file where it now is stays there, at this Commit and the next.
    private static void RunShareMoveImmediateAfterReview(string parent)
    {
        foreach (bool dismiss in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-immediate" + (dismiss ? "-dismissed" : ""));
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "Immediate");
                string source = (string)artifact["path"],
                    archived = ArchivePath(fixture, artifact);
                QueueArchive(fixture, artifact);
                using (Lock(fixture, source))
                    Publish(fixture);
                Assert(ReviewOf(fixture, source) != null, "The locked file is left for review.");
                PointArtifact(artifact, source);
                if (dismiss)
                    PostReview(fixture, "dismiss", source, source);
                File.Move(SharePath(fixture, source), SharePath(fixture, archived));
                PointArtifact(artifact, archived);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    Publish(fixture);
                    Assert(
                        ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                            && RecordedHash(fixture, archived)
                                == Sha256(File.ReadAllBytes(SharePath(fixture, archived))),
                        (dismiss ? "Dismissed" : "Waiting")
                            + ": the record names the file the immediate move made: "
                            + String.Join(", ", ReadOnlyPaths(fixture))
                    );
                }
            }
        }
    }

    // A Commit took _1 and stopped after the records file; then the move names are damaged. Every Commit stops until
    // the system is opened again, even the same request sent twice, and none publishes the planned name.
    private static void RunShareMoveNamesDamagedStaysStopped(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-names-stopped");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "NamesStopped");
            string reserved = ArchivePath(fixture, artifact, "_1");
            AddSharedFile(fixture, ArchivePath(fixture, artifact), "unrecorded file");
            QueueArchive(fixture, artifact);
            StopAfterRecords(fixture, "publication-local-finalize");
            File.WriteAllText(MoveNamesFile(fixture), "{\"version\":1,\"pro");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                string failure = CommitFailure(fixture);
                fixture.Revision--;
                Assert(
                    failure != null
                        && failure.Contains("Close and open the system again")
                        && !failure.Contains("Nothing was committed")
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved }),
                    "Attempt " + (attempt + 1) + " stops with the records at _1: " + failure
                );
            }
            var manifest =
                (Dictionary<string, object>)
                    Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"))["manifest"];
            var user = (Dictionary<string, object>)((object[])manifest["users"])[0];
            PointArtifact(artifact, (string)((Dictionary<string, object>)((object[])user["artifacts"])[0])["path"]);
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved }),
                "After the system is opened again the Commit works."
            );
        }
    }

    // The same for a background job, which sends its saved request again by itself: it ends as needs-reconciliation
    // instead of pausing, and a later run neither completes nor publishes the planned name.
    private static void RunShareMoveNamesDamagedJob(string parent)
    {
        bool enabled = PortableStorage.BackgroundCommitEnabledForTests;
        PortableStorage.BackgroundCommitEnabledForTests = true;
        try
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-names-job");
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "NamesJob");
                string reserved = ArchivePath(fixture, artifact, "_1");
                AddSharedFile(fixture, ArchivePath(fixture, artifact), "unrecorded file");
                QueueArchive(fixture, artifact);
                HandToJob(fixture);
                PortableStorage.FailAfterStageForTests = "publication-local-finalize";
                PortableStorage.CommitJobRunResult first = fixture.Storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock)
                );
                PortableStorage.FailAfterStageForTests = null;
                File.WriteAllText(MoveNamesFile(fixture), "{\"version\":1,\"pro");
                var outcomes = new List<PortableStorage.CommitJobRunOutcome>();
                for (int attempt = 0; attempt < 2; attempt++)
                    outcomes.Add(
                        fixture
                            .Storage.RunCommitJobOnce(
                                fixture.SystemId,
                                CommitJobOptions(CommitJobClock.AddHours(attempt + 1))
                            )
                            .Outcome
                    );
                Assert(
                    first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && outcomes.All(outcome => outcome == PortableStorage.CommitJobRunOutcome.NeedsReconciliation)
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { reserved }),
                    "The job stops for the operator and leaves the records at _1: "
                        + first.Outcome
                        + " "
                        + String.Join(", ", outcomes)
                        + " "
                        + String.Join(", ", ReadOnlyPaths(fixture))
                );
            }
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
            PortableStorage.BackgroundCommitEnabledForTests = enabled;
        }
    }
}
