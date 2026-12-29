using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Held moves (PortableSyncRunTests.cs), the harder cases: a Commit that stops and is sent again once the hold has ended
// or begun, and what the rest of a Commit does with a Document whose move it leaves waiting: its old copy, a copy that a
// stopped Commit made for the move, a record that lost its hash, and a PDF unarchived from its ZIP. Then the settle step
// of a Full Rescan (local-first PR 9f): the moves that an earlier run left are cancelled before it lists. All names and
// files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunSyncRunCases(string parent)
    {
        RunHeldStopRerun(parent, false);
        RunHeldStopRerun(parent, true);
        RunHeldFromTheStop(parent);
        RunHeldAfterKeptLine(parent);
        RunMovedAfterKeptLine(parent);
        RunMovedBackAfterKeptLine(parent);
        RunHeldOldCopy(parent);
        RunHeldLeftoverCopy(parent);
        RunHeldRecordWithoutHash(parent);
        RunHeldUnarchive(parent);
        RunHeldUnarchiveKeptName(parent, true);
        RunHeldUnarchiveKeptName(parent, false);
        RunSettleTwoRuns(parent, false);
        RunSettleTwoRuns(parent, true);
        RunSettleArchiveAndOutsideMove(parent);
        RunSettleLeavesFollowedMoves(parent);
        RunSettleUnreadableRecords(parent);
        RunSettleLeavesMoveOfStoppedCommit(parent);
        RunSettleLeavesMoveNamedAtBothNames(parent);
        RunSettleOneOrganization(parent);
        RunSettleRunLeavesEarlierMove(parent);
    }

    // Parity row "held-stop-rerun": a Commit with the review open stops, the review ends, and the same request runs again,
    // in the foreground and in the background job of a restarted launcher. Before its records file the Commit starts
    // over and cancels the move (foreground only here). After it, the move stays waiting and the Commit finishes with no line; the next one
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
                string stage in background
                    ? new[] { "publication-manifest-committed" }
                    : new[] { "publication-prepared", "manifest-write" }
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
                bool published = stage != "publication-prepared";
                byte[] request = MoveRequest(fixture);
                string first = null,
                    second = null;
                int waiting = -1;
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
                        RefusalMessage(() =>
                            waiting = MoveCount(
                                Decode(fixture.Storage.PublishWorkspace(fixture.SystemId, request)),
                                "held"
                            )
                        ) ?? "Completed";
                }
                if (!published)
                    cancelled++;
                Assert(
                    first != null
                        && first != "Completed"
                        && second == "Completed"
                        // No review holds the move that waits, so the page does not say that one does.
                        && waiting == (background ? -1 : 0)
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
                    fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session");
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
    // and the review is saved before the next one. The move waits then, and the line that was not true is not written, also
    // when the file got another new name in between. The page is told how many moves wait, by a background Commit too.
    private static void RunHeldFromTheStop(string parent)
    {
        foreach (bool renamed in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, renamed ? "sh-begin-rn" : "sh-begin");
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "HeldBegin");
                string source = (string)artifact["path"],
                    target = QueueHeldOrganize(fixture, source, null),
                    failure = StopAfterRecords(fixture, "move-lines-kept");
                bool kept = File.Exists(MoveAuditFile(fixture));
                SaveSyncReview(fixture);
                if (renamed)
                    target = (string)Rename(fixture, target, OrganizeName("HeldRenamed"))["renamed"];
                Dictionary<string, object> result = Publish(fixture);
                Assert(
                    failure != null
                        && kept
                        && WaitsHeld(fixture, source, target)
                        && MoveCount(result, "held") == 1
                        && LoggedMoves(fixture) == ""
                        && !File.Exists(MoveAuditFile(fixture)),
                    "A move that a stopped Commit did not cancel after all has no line: "
                        + failure
                        + LoggedMoves(fixture)
                );
                if (renamed)
                    continue;
                PortableStorage.CommitJob job = fixture.Storage.CreateCommitJob(fixture.SystemId, MoveRequest(fixture));
                Assert(
                    fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session")
                        && fixture.Storage.HandOffLeaseToCommitJob(
                            fixture.SystemId,
                            fixture.SystemId + "-session",
                            job
                        ),
                    "The page's lease is handed to the job."
                );
                var runner = new CommitJobRunner(fixture.Storage)
                {
                    Options = () => CommitJobOptions(CommitJobClock),
                    Startup = TestStartupEntry("held"),
                };
                Assert(runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false), "The runner takes the job.");
                WaitUntil(() => !runner.Active, 60, "the job ends");
                Dictionary<string, object> status = RunnerStatus(runner, fixture.SystemId),
                    summary = (Dictionary<string, object>)status["summary"];
                Assert(
                    Equals(status["outcome"], "completed")
                        && summary.ContainsKey("heldMoves")
                        && Equals(summary["heldMoves"], 1)
                        && WaitsHeld(fixture, source, target),
                    "The status of a background Commit gives the moves it left waiting: " + Json.Serialize(status)
                );
            }
        }
    }

    // An earlier move of the file was cancelled for good, but its line could not be appended. The same move is queued
    // again, now held. The Commit that leaves it waiting writes the earlier line, and so does the log once it is moved.
    private static void RunHeldAfterKeptLine(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-line");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldLine");
            string source = (string)artifact["path"],
                line = "COMMIT FILE MOVE CANCELLED: records still name " + source;
            Queue(fixture, source, OrganizeTraining + Path.GetFileName(source), "organize", null);
            PublishWithBusyLog(fixture);
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && Logged(fixture, line) == 0
                    && File.Exists(MoveAuditFile(fixture)),
                "The move is cancelled and its line waits."
            );
            string target = QueueHeldOrganize(fixture, source, null);
            SaveSyncReview(fixture);
            Publish(fixture);
            Assert(
                WaitsHeld(fixture, source, target)
                    && Logged(fixture, line) == 1
                    && !File.Exists(MoveAuditFile(fixture)),
                "The line of the earlier move is written while the next one waits: " + LoggedMoves(fixture)
            );
            PointArtifact(artifact, target);
            ClearSyncReview(fixture);
            Publish(fixture);
            Assert(
                Logged(fixture, line) == 1 && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == 1,
                "Each of the two moves has its one line: " + LoggedMoves(fixture)
            );
        }
    }

    // As above, but the next Commit applies the next move of the file. The earlier line is still written, for a move that
    // was cancelled and for one left for review that was then kept where it is. After Try Again the review did not last,
    // so only what became of the move is written.
    private static void RunMovedAfterKeptLine(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-line-mv");
        using (fixture.Storage)
        {
            int applied = 0;
            foreach (string kind in new[] { "busy", "stopped", "dismiss", "retry" })
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "Moved" + kind);
                string source = (string)artifact["path"],
                    target = OrganizeTraining + Path.GetFileName(source);
                bool reviewed = kind == "dismiss" || kind == "retry";
                string line =
                    (reviewed ? "COMMIT FILE MOVE REVIEW: " : "COMMIT FILE MOVE CANCELLED: records still name ")
                    + source;
                Queue(fixture, source, target, "organize", null);
                if (reviewed)
                {
                    PointArtifact(artifact, target);
                    using (Lock(fixture, source))
                        PublishWithBusyLog(fixture);
                    PostReview(fixture, kind, source, source);
                }
                else if (kind == "busy")
                    PublishWithBusyLog(fixture);
                else
                {
                    StopAfterRecords(fixture, "publication-prepared");
                    fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                }
                bool kept = File.Exists(MoveAuditFile(fixture)) && Logged(fixture, line) == 0;
                if (kind != "retry")
                    Queue(fixture, source, target, "organize", null);
                PointArtifact(artifact, target);
                Publish(fixture);
                applied++;
                Assert(
                    kept
                        && Logged(fixture, line) == (kind == "retry" ? 0 : 1)
                        && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == applied
                        && ReadOnlyPaths(fixture).Contains(target)
                        && !File.Exists(MoveAuditFile(fixture)),
                    "Each move of a file has its one line when the next one is applied ("
                        + kind
                        + ", "
                        + kept
                        + "): "
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    // A move is moved back, so it is cancelled on this computer, while a line about it waits; then the file is moved again
    // or not, and Commit runs. A Commit that stopped before its map write kept the line of an outcome that never was
    // ("cancel", "review"), so that line is not written. After Try Again the line of the review stays when the move that
    // was queued again is moved back ("retry"), also when a Commit of that move stopped ("retry-stop") and when
    // it was left for review a second time ("retry-twice", where the second review replaced the first).
    private static void RunMovedBackAfterKeptLine(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-line-bk");
        using (fixture.Storage)
        {
            int applied = 0,
                document = 0;
            foreach (bool again in new[] { true, false })
            foreach (
                string kind in again
                    ? new[] { "cancel", "review", "retry", "retry-stop", "retry-twice" }
                    : new[] { "cancel", "review" }
            )
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "Back" + ++document);
                string source = (string)artifact["path"],
                    target = OrganizeTraining + Path.GetFileName(source);
                bool retry = kind.StartsWith("retry", StringComparison.Ordinal);
                Queue(fixture, source, target, "organize", null);
                if (kind != "cancel")
                    PointArtifact(artifact, target);
                for (int round = kind == "retry-twice" ? 2 : 1; retry && round > 0; round--)
                {
                    using (Lock(fixture, source))
                        PublishWithBusyLog(fixture);
                    PostReview(fixture, "retry", source, source);
                    PointArtifact(artifact, target);
                }
                string failure = null;
                if (kind == "cancel")
                    failure = StopAfterRecords(fixture, "move-lines-kept");
                else if (kind == "review" || kind == "retry-stop")
                    using (Lock(fixture, source))
                        failure = StopAfterRecords(fixture, "move-lines-kept");
                bool kept =
                    File.Exists(MoveAuditFile(fixture))
                    && (failure != null) == (kind != "retry" && kind != "retry-twice");
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                Queue(fixture, target, source, "organize", null);
                PointArtifact(artifact, source);
                kept &= LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0;
                if (again)
                {
                    Queue(fixture, source, target, "organize", null);
                    PointArtifact(artifact, target);
                    applied++;
                }
                Publish(fixture);
                Assert(
                    kept
                        && Logged(fixture, "COMMIT FILE MOVE REVIEW: " + source) == (retry ? 1 : 0)
                        && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name " + source) == 0
                        && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == applied
                        && ReadOnlyPaths(fixture).Contains(again ? target : source)
                        && !File.Exists(MoveAuditFile(fixture)),
                    "A move that was moved back has the lines of the outcomes it had ("
                        + kind
                        + ", "
                        + again
                        + ", "
                        + kept
                        + "): "
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    // A Commit whose move lines cannot be appended to the audit log, so they wait for the next one.
    private static void PublishWithBusyLog(MoveFixture fixture)
    {
        PortableStorage.BeforeShareMoveAuditAppendForTests = id =>
        {
            throw new IOException("The audit log is busy.");
        };
        try
        {
            Publish(fixture);
        }
        finally
        {
            PortableStorage.BeforeShareMoveAuditAppendForTests = null;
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
    // name. The Document was moved before, so its receipt gives another first name, and the run organizes it back to the
    // folder of its kind, where Commit files a new one. The same request sent again after a stop gives the same record.
    private static void RunHeldRecordWithoutHash(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-hash");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldFirst");
            string first = (string)artifact["path"],
                sha256 = (string)artifact["sha256"],
                source = OrganizeTraining + OrganizeName("HeldSecond");
            Queue(fixture, first, source, "rename", null);
            PointArtifact(artifact, source);
            Publish(fixture);
            string target = QueueHeldOrganize(fixture, source, null, OrganizeCyber);
            SaveSyncReview(fixture);
            foreach (string stage in new[] { null, "publication-manifest-committed" })
            {
                artifact.Remove("sha256");
                string failure = stage == null ? null : StopAfterRecords(fixture, stage);
                object[] users = (object[])((Dictionary<string, object>)Publish(fixture)["manifest"])["users"];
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

    // A Commit gave the ZIP of an unarchived PDF a _1 name, because another file had the archive name, and stopped, so
    // only a kept name says where the ZIP is. While the ZIP's next move is held, every Commit keeps that name: the PDF
    // waits, and is copied beside the ZIP once the move is applied, or cancelled when the review ends without it.
    private static void RunHeldUnarchiveKeptName(string parent, bool apply)
    {
        MoveFixture fixture = NewMoveFixture(parent, apply ? "sh-uk-a" : "sh-uk-c");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldKept");
            string archived = ArchivePath(fixture, artifact),
                given = ArchivePath(fixture, artifact, "_1"),
                target = given.Replace("HeldKept", "HeldNext").Replace("_1.pdf.zip", ".pdf.zip");
            Queue(fixture, (string)artifact["path"], archived, "archive", null);
            UnarchiveRoute(fixture, archived);
            PointArtifact(artifact, archived);
            byte[] other = AddSharedFile(fixture, archived, "another file");
            string failure = StopAfterRecords(fixture, "publication-manifest-committed");
            ReopenOlderCommit(fixture);
            artifact = fixture.Artifacts.Single();
            Assert(
                failure != null && (string)artifact["path"] == given && LocalUnarchiveFiles(fixture, false).Length > 0,
                "The stopped Commit gave the ZIP another name and left its PDF waiting: " + artifact["path"]
            );
            int local = LocalUnarchiveFiles(fixture, false).Length;
            Queue(fixture, given, target, "rename", null);
            HoldMove(fixture, target);
            SaveSyncReview(fixture);
            foreach (
                string stage in new[]
                {
                    null,
                    "file at the old name open elsewhere",
                    "publication-manifest-committed",
                    "move-names-kept",
                    "reopened",
                }
            )
            {
                bool locked = stage == "file at the old name open elsewhere";
                if (stage != null && !locked)
                    Assert(
                        StopAfterRecords(fixture, stage == "reopened" ? "move-names-kept" : stage) != null,
                        "The Commit stops: " + stage
                    );
                if (stage == "reopened")
                {
                    ReopenOlderCommit(fixture);
                    artifact = fixture.Artifacts.Single();
                }
                // The place cannot be worked out while that file cannot be read, and the next Commit still finds it.
                using (
                    locked
                        ? File.Open(SharePath(fixture, archived), FileMode.Open, FileAccess.Read, FileShare.None)
                        : null
                )
                    Publish(fixture);
                Assert(
                    WaitsHeld(fixture, given, target)
                        && LocalUnarchiveFiles(fixture, false).Length == local
                        && UnarchiveReviews(fixture).Length == 0
                        && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 0,
                    "The PDF waits with the held move of its ZIP, "
                        + (stage ?? "no stop")
                        + ": "
                        + String.Join(" | ", UnarchiveLines(fixture, "COMMIT UNARCHIVE"))
                        + LoggedMoves(fixture)
                );
            }
            string place = apply ? target : given,
                pdf = UnarchivedPdfPath(place);
            PointArtifact(artifact, place);
            ClearSyncReview(fixture);
            Publish(fixture);
            Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, place))
                    && File.Exists(SharePath(fixture, pdf))
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(other)
                    && LocalUnarchiveFiles(fixture, false).Length == 0
                    && UnarchiveReviews(fixture).Length == 0
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + pdf).Length == 1
                    && !File.Exists(
                        Path.Combine(
                            fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                            "System",
                            "workspace-move-names.json"
                        )
                    ),
                "The PDF is copied beside the ZIP once the hold has ended, and the name is not kept any more: "
                    + String.Join(" | ", UnarchiveLines(fixture, "COMMIT UNARCHIVE"))
                    + LoggedMoves(fixture)
            );
        }
    }

    private const string SettledLine = "FILE MOVE CANCELLED BEFORE FULL RESCAN: records still name ";
    private static readonly byte[] NoRecoveryItems = Encoding.UTF8.GetBytes("{\"items\":[]}");

    // The lines that wait on this computer for the next Commit.
    private static string[] KeptMoveLines(MoveFixture fixture)
    {
        string path = MoveAuditFile(fixture);
        if (!File.Exists(path))
            return new string[0];
        return (
            (object[])
                Decode(
                    (string)InvokePrivate(
                        fixture.Storage,
                        "ReadProtectedLocalJson",
                        path,
                        "workspace-move-audit",
                        64L * 1024 * 1024
                    )
                )["lines"]
        )
            .Cast<Dictionary<string, object>>()
            .Select(line => (string)line["line"])
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();
    }

    // The Sync pipeline of a Full Rescan: the accepted files its scan lists.
    private static string[] FullRescanListing(MoveFixture fixture)
    {
        var pipeline = Decode(fixture.Storage.RunSyncPipeline(fixture.SystemId, "settle-rules", true, null, false));
        return ((object[])((Dictionary<string, object>)pipeline["scan"])["items"])
            .Cast<Dictionary<string, object>>()
            .Where(item => Equals(item["accepted"], true))
            .Select(item => (string)item["path"])
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    // As the page starts a Full Rescan: it clears the saved review, which ends the run before, then asks for Archive
    // recovery, where the leftover moves are cancelled before anything is listed.
    private static void StartFullRescan(MoveFixture fixture)
    {
        ClearSyncReview(fixture);
        fixture.Storage.RestoreActiveEvidence(fixture.SystemId, NoRecoveryItems);
    }

    private static string RunMove(MoveFixture fixture, string batch, string path, string value)
    {
        Dictionary<string, object> answer = RunResult(RunBatch(fixture, batch, new[] { path, value })[0]);
        Assert(Equals(answer["queued"], true), "The move of the run waits for Commit: " + Json.Serialize(answer));
        return (string)
            answer[
                batch == "organize-batch" ? "organized"
                : batch == "normalize-batch" ? "renamed"
                : "archived"
            ];
    }

    private static string HeldBy(MoveFixture fixture, string key)
    {
        var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
        return map.ContainsKey(key) && map[key].ContainsKey(HeldField) ? (string)map[key][HeldField] : null;
    }

    // Two runs (local-first PR 9f). Run A organizes and renames two recorded Documents and organizes a file that no
    // record names; then it is stopped, or its review is dropped. Run B starts with those moves waiting and is not
    // refused. Before it lists anything, the two moves that the records do not follow are cancelled with one line each
    // and nothing on the system folder changes; its listing has those files at their old names and the unrecorded one
    // at its new name. B asks for the two moves again and holds them. A Commit with B's review open leaves them
    // waiting and appends the two lines; after Apply the next Commit does them.
    private static void RunSettleTwoRuns(string parent, bool dropped)
    {
        MoveFixture fixture = NewMoveFixture(parent, dropped ? "settle-drop" : "settle-stop");
        using (fixture.Storage)
        {
            Dictionary<string, object> sorted = CommitDocument(fixture, "SettleSorted"),
                named = CommitDocument(fixture, "SettleNamed");
            string loose = AddSharedPdf(fixture, "SettleLoose");
            Publish(fixture);
            string[] sources = { (string)sorted["path"], (string)named["path"] };
            Func<string[]> ask = () =>
                new[]
                {
                    RunMove(fixture, "organize-batch", sources[0], "DTA Training"),
                    RunMove(fixture, "normalize-batch", sources[1], OrganizeName("SettleRenamed")),
                };
            StartFullRescan(fixture);
            string[] first = FullRescanListing(fixture),
                targets = ask();
            string looseAt = RunMove(fixture, "organize-batch", loose, "DTA Training"),
                runA = HeldBy(fixture, targets[0]);
            if (dropped)
                SaveSyncReview(fixture);
            string before = ShareSnapshot(fixture);
            Assert(
                first.SequenceEqual(sources.Concat(new[] { loose }).OrderBy(path => path, StringComparer.Ordinal))
                    && runA != null
                    && HeldBy(fixture, targets[1]) == runA
                    && HeldBy(fixture, looseAt) == null
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 3,
                "Run A leaves three moves waiting, two of them held: " + String.Join(", ", first)
            );

            StartFullRescan(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            string[] kept = KeptMoveLines(fixture);
            Assert(
                LedgerCount(map) == 1
                    && (string)map[looseAt]["shareSource"] == loose
                    && sources.All(source => map.ContainsKey(source) && !map[source].ContainsKey(HeldField))
                    && !targets.Any(map.ContainsKey)
                    && kept.SequenceEqual(
                        sources.Select(source => SettledLine + source).OrderBy(line => line, StringComparer.Ordinal)
                    )
                    && Logged(fixture, "FILE MOVE CANCELLED") + Logged(fixture, "COMMIT FILE MOVE CANCELLED") == 0
                    && ShareSnapshot(fixture) == before
                    && !File.Exists(SyncRunFile(fixture)),
                "Before run B lists anything, the moves that the records do not follow are cancelled with one line each: "
                    + String.Join(" | ", kept)
                    + " "
                    + String.Join(", ", map.Keys)
            );
            string[] listed = FullRescanListing(fixture);
            Assert(
                listed.SequenceEqual(sources.Concat(new[] { looseAt }).OrderBy(path => path, StringComparer.Ordinal)),
                "Run B lists the cancelled files at their old names and the unrecorded one at its new name: "
                    + String.Join(", ", listed)
            );
            string[] again = ask();
            string runB = HeldBy(fixture, targets[0]),
                entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            // Another request of the same run, as Archive recovery of a later part: its own moves stay.
            fixture.Storage.RestoreActiveEvidence(fixture.SystemId, NoRecoveryItems);
            fixture.Storage.RunSyncPipeline(fixture.SystemId, "settle-rules", true, null, false);
            Assert(
                again.SequenceEqual(targets)
                    && runB != null
                    && runB != runA
                    && HeldBy(fixture, targets[1]) == runB
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                    && KeptMoveLines(fixture).SequenceEqual(kept),
                "Run B queues the moves again and holds them, and does not cancel its own: " + runA + " " + runB
            );
            SaveSyncReview(fixture);
            Dictionary<string, object> open = Publish(fixture);
            Assert(
                MoveCount(open, "held") == 2
                    && MoveCount(open, "applied") == 1
                    && MoveLines(open) == ""
                    && sources.All(source => Logged(fixture, SettledLine + source) == 1)
                    && Logged(fixture, "FILE MOVE CANCELLED") == 2
                    && !File.Exists(MoveAuditFile(fixture))
                    && ReadOnlyPaths(fixture).SequenceEqual(sources)
                    && File.Exists(SharePath(fixture, looseAt))
                    && sources.All(source => File.Exists(SharePath(fixture, source))),
                "A Commit with B's review open leaves B's moves waiting and writes the two lines once: "
                    + LoggedMoves(fixture)
            );
            PointArtifact(sorted, targets[0]);
            PointArtifact(named, targets[1]);
            ClearSyncReview(fixture);
            Dictionary<string, object> applied = Publish(fixture);
            Publish(fixture);
            Assert(
                MoveCount(applied, "applied") == 2
                    && MoveLines(applied) == ""
                    && ReadOnlyPaths(fixture).SequenceEqual(targets)
                    && OrganizationFiles(fixture)
                        .SequenceEqual(targets.Concat(new[] { looseAt }).OrderBy(path => path, StringComparer.Ordinal))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && Logged(fixture, "FILE MOVE CANCELLED") == 2,
                "After Apply the next Commit does B's moves: " + LoggedMoves(fixture)
            );
        }
    }

    // The same with an archive that a stopped run left, and with a rename that was asked for outside a run and whose
    // record change was never saved.
    private static void RunSettleArchiveAndOutsideMove(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "settle-other");
        using (fixture.Storage)
        {
            Dictionary<string, object> archived = CommitDocument(fixture, "SettleArchived"),
                edited = CommitDocument(fixture, "SettleEdited");
            string[] sources = { (string)archived["path"], (string)edited["path"] };
            StartFullRescan(fixture);
            FullRescanListing(fixture);
            string archivedAt = RunMove(fixture, "evidence-batch", sources[0], "archive"),
                editedAt = (string)Rename(fixture, sources[1], OrganizeName("SettleEditedNew"))["renamed"],
                before = ShareSnapshot(fixture);
            Assert(
                HeldBy(fixture, archivedAt) != null
                    && HeldBy(fixture, editedAt) == null
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 2,
                "An archive of a run and a rename outside one wait."
            );
            // A daily Sync ends the run and cancels nothing: the settle step is of a Full Rescan only.
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            fixture.Storage.RunSyncPipeline(fixture.SystemId, "settle-rules", false, null, false);
            Assert(
                Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                    && KeptMoveLines(fixture).Length == 0
                    && !File.Exists(SyncRunFile(fixture))
                    && ShareSnapshot(fixture) == before,
                "A daily Sync cancels no waiting move: " + String.Join(" | ", KeptMoveLines(fixture))
            );
            StartFullRescan(fixture);
            string[] kept = KeptMoveLines(fixture),
                listed = FullRescanListing(fixture);
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && kept.SequenceEqual(
                        sources.Select(source => SettledLine + source).OrderBy(line => line, StringComparer.Ordinal)
                    )
                    && listed.SequenceEqual(sources.OrderBy(path => path, StringComparer.Ordinal))
                    && ShareSnapshot(fixture) == before,
                "A leftover archive and a move queued outside a run are cancelled, and both files are listed where they are: "
                    + String.Join(" | ", kept)
                    + " "
                    + String.Join(", ", listed)
            );
            string[] targets =
            {
                RunMove(fixture, "evidence-batch", sources[0], "archive"),
                RunMove(fixture, "normalize-batch", sources[1], OrganizeName("SettleEditedNew")),
            };
            SaveSyncReview(fixture);
            Dictionary<string, object> open = Publish(fixture);
            PointArtifact(archived, targets[0]);
            PointArtifact(edited, targets[1]);
            ClearSyncReview(fixture);
            Dictionary<string, object> applied = Publish(fixture);
            Assert(
                targets.SequenceEqual(new[] { archivedAt, editedAt })
                    && MoveCount(open, "held") == 2
                    && MoveCount(open, "applied") == 0
                    && MoveCount(applied, "applied") == 2
                    && MoveLines(open) + MoveLines(applied) == ""
                    && ReadOnlyPaths(fixture).SequenceEqual(targets)
                    && sources.All(source => Logged(fixture, SettledLine + source) == 1),
                "Run B holds both moves, and the Commit after Apply does them: " + LoggedMoves(fixture)
            );
        }
    }

    // A move that the working records follow, and the move of a file that no record names, are left as they are and
    // listed at their new names; the settle step asks nothing of the system folder. Archive Preflight in a Full Rescan
    // is not refused either. The next Commit does both moves.
    private static void RunSettleLeavesFollowedMoves(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "settle-followed");
        using (fixture.Storage)
        {
            Dictionary<string, object> followed = CommitDocument(fixture, "SettleFollowed");
            string source = (string)followed["path"],
                loose = AddSharedPdf(fixture, "SettleBare"),
                target = Queue(fixture, source, OrganizeTraining + Path.GetFileName(source), "organize", null),
                looseAt = (string)Organize(fixture, loose, "DTA Training")["organized"];
            PointArtifact(followed, target);
            SaveRecords(fixture);
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)),
                before = ShareSnapshot(fixture);
            string[] touches = Touches(
                () => InvokePrivate(fixture.Storage, "SettleMovesBeforeFullRescan", fixture.SystemId, ""),
                fixture.Shared
            );
            Assert(
                touches.Length == 0
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                    && !KeptMoveLines(fixture).Any(line => line.StartsWith(SettledLine, StringComparison.Ordinal)),
                "The settle step leaves both moves and asks nothing of the system folder: " + String.Join(", ", touches)
            );
            StartFullRescan(fixture);
            string[] listed = FullRescanListing(fixture);
            string preflight = RefusalMessage(() =>
                fixture.Storage.ProcessReworkRetention(fixture.SystemId, "settle-rules", true)
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                preflight == null
                    && listed.SequenceEqual(new[] { target, looseAt }.OrderBy(path => path, StringComparer.Ordinal))
                    && LedgerCount(map) == 2
                    && (string)map[target]["shareSource"] == source
                    && (string)map[looseAt]["shareSource"] == loose
                    && !KeptMoveLines(fixture).Any(line => line.StartsWith(SettledLine, StringComparison.Ordinal))
                    && ShareSnapshot(fixture) == before,
                "A Full Rescan lists a move that the records follow, and one of an unrecorded file, at the new names: "
                    + String.Join(", ", listed)
                    + " "
                    + preflight
            );
            Dictionary<string, object> applied = Publish(fixture);
            Assert(
                MoveCount(applied, "applied") == 2
                    && MoveLines(applied) == ""
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { target })
                    && File.Exists(SharePath(fixture, looseAt)),
                "The next Commit does both moves: " + LoggedMoves(fixture)
            );
        }
    }

    // Working records that cannot be read: nothing is cancelled and the Full Rescan stops, at Archive recovery and at
    // the Sync pipeline. Once they can be read, a settle step that stops between its lines and the map leaves the move
    // waiting, and the next one cancels it with one line.
    private static void RunSettleUnreadableRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "settle-unread");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "SettleUnread");
            string source = (string)artifact["path"],
                target = QueueHeldOrganize(fixture, source, null),
                checksum =
                    (string)InvokePrivate(
                        fixture.Storage,
                        "LocalWorkspaceManifestPath",
                        fixture.Storage.LocalWorkspacePath(fixture.SystemId)
                    ) + ".sha256",
                recorded = File.ReadAllText(checksum);
            ClearSyncReview(fixture);
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Func<string[]> starts = () =>
                new[]
                {
                    RefusalMessage(() => fixture.Storage.RestoreActiveEvidence(fixture.SystemId, NoRecoveryItems)),
                    RefusalMessage(() =>
                        fixture.Storage.RunSyncPipeline(fixture.SystemId, "settle-rules", true, null, false)
                    ),
                };
            File.WriteAllText(checksum, new string('0', 64));
            string[] damaged = starts();
            File.WriteAllText(checksum, recorded);
            string[] locked;
            using (HeldFileLock(checksum.Substring(0, checksum.Length - ".sha256".Length)))
                locked = starts();
            Assert(
                damaged.All(failure =>
                    failure == "InvalidDataException: The local copy failed its SHA-256 integrity check."
                )
                    && locked.All(failure => failure != null && failure.StartsWith("IOException: "))
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                    && !File.Exists(MoveAuditFile(fixture)),
                "With working records that cannot be read nothing is cancelled and the Full Rescan stops: "
                    + String.Join(" | ", damaged.Concat(locked))
            );
            PortableStorage.FailAfterStageForTests = "settle-lines-kept";
            string stopped = RefusalMessage(() =>
                fixture.Storage.RestoreActiveEvidence(fixture.SystemId, NoRecoveryItems)
            );
            PortableStorage.FailAfterStageForTests = null;
            Assert(
                stopped != null
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                    && KeptMoveLines(fixture).SequenceEqual(new[] { SettledLine + source }),
                "A settle step that stops after its line leaves the move waiting: " + stopped
            );
            StartFullRescan(fixture);
            string[] listed = FullRescanListing(fixture);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                listed.SequenceEqual(new[] { source })
                    && !MoveLedgerMap(fixture.Storage, fixture.SystemId).ContainsKey(target)
                    && Logged(fixture, SettledLine + source) == 1
                    && Logged(fixture, "FILE MOVE CANCELLED") == 1
                    && MoveLines(result) == ""
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                    && OrganizationFiles(fixture).SequenceEqual(new[] { source }),
                "The next settle step cancels the move with one line: " + LoggedMoves(fixture)
            );
        }
    }

    // A Commit stopped after it wrote its records with a move done, and the working records were then put back to the
    // old name: the file is at the new name, so the settle step leaves the move as it is. A Commit does not cancel it
    // either (IsMoveOfRecords).
    private static void RunSettleLeavesMoveOfStoppedCommit(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "settle-done");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "SettleDone");
            string source = (string)artifact["path"],
                target = Queue(fixture, source, OrganizeTraining + Path.GetFileName(source), "organize", null);
            PointArtifact(artifact, target);
            PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
            string stopped = CommitFailure(fixture);
            PortableStorage.FailAfterStageForTests = null;
            PointArtifact(artifact, source);
            SaveRecords(fixture);
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            StartFullRescan(fixture);
            Assert(
                stopped != null
                    && File.Exists(SharePath(fixture, target))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { target })
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                    && KeptMoveLines(fixture).Length == 0,
                "A move that a stopped Commit did is not cancelled before a Full Rescan: "
                    + stopped
                    + String.Join(" | ", KeptMoveLines(fixture))
            );
        }
    }

    // Records that name the file at both names of its waiting move: the settle step leaves the move as it is, and
    // Commit leaves it for review.
    private static void RunSettleLeavesMoveNamedAtBothNames(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "settle-both");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "SettleBoth");
            string source = (string)artifact["path"],
                target = Queue(fixture, source, OrganizeTraining + Path.GetFileName(source), "organize", null);
            RecordFile(fixture, target, (string)artifact["sha256"]);
            SaveRecords(fixture);
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            StartFullRescan(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Json.Serialize(map) == entries
                    && (string)map[target]["shareSource"] == source
                    && KeptMoveLines(fixture).Length == 0,
                "A move whose file the records name at both names is not cancelled before a Full Rescan: "
                    + String.Join(" | ", KeptMoveLines(fixture))
            );
        }
    }

    private static string StartFullRescanOf(MoveFixture fixture, string organization)
    {
        ClearSyncReview(fixture);
        return RefusalMessage(() =>
            fixture.Storage.RestoreActiveEvidence(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object> { { "items", new object[0] }, { "organization", organization } }
                    )
                )
            )
        );
    }

    // A Full Rescan of one organization lists only that organization's folder, so it cancels only the leftover moves
    // from or to that folder: it could not ask again for a move anywhere else. The others wait as before. An
    // organization name that is not valid stops the Full Rescan with nothing cancelled.
    private static void RunSettleOneOrganization(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "settle-scope");
        using (fixture.Storage)
        {
            Dictionary<string, object> inside = CommitDocument(fixture, "SettleInside"),
                leaving = CommitDocument(fixture, "SettleLeaving");
            string[] sources = { (string)inside["path"], (string)leaving["path"] };
            string insideAt = QueueHeldOrganize(fixture, sources[0], null),
                leavingAt = Queue(
                    fixture,
                    sources[1],
                    "Organizations/OTH/OTH DoD Cyber Cert/" + Path.GetFileName(sources[1]).Replace("(GOV)", "(OTH)"),
                    "relabel",
                    null
                ),
                entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)),
                before = ShareSnapshot(fixture);
            string invalid = StartFullRescanOf(fixture, "GOV/GOV Archive"),
                elsewhere = StartFullRescanOf(fixture, "ELSE");
            Assert(
                invalid != null
                    && elsewhere == null
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                    && KeptMoveLines(fixture).Length == 0,
                "A Full Rescan of another organization cancels no move: " + invalid + " | " + elsewhere
            );
            ClearSyncReview(fixture);
            Directory.CreateDirectory(SharePath(fixture, "Organizations/OTH"));
            string scoped = RefusalMessage(() =>
                fixture.Storage.RunSyncPipeline(fixture.SystemId, "settle-rules", true, "OTH", false)
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                LedgerCount(map) == 1
                    && (string)map[insideAt]["shareSource"] == sources[0]
                    && !map.ContainsKey(leavingAt)
                    && KeptMoveLines(fixture).SequenceEqual(new[] { SettledLine + sources[1] }),
                "The Sync pipeline of one organization cancels the leftover move to its folder and no other: "
                    + scoped
                    + " "
                    + String.Join(" | ", KeptMoveLines(fixture))
            );
            string own = StartFullRescanOf(fixture, "GOV");
            Assert(
                own == null
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && KeptMoveLines(fixture)
                        .SequenceEqual(
                            sources.Select(source => SettledLine + source).OrderBy(line => line, StringComparer.Ordinal)
                        )
                    && ShareSnapshot(fixture) == before,
                "A Full Rescan of the organization cancels the leftover move in its folder: "
                    + String.Join(" | ", KeptMoveLines(fixture))
            );
        }
    }

    // A move that waits from before the run, with the records at its new name (a rename outside a run that was saved,
    // as the queue of record changes leaves one): the settle step leaves it and the run lists the file at the new name.
    // The run's organize or rename of that file, and a rename back to the old name, are refused for that file and the
    // move stays as it was, so a Commit with the run's review open does the earlier move and no more. The earlier move
    // of a file that no record names is chained, and so is the run's own held move.
    private static void RunSettleRunLeavesEarlierMove(string parent)
    {
        const string refusal =
            "An earlier move of this file still waits for Commit. Commit first, then run Sync again.";
        MoveFixture fixture = NewMoveFixture(parent, "settle-chain");
        using (fixture.Storage)
        {
            Dictionary<string, object> edited = CommitDocument(fixture, "SettleChain"),
                own = CommitDocument(fixture, "SettleOwn");
            string loose = AddSharedPdf(fixture, "SettleChainLoose"),
                source = (string)edited["path"],
                ownSource = (string)own["path"],
                renamed = (string)Rename(fixture, source, OrganizeName("SettleChainNew"))["renamed"],
                looseAt = (string)Organize(fixture, loose, "DTA Training")["organized"];
            PointArtifact(edited, renamed);
            SaveRecords(fixture);
            StartFullRescan(fixture);
            string[] listed = FullRescanListing(fixture);
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            string[] refused = new[]
            {
                RunBatch(fixture, "organize-batch", new[] { renamed, "DTA Training" }),
                RunBatch(fixture, "normalize-batch", new[] { renamed, OrganizeName("SettleChainOther") }),
                RunBatch(fixture, "normalize-batch", new[] { renamed, Path.GetFileName(source) }),
            }
                .Select(outcomes =>
                    Equals(outcomes[0]["ok"], false) ? (string)outcomes[0]["error"] : Json.Serialize(outcomes[0])
                )
                .ToArray();
            Assert(
                listed.SequenceEqual(
                    new[] { looseAt, renamed, ownSource }.OrderBy(path => path, StringComparer.Ordinal)
                )
                    && refused.All(error => error == refusal)
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries,
                "A run does not change the move of a recorded file that waits from before it: "
                    + String.Join(" | ", refused)
                    + " "
                    + String.Join(", ", listed)
            );
            string checksum =
                    (string)InvokePrivate(
                        fixture.Storage,
                        "LocalWorkspaceManifestPath",
                        fixture.Storage.LocalWorkspacePath(fixture.SystemId)
                    ) + ".sha256",
                saved = File.ReadAllText(checksum);
            File.WriteAllText(checksum, new string('0', 64));
            Dictionary<string, object> unread = RunBatch(fixture, "organize-batch", new[] { renamed, "DTA Training" })[
                0
            ];
            File.WriteAllText(checksum, saved);
            Assert(
                Equals(unread["ok"], false)
                    && (string)unread["error"] == refusal
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries,
                "Records that cannot be read may name the file, so the run leaves its earlier move: "
                    + Json.Serialize(unread)
            );
            string looseNew = RunMove(fixture, "normalize-batch", looseAt, ReworkPdfName("SettleChainLooseNew")),
                ownAt = RunMove(fixture, "organize-batch", ownSource, "DTA Training"),
                ownNew = RunMove(fixture, "normalize-batch", ownAt, OrganizeName("SettleOwnNew"));
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                LedgerCount(map) == 3
                    && (string)map[looseNew]["shareSource"] == loose
                    && (string)map[ownNew]["shareSource"] == ownSource
                    && HeldBy(fixture, ownNew) != null
                    && HeldBy(fixture, renamed) == null,
                "The run chains the earlier move of an unrecorded file and its own held move: "
                    + String.Join(", ", map.Keys)
            );
            SaveSyncReview(fixture);
            Dictionary<string, object> open = Publish(fixture);
            Assert(
                MoveCount(open, "held") == 1
                    && MoveCount(open, "applied") == 2
                    && MoveLines(open) == ""
                    && ReadOnlyPaths(fixture)
                        .SequenceEqual(new[] { renamed, ownSource }.OrderBy(path => path, StringComparer.Ordinal))
                    && OrganizationFiles(fixture)
                        .SequenceEqual(
                            new[] { looseNew, renamed, ownSource }.OrderBy(path => path, StringComparer.Ordinal)
                        )
                    && HeldBy(fixture, ownNew) != null,
                "A Commit with the run's review open does the earlier move and leaves the run's own waiting: "
                    + LoggedMoves(fixture)
                    + " "
                    + String.Join(", ", OrganizationFiles(fixture))
            );
        }
    }
}
