using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Held moves (PortableSyncRunTests.cs), the harder cases: a Commit that stops and is sent again once the hold has ended
// or begun, and what the rest of a Commit does with a Document whose move it leaves waiting: its old copy, a copy that a
// stopped Commit made for the move, a record that lost its hash, and a PDF unarchived from its ZIP. All names and files
// are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunSyncRunCases(string parent)
    {
        RunHeldStopRerun(parent, false);
        RunHeldStopRerun(parent, true);
        RunHeldFromTheStop(parent);
        RunHeldOldCopy(parent);
        RunHeldLeftoverCopy(parent);
        RunHeldRecordWithoutHash(parent);
        RunHeldUnarchive(parent);
    }

    // Parity row "held-stop-rerun": a Commit with the review open stops, the review ends, and the same request runs again,
    // in the foreground and in the background job of a restarted launcher. Before its records file the Commit starts
    // over and cancels the move. After it, the move stays waiting and the Commit finishes with no line; the next one
    // cancels it.
    private static void RunHeldStopRerun(string parent, bool background)
    {
        MoveFixture fixture = NewMoveFixture(parent, background ? "sh-stop-bg" : "sh-stop-fg");
        string cache = Path.Combine(parent, fixture.SystemId, "mappings.json");
        try
        {
            Dictionary<string, object> held = CommitDocument(fixture, "HeldStop"),
                moved = CommitDocument(fixture, "HeldBeside");
            string source = (string)held["path"],
                line = "COMMIT FILE MOVE CANCELLED: records still name " + source;
            int cancelled = 0;
            foreach (
                string stage in new[]
                {
                    "moves-staging",
                    "publication-prepared",
                    "manifest-write",
                    "publication-manifest-committed",
                    "move-retire-map-written",
                }
            )
            {
                // Its own move is one the records follow.
                string other = (string)moved["path"],
                    name = "Beside" + (char)('A' + cancelled),
                    renamed = OrganizeCyber + OrganizeName(name),
                    target = QueueHeldOrganize(fixture, source, null);
                Queue(fixture, other, renamed, "rename", null);
                PointArtifact(moved, renamed);
                SaveSyncReview(fixture);
                bool published = stage != "moves-staging" && stage != "publication-prepared";
                byte[] request = MoveRequest(fixture);
                string first = null,
                    second = null;
                if (background)
                {
                    Assert(
                        fixture.Storage.MapForFullSession(
                            fixture.SystemId,
                            fixture.Shared,
                            fixture.SystemId + "-session"
                        )
                            && fixture.Storage.HandOffLeaseToCommitJob(
                                fixture.SystemId,
                                fixture.SystemId + "-session",
                                fixture.Storage.CreateCommitJob(fixture.SystemId, request)
                            ),
                        "The page's lease is handed to the job."
                    );
                    PortableStorage.FailAfterStageForTests = stage;
                    first = fixture
                        .Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock))
                        .Outcome.ToString();
                    PortableStorage.FailAfterStageForTests = null;
                    ClearSyncReview(fixture);
                    fixture.Storage.Dispose();
                    fixture.Storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, cache);
                    fixture.Storage.Map(fixture.SystemId, fixture.Shared);
                    PortableStorage.CommitJobRunResult run = fixture.Storage.RunCommitJobOnce(
                        fixture.SystemId,
                        CommitJobOptions(CommitJobClock.AddHours(1))
                    );
                    second = run.Outcome + run.Message;
                }
                else
                {
                    PortableStorage.FailAfterStageForTests = stage;
                    first = RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.SystemId, request));
                    PortableStorage.FailAfterStageForTests = null;
                    ClearSyncReview(fixture);
                    second =
                        RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.SystemId, request))
                        ?? "Completed";
                }
                if (!published)
                    cancelled++;
                Assert(
                    first != null
                        && first != "Completed"
                        && second == "Completed"
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { source, renamed })
                        && !File.Exists(SharePath(fixture, other))
                        && File.Exists(SharePath(fixture, renamed))
                        && Logged(fixture, line) == cancelled
                        && (published ? WaitsHeld(fixture, source, target) : File.Exists(SharePath(fixture, source)))
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == (published ? 1 : 0),
                    stage
                        + (background ? " (job)" : "")
                        + ": the Commit sent again finishes, and cancels nothing once its records are written: "
                        + first
                        + " / "
                        + second
                        + " / "
                        + LoggedMoves(fixture)
                );
                if (background)
                    fixture.Storage.MapForFullSession(
                        fixture.SystemId,
                        fixture.Shared,
                        fixture.SystemId + "-session"
                    );
                if (published)
                {
                    Publish(fixture);
                    cancelled++;
                }
                Assert(
                    Logged(fixture, line) == cancelled
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && OrganizationFiles(fixture)
                            .SequenceEqual(new[] { source, renamed }.OrderBy(path => path, StringComparer.Ordinal)),
                    stage + ": the next Commit cancels the move once: " + LoggedMoves(fixture)
                );
            }
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
            fixture.Storage.Dispose();
        }
    }

    // The other way round: with no saved review the Commit is about to cancel the move and has kept its line when it stops,
    // and the review is saved before the next one. The move waits then, and the line that was not true is not written.
    private static void RunHeldFromTheStop(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-begin");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldBegin");
            string source = (string)artifact["path"],
                target = QueueHeldOrganize(fixture, source, null),
                failure = StopAfterRecords(fixture, "move-lines-kept");
            bool kept = File.Exists(MoveAuditFile(fixture));
            SaveSyncReview(fixture);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                failure != null
                    && kept
                    && WaitsHeld(fixture, source, target)
                    && MoveCount(result, "held") == 1
                    && LoggedMoves(fixture) == ""
                    && !File.Exists(MoveAuditFile(fixture)),
                "A move that a stopped Commit did not cancel after all has no line: " + failure + LoggedMoves(fixture)
            );
        }
    }

    // The Document was moved before, and its old copy could not be removed. Its next move is held. The Commit removes the
    // old copy, because the file it is compared with is the one at the name the records give, and the Full Rescan
    // listing has left the copy out already. When the copy was changed, its review names that file too.
    private static void RunHeldOldCopy(string parent)
    {
        foreach (bool changed in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, changed ? "sh-old-ch" : "sh-old");
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "HeldOld");
                string first = (string)artifact["path"],
                    source = OrganizeCyber + OrganizeName("HeldNew");
                Queue(fixture, first, source, "rename", null);
                PointArtifact(artifact, source);
                using (Pin(fixture, first))
                    Publish(fixture);
                string target = QueueHeldOrganize(fixture, source, null);
                SaveSyncReview(fixture);
                if (changed)
                    File.WriteAllBytes(SharePath(fixture, first), SweepChanged());
                string[] listed = FullLocationItems(fixture.Storage, fixture.SystemId, null)
                    .Cast<Dictionary<string, object>>()
                    .Select(item => (string)item["path"])
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
                Dictionary<string, object> result = Publish(fixture);
                Dictionary<string, object>[] reviews = ReviewItems(fixture);
                Assert(
                    WaitsHeld(fixture, source, target)
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                        && listed.SequenceEqual(
                            (changed ? new[] { first, target } : new[] { target }).OrderBy(
                                path => path,
                                StringComparer.Ordinal
                            )
                        )
                        && File.Exists(SharePath(fixture, first)) == changed
                        && MoveCount(result, "retired") == (changed ? 0 : 1)
                        && reviews.Length == (changed ? 1 : 0)
                        && reviews.All(item =>
                            (string)item["path"] == first
                            && (string)item["intended"] == source
                            && (string)item["reason"] == "changed on the system folder"
                        ),
                    "An old copy of a Document whose next move is held is compared with the file the records name: "
                        + String.Join(", ", listed)
                        + " "
                        + Json.Serialize(reviews)
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    // A Commit whose records followed the move made the copy and stopped; then the records name the old name again and a
    // review holds the move. The next Commit leaves the move waiting and removes the copy, which nothing would list.
    private static void RunHeldLeftoverCopy(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-copy");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldCopy");
            string source = (string)artifact["path"],
                target = QueueHeldOrganize(fixture, source, null);
            PointArtifact(artifact, target);
            string failure = StopAfterRecords(fixture, "publication-prepared");
            bool copied = File.Exists(SharePath(fixture, target));
            PointArtifact(artifact, source);
            SaveSyncReview(fixture);
            Publish(fixture);
            Assert(
                failure != null
                    && copied
                    && WaitsHeld(fixture, source, target)
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { source }),
                "The copy a stopped Commit made for a move that waits now is removed: "
                    + String.Join(", ", OrganizationFiles(fixture))
            );
            PointArtifact(artifact, target);
            ClearSyncReview(fixture);
            Publish(fixture);
            Assert(
                OrganizationFiles(fixture).SequenceEqual(new[] { target })
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { target }),
                "After Apply the move is made as any other: " + LoggedMoves(fixture)
            );
        }
    }

    // A record that lost its hash gets it back from this computer's receipt, as with no move waiting, and keeps the old
    // name. The Document was moved before, so its receipt gives another first name. The same request sent again after a
    // stop gives the same record.
    private static void RunHeldRecordWithoutHash(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-hash");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldFirst");
            string first = (string)artifact["path"],
                sha256 = (string)artifact["sha256"],
                source = OrganizeCyber + OrganizeName("HeldSecond");
            Queue(fixture, first, source, "rename", null);
            PointArtifact(artifact, source);
            Publish(fixture);
            string target = QueueHeldOrganize(fixture, source, null);
            SaveSyncReview(fixture);
            foreach (string stage in new[] { null, "publication-prepared", "publication-manifest-committed" })
            {
                artifact.Remove("sha256");
                string failure = stage == null ? null : StopAfterRecords(fixture, stage);
                object[] users =
                    (object[])((Dictionary<string, object>)Publish(fixture)["manifest"])["users"];
                var record =
                    (Dictionary<string, object>)
                        ((object[])((Dictionary<string, object>)users[0])["artifacts"]).Single();
                Assert(
                    (stage == null) == (failure == null)
                        && WaitsHeld(fixture, source, target)
                        && (string)record["path"] == source
                        && (string)record["filename"] == Path.GetFileName(source)
                        && (string)record["sha256"] == sha256
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                        && Logged(fixture, "COMMIT FILE MOVE ") == 0,
                    "A record with no hash, "
                        + (stage ?? "no stop")
                        + ", names the file where it is: "
                        + Json.Serialize(record)
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    // A PDF unarchived from a ZIP whose move into the Archive is held waits with it, and is copied beside the ZIP by the
    // Commit that moves it.
    private static void RunHeldUnarchive(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-ua");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldZip");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact),
                pdf = UnarchivedPdfPath(archived);
            Queue(fixture, source, archived, "archive", null);
            HoldMove(fixture, archived);
            UnarchiveRoute(fixture, archived);
            SaveSyncReview(fixture);
            int local = LocalUnarchiveFiles(fixture, false).Length;
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                WaitsHeld(fixture, source, archived)
                    && local > 0
                    && LocalUnarchiveFiles(fixture, false).Length == local
                    && UnarchiveReviews(fixture).Length == 0
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 0
                    && Equals(result["publishedUnarchivedPdfs"], 0),
                "The PDF waits with its ZIP: " + LoggedMoves(fixture)
            );
            PointArtifact(artifact, archived);
            ClearSyncReview(fixture);
            Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, archived))
                    && File.Exists(SharePath(fixture, pdf))
                    && LocalUnarchiveFiles(fixture, false).Length == 0
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + pdf).Length == 1,
                "The PDF is copied beside the ZIP once that is moved: " + LoggedMoves(fixture)
            );
        }
    }
}
