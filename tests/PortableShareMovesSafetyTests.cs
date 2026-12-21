using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// What a Commit's file moves must never do: publish records naming a path with no file, undo a move whose records are
// already committed, or delete the only copy of a file. The fixture is in PortableShareMovesCommitTests.cs and the
// audit line cases are in PortableShareMovesAuditTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveSafety(string parent)
    {
        RunShareMoveReviewOvertaken(parent);
        RunShareMoveWaitingOvertaken(parent);
        RunShareMoveResumeLocked(parent);
        RunShareMoveReopenAfterRecords(parent);
        RunShareMoveResumeOtherContainer(parent);
        RunShareMoveReleasedCopyKept(parent);
        RunShareMoveOrphanOnlyCopyKept(parent);
    }

    // Another operator takes Full Access, applies action and gives Full Access back; then this computer opens the
    // system again.
    private static void OtherOperator(MoveFixture fixture, string parent, Action<MoveFixture> action)
    {
        string session = fixture.SystemId + "-session";
        fixture.Storage.ReleaseLease(fixture.SystemId, session);
        string cache = Path.Combine(parent, fixture.SystemId + "-other", "mappings.json");
        using (var other = new PortableStorage("DOMAIN\\other", cache))
        {
            Assert(
                other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                "The other operator takes Full Access."
            );
            other.VerifyLatest(fixture.SystemId, "system-1");
            PortableStorage own = fixture.Storage;
            fixture.Storage = other;
            try
            {
                action(fixture);
            }
            finally
            {
                fixture.Storage = own;
            }
            other.ReleaseLease(fixture.SystemId, "other-session");
        }
        Assert(
            fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, session),
            "This computer takes Full Access again."
        );
        fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
    }

    // A move left for review here, then done by another operator: the committed records name Q and P is gone. The next
    // unrelated Commit keeps Q, and the review goes.
    private static void RunShareMoveReviewOvertaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-done-elsewhere");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "DoneElsewhere");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            using (Lock(fixture, source))
                Publish(fixture);
            Assert(ReviewOf(fixture, source) != null, "The locked file is left for review.");
            PointArtifact(artifact, source);
            OtherOperator(
                fixture,
                parent,
                other =>
                {
                    Queue(other, source, archived, "archive", (string)artifact["sha256"]);
                    PointArtifact(artifact, archived);
                    Publish(other);
                }
            );
            Assert(
                !File.Exists(SharePath(fixture, source)) && File.Exists(SharePath(fixture, archived)),
                "The other operator's Commit moved the file."
            );
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { archived }) && File.Exists(SharePath(fixture, archived)),
                "An unrelated Commit keeps the records at the file another operator moved: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
            );
            Assert(
                ReviewItems(fixture).Length == 0
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId).ContainsKey(archived),
                "The review of a move already done is gone: " + Json.Serialize(ReviewItems(fixture))
            );
        }
    }

    // The same move waiting here while another operator commits it: the rebase keeps the committed records.
    private static void RunShareMoveWaitingOvertaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-waiting-elsewhere");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "WaitingElsewhere");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            int revision = fixture.Revision;
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            OtherOperator(
                fixture,
                parent,
                other =>
                {
                    Queue(other, source, archived, "archive", (string)artifact["sha256"]);
                    other.Revision = revision;
                    Publish(other);
                }
            );
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                    && File.Exists(SharePath(fixture, archived))
                    && ReviewItems(fixture).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A waiting move another operator committed is done, not left for review: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
            );
        }
    }

    // A resume after the records file was written, with Q locked: the Commit fails without changing the records or the
    // map, and the same request finishes once Q can be read.
    private static void RunShareMoveResumeLocked(string parent)
    {
        foreach (string stage in new[] { "publication-manifest-committed", "move-retire" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-resume-" + stage.Length);
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "ResumeLocked");
                string source = (string)artifact["path"],
                    archived = ArchivePath(fixture, artifact),
                    failure;
                Queue(fixture, source, archived, "archive", null);
                PointArtifact(artifact, archived);
                StopAfterRecords(fixture, stage);
                using (Lock(fixture, archived))
                    failure = CommitFailure(fixture);
                fixture.Revision--;
                Assert(
                    failure != null
                        && !failure.Contains("records file in the system folder changed")
                        && ReviewItems(fixture).Length == 0
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1,
                    stage + ": a locked Q after the records file only stops the Commit: " + failure
                );
                Publish(fixture);
                Assert(
                    ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                        && File.Exists(SharePath(fixture, archived))
                        && !File.Exists(SharePath(fixture, source))
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                    stage + ": the same request then finishes the move."
                );
            }
        }
    }

    // A Commit stopped after the records file, then the system is opened again: the move stays committed, and the old
    // copy is removed by the next Commit only while the file at the new name is the same.
    private static void RunShareMoveReopenAfterRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-reopen");
        using (fixture.Storage)
        {
            Dictionary<string, object> kept = CommitDocument(fixture, "ReopenKept"),
                artifact = CommitDocument(fixture, "Reopen");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact),
                keptSource = (string)kept["path"],
                keptArchive = ArchivePath(fixture, kept);
            Queue(fixture, source, archived, "archive", null);
            Queue(fixture, keptSource, keptArchive, "archive", null);
            PointArtifact(artifact, archived);
            PointArtifact(kept, keptArchive);
            StopAfterRecords(fixture, "publication-manifest-committed");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReviewItems(fixture).All(item => (string)item["kind"] == "retire-pending"),
                "Opening the system again keeps a committed move: " + Json.Serialize(ReviewItems(fixture))
            );
            File.Delete(SharePath(fixture, keptArchive));
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { keptArchive, archived })
                    && File.Exists(SharePath(fixture, archived))
                    && !File.Exists(SharePath(fixture, source)),
                "The next Commit removes the old copy of a file that is at its new name."
            );
            Assert(
                File.Exists(SharePath(fixture, keptSource)),
                "An old copy is kept when the file at the new name is missing."
            );
        }
    }

    // The local ZIP and the published ZIP are different containers around one PDF, P changed, and the Commit stops after
    // the upload: the resume recognizes the uploaded copy instead of planning another name.
    private static void RunShareMoveResumeOtherContainer(string parent)
    {
        foreach (string stage in new[] { "move-copy", "publication-manifest-committed" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-container-" + stage.Length);
            using (fixture.Storage)
            {
                AddLocalDocument(fixture, "Container");
                Dictionary<string, object> artifact = fixture.Artifacts.Single();
                string source = (string)artifact["path"];
                AddSharedFile(fixture, source, "local Container");
                Publish(fixture);
                Dictionary<string, object> entry = MoveLedgerMap(fixture.Storage, fixture.SystemId)[source];
                Assert(
                    (string)entry["publishedSha256"] != (string)entry["sha256"],
                    "The published ZIP is reused, so the two containers differ."
                );
                artifact["sha256"] = entry["publishedSha256"];
                string archived = ArchivePath(fixture, artifact);
                Queue(fixture, source, archived, "archive", null);
                PointArtifact(artifact, archived);
                byte[] changed = TaggedPdf("changed on the system folder");
                File.WriteAllBytes(SharePath(fixture, source), changed);
                Dictionary<string, object> result = null;
                string stopped = StopAfterRecords(fixture, stage),
                    failure = RefusalMessage(() => result = Publish(fixture));
                Assert(
                    stopped != null
                        && failure == null
                        && ArchiveFiles(fixture).SequenceEqual(new[] { archived })
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                        && File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(changed)
                        && RecordedHash(fixture, archived) == Sha256(File.ReadAllBytes(SharePath(fixture, archived)))
                        && MoveCount(result, "healed") == 1,
                    stage
                        + ": the copy uploaded before the stop is recognized: "
                        + failure
                        + " "
                        + String.Join(", ", ArchiveFiles(fixture))
                );
            }
        }
    }

    // The hash the records file gives the Document at path.
    private static string RecordedHash(MoveFixture fixture, string path)
    {
        return ((object[])Decode(fixture.Storage.ReadManifest(fixture.SystemId))["users"])
            .SelectMany(user => (object[])((Dictionary<string, object>)user)["artifacts"])
            .Cast<Dictionary<string, object>>()
            .Where(artifact => (string)artifact["path"] == path)
            .Select(artifact => (string)artifact["sha256"])
            .Single();
    }

    private static void DamageReceipts(MoveFixture fixture)
    {
        string[] shards = Directory.GetFiles(
            Path.Combine(fixture.Shared, "System"),
            "published-*.json",
            SearchOption.AllDirectories
        );
        Assert(shards.Length > 0, "The system folder has Commit receipts.");
        foreach (string shard in shards)
            File.WriteAllText(shard, "damaged");
    }

    // The archive of a released file was committed and its old copy removed; then the Commit stopped. No record names
    // the archived copy and the receipts are damaged: it is still never removed.
    private static void RunShareMoveReleasedCopyKept(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-released-kept");
        using (fixture.Storage)
        {
            string source = DocumentPath("ReleasedKept"),
                archived = TodayArchive(fixture, source);
            QueueReleased(fixture, source, Sha256(AddSharedFile(fixture, source, "released and archived")));
            StopAfterRecords(fixture, "publication-local-finalize");
            Assert(!File.Exists(SharePath(fixture, source)), "The old copy was removed before the stop.");
            DamageReceipts(fixture);
            Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, archived)),
                "The next Commit keeps the only copy of a released file that was archived."
            );
        }
    }

    // A copy made for a move that was cancelled is removed only while the file it was copied from is still there with
    // the same content, and never while the receipts cannot be read.
    private static void RunShareMoveOrphanOnlyCopyKept(string parent)
    {
        foreach (bool damaged in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-orphan-kept" + (damaged ? "-receipts" : ""));
            using (fixture.Storage)
            {
                CommitDocument(fixture, "OrphanOther");
                string gone = DocumentPath("OrphanGone"),
                    same = DocumentPath("OrphanSame");
                foreach (string source in new[] { gone, same })
                    QueueReleased(fixture, source, Sha256(AddSharedFile(fixture, source, "orphan " + source)));
                PortableStorage.FailAfterStageForTests = "publication-prepared";
                CommitFailure(fixture);
                Assert(ArchiveFiles(fixture).Length == 2, "The stopped Commit made both copies.");
                foreach (string source in new[] { gone, same })
                    Queue(fixture, TodayArchive(fixture, source), source, "relabel", null);
                File.Delete(SharePath(fixture, gone));
                if (damaged)
                    DamageReceipts(fixture);
                Publish(fixture);
                Assert(
                    File.Exists(SharePath(fixture, TodayArchive(fixture, gone)))
                        && File.Exists(SharePath(fixture, same))
                        && File.Exists(SharePath(fixture, TodayArchive(fixture, same))) == damaged,
                    "Only a copy whose source still holds the same file is removed: "
                        + String.Join(", ", ArchiveFiles(fixture))
                );
            }
        }
    }
}
