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
        RunShareMoveRetryNameOfOther(parent);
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
                string evidenceHash = (string)
                    fixture.Artifacts.Single(item => (string)item["path"] == evidence)["sha256"];
                if (then != "resend")
                {
                    FollowReviewAnswer(fixture, PostReview(fixture, then, source, source));
                    fixture.Revision++;
                }
                if (then == "retry" && missing)
                    File.WriteAllBytes(SharePath(fixture, source), own);
                Publish(fixture);
                string recorded = ReadOnlyPaths(fixture).Single(path => path != evidence),
                    expected = then == "retry" ? reserved : source;
                // P stays missing unless Try Again put it back; in every other case the recorded file is there.
                bool gone = missing && then != "retry";
                Assert(
                    recorded == expected
                        && File.ReadAllBytes(SharePath(fixture, planned)).SequenceEqual(foreign)
                        && (
                            gone
                                ? !File.Exists(SharePath(fixture, recorded))
                                : File.Exists(SharePath(fixture, recorded))
                                    && RecordedHash(fixture, recorded) == Sha256(own)
                                    && Sha256(File.ReadAllBytes(SharePath(fixture, recorded))) == Sha256(own)
                        ),
                    where + "the record names " + expected + ", not the unrecorded file: " + recorded
                );
                Assert(
                    ReadOnlyPaths(fixture).Count(path => path == evidence) == 1
                        && RecordedHash(fixture, evidence) == evidenceHash
                        && Sha256(File.ReadAllBytes(SharePath(fixture, evidence))) == evidenceHash,
                    where + "the other Document keeps its record and file at " + evidence
                );
            }
        }
    }

    // The page points every record at each path the launcher names (retargetArtifactPath): given the Document's hashes,
    // a record with another hash is left alone.
    private static void FollowReviewAnswer(MoveFixture fixture, Dictionary<string, object> answer)
    {
        if (!answer.ContainsKey("from"))
            return;
        string[] hashes = answer.ContainsKey("sha256") ? Strings(answer["sha256"]) : null,
            from = new[] { "from", "alsoFrom" }.Where(answer.ContainsKey).Select(key => (string)answer[key]).ToArray();
        foreach (Dictionary<string, object> artifact in fixture.Artifacts)
            if (
                from.Contains((string)artifact["path"], StringComparer.OrdinalIgnoreCase)
                && (
                    hashes == null
                    || !artifact.ContainsKey("sha256")
                    || hashes.Contains((string)artifact["sha256"], StringComparer.OrdinalIgnoreCase)
                )
            )
                PointArtifact(artifact, (string)answer["to"]);
    }

    // Commit gave up the planned name R for _1 and left the move for review (P locked). Then another Document is
    // recorded at R: queued there on this computer (R still holds the unrecorded file), or published there by another
    // operator (who removed the unrecorded file) and merged when this computer opens the system again. Try Again points
    // only this Document's records at the move; the other Document keeps its own record and file.
    private static void RunShareMoveRetryNameOfOther(string parent)
    {
        foreach (bool merged in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-retry-other" + (merged ? "-merged" : ""));
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "RetryOwn"),
                    other = CommitDocument(fixture, "RetryOther");
                string source = (string)artifact["path"],
                    planned = ArchivePath(fixture, artifact),
                    reserved = ArchivePath(fixture, artifact, "_1"),
                    otherSource = (string)other["path"],
                    otherHash = (string)other["sha256"],
                    where = merged ? "Merged: " : "Queued here: ";
                byte[] foreign = AddSharedFile(fixture, planned, "unrecorded file at the planned name"),
                    own = File.ReadAllBytes(SharePath(fixture, source));
                QueueArchive(fixture, artifact);
                using (Lock(fixture, source))
                    Publish(fixture);
                Dictionary<string, object> review = ReviewOf(fixture, source);
                Assert(
                    review != null && (string)review["reservedFrom"] == planned,
                    where + "the move is left for review with the planned name it gave up."
                );
                PointArtifact(artifact, source);
                if (merged)
                    OtherOperator(
                        fixture,
                        parent,
                        second =>
                        {
                            File.Delete(SharePath(second, planned));
                            Queue(second, otherSource, planned, "archive", otherHash);
                            PointArtifact(other, planned);
                            Publish(second);
                        }
                    );
                else
                {
                    Queue(fixture, otherSource, planned, "archive", null);
                    PointArtifact(other, planned);
                }
                Dictionary<string, object> answer = PostReview(fixture, "retry", source, source);
                Assert(
                    answer.ContainsKey("sha256")
                        && Strings(answer["sha256"]).Length > 0
                        && !Strings(answer["sha256"]).Contains(otherHash, StringComparer.OrdinalIgnoreCase)
                        && !answer.ContainsKey("alsoFrom"),
                    where
                        + "Try Again gives this Document's hashes and not the other Document's name: "
                        + Json.Serialize(answer)
                );
                FollowReviewAnswer(fixture, answer);
                Assert(
                    (string)other["path"] == planned && (string)artifact["path"] == reserved,
                    where + "the page points only this Document at the move: " + (string)other["path"]
                );
                Publish(fixture);
                string[] paths = ReadOnlyPaths(fixture);
                string otherAt = paths.FirstOrDefault(path => path != reserved);
                Assert(
                    paths.Length == 2
                        && paths.Count(path => path == reserved) == 1
                        && Sha256(File.ReadAllBytes(SharePath(fixture, reserved))) == Sha256(own)
                        && RecordedHash(fixture, reserved) == Sha256(own)
                        && otherAt != null
                        && File.Exists(SharePath(fixture, otherAt))
                        && Sha256(File.ReadAllBytes(SharePath(fixture, otherAt))) == otherHash
                        && RecordedHash(fixture, otherAt) == otherHash
                        && (merged || File.ReadAllBytes(SharePath(fixture, planned)).SequenceEqual(foreign)),
                    where + "each Document is recorded once at its own file: " + String.Join(", ", paths)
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
