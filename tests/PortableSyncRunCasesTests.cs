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
        RunHeldAfterKeptLine(parent);
        RunMovedAfterKeptLine(parent);
        RunMovedBackAfterKeptLine(parent);
        RunHeldOldCopy(parent);
        RunHeldLeftoverCopy(parent);
        RunHeldRecordWithoutHash(parent);
        RunHeldUnarchive(parent);
        RunHeldUnarchiveKeptName(parent, true);
        RunHeldUnarchiveKeptName(parent, false);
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
}
