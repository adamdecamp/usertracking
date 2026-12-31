using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// BG-7 parity (local-first PR 8h): the page records the queued file moves through the launcher's routes before it
// hands the Commit over (app/application/commit-preparation.ts), and the moves themselves run inside PublishWorkspace.
// Each row below makes its moves through the routes as the page's queued moves do, then commits once through the
// foreground PublishWorkspace and once, in a fresh system, through the background job (RunCommitJobOnce); both must
// leave the same records, the same files on the system folder and the same file move audit lines.
// tests/commit-preparation.test.ts runs the same rows on the page's side. The archive-user rows run again where the
// path of the system folder is just short enough for the archive names and where it is one character too long
// (RunShareMoveParityNameFit). The job is also stopped at each move phase and resumed from a restarted launcher. The
// fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class ParityRow
    {
        public string Name;

        // Makes the moves through the routes, changes the system folder where the row says so, and returns what stays
        // open (a lock or a pin) while the Commit runs, or null.
        public Func<MoveFixture, ParityState, IDisposable> Arrange;

        // The lease is lost once the moves are staged.
        public bool LeaseLost;

        // The row's own expectations after the Commit, the same for both kinds of Commit. The action commits again in
        // the same kind.
        public Action<MoveFixture, ParityState, Action> Check;
    }

    private sealed class ParityState
    {
        public readonly Dictionary<string, Dictionary<string, object>> Documents =
            new Dictionary<string, Dictionary<string, object>>();
        public readonly Dictionary<string, string> Sources = new Dictionary<string, string>();

        // The bytes on the system folder of each Document, by SHA-256, so a file can be named by its Document in both
        // systems (each system zips its own copy).
        public readonly Dictionary<string, string> Tags = new Dictionary<string, string>();
        public string Outcome = "";
    }

    internal static void RunShareMoveParity(string parent)
    {
        ParityRow[] rows = ParityRows().Concat(ParityRunRows()).ToArray();
        ParityCompare(parent, rows);
        RunShareMoveParityNameFit(parent, rows);
        RunShareMoveParityJobStops(parent);
    }

    // Runs each row through both kinds of Commit, every run in a system of its own under parent, compares what the
    // runs leave and returns it.
    private static Dictionary<string, string> ParityCompare(string parent, ParityRow[] rows)
    {
        var results = new Dictionary<string, string>();
        foreach (int index in Enumerable.Range(0, rows.Length))
        foreach (bool background in new[] { false, true })
            results[rows[index].Name + (background ? "/job" : "/foreground")] = ParityRun(
                parent,
                rows[index],
                index,
                background
            );
        foreach (ParityRow row in rows)
            Assert(
                results[row.Name + "/job"] == results[row.Name + "/foreground"],
                row.Name
                    + ": the background job leaves what the foreground Commit leaves.\nforeground:\n"
                    + results[row.Name + "/foreground"]
                    + "\njob:\n"
                    + results[row.Name + "/job"]
            );
        Assert(
            results["archive-user-batch/foreground"] == results["archive-user-single/foreground"],
            "archive-user: the evidence batch gives what one Archive call a file gives.\nbatch:\n"
                + results["archive-user-batch/foreground"]
                + "\nsingle:\n"
                + results["archive-user-single/foreground"]
        );
        return results;
    }

    // The id of a parity system: equally long for every row and both kinds of Commit, so that the folders of all the
    // systems have paths of the same length. The launcher fits an archive name to that length: it keeps the path of an
    // archived file within 240 characters and shortens a longer name around a hash of it (FitFilenameForDirectory). The
    // evidence batch and the single Archive route name an archive in the same code, so two systems give a Document
    // the same archive name whenever their folders' paths are equally long; a longer path can shorten a name the
    // shorter one keeps. With ids made from the rows' names the single row's folder was a character longer than the
    // batch row's, and on the CI runner, where that character decided whether the names fit, the comparison of the
    // two rows failed although the launcher was right.
    private static string ParitySystemId(int index, bool background)
    {
        return "share-move-parity-" + index.ToString("00", CultureInfo.InvariantCulture) + (background ? "-bg" : "-fg");
    }

    // A folder under parent in which the folder of a parity system, <the folder>\<system id>-share, has a path of
    // exactly this length.
    private static string ParityParent(string parent, int length)
    {
        int padding = length - parent.Length - 1 - 1 - ParitySystemId(0, false).Length - "-share".Length;
        Assert(
            padding > 0,
            "The test folder's path is too long for a system folder path of " + length + " characters: " + parent
        );
        return Path.Combine(parent, new string('p', padding));
    }

    // The archive-user rows again under system folders whose paths have the two lengths they had on the CI runner
    // when their comparison failed: the longest under which the path of an archived file still fits the launcher's 240
    // characters, so the Documents keep their names in the Archive folder, and one character longer, where the
    // launcher shortens each name. At either length the two routes and both kinds of Commit leave the same names;
    // between the two lengths the names differ, as designed.
    private static void RunShareMoveParityNameFit(string parent, ParityRow[] rows)
    {
        ParityRow[] archives = rows.Where(row => row.Name.StartsWith("archive-user-", StringComparison.Ordinal))
            .ToArray();
        // The archived file: <system folder>\Organizations\GOV\GOV Archive\<the day, ten characters>\<name>.
        string name = Path.GetFileName(DocumentPath("ParityA"));
        int fits = 240 - ("\\Organizations\\GOV\\GOV Archive\\yyyy-MM-dd\\" + name).Length;
        foreach (int length in new[] { fits, fits + 1 })
        {
            string batch = ParityCompare(ParityParent(parent, length), archives)["archive-user-batch/foreground"];
            Assert(
                batch.Contains("/" + name) == (length == fits),
                "archive-user: under a system folder path of "
                    + length
                    + (
                        length == fits
                            ? " characters the Documents keep their names in the Archive folder:\n"
                            : " characters the launcher shortens the Documents' names in the Archive folder:\n"
                    )
                    + batch
            );
        }
    }

    private static Dictionary<string, object> ParityDocument(MoveFixture fixture, ParityState state, string tag)
    {
        Dictionary<string, object> artifact = CommitDocument(fixture, tag);
        string source = (string)artifact["path"];
        state.Documents[tag] = artifact;
        state.Sources[tag] = source;
        state.Tags[Sha256(File.ReadAllBytes(SharePath(fixture, source)))] = tag;
        return artifact;
    }

    // The Archive route as the queued moves call it: the path and the recorded hash.
    private static string ParityArchive(MoveFixture fixture, string path, string sha256)
    {
        Dictionary<string, object> answer = Decode(
            fixture.Storage.ArchiveEvidence(fixture.SystemId, path, "", false, sha256)
        );
        Assert(Equals(answer["queued"], true), "The archive is recorded for Commit: " + Json.Serialize(answer));
        return (string)answer["archived"];
    }

    // archive-user with the evidence batch (archiveArtifactsBatch): one request for all of the user's files.
    private static string[] ParityArchiveBatch(MoveFixture fixture, params Dictionary<string, object>[] artifacts)
    {
        object[] items = artifacts
            .Select(artifact =>
                (object)
                    new Dictionary<string, object>
                    {
                        { "action", "archive" },
                        { "path", artifact["path"] },
                        { "filename", "" },
                        { "rework", false },
                        { "sha256", artifact["sha256"] },
                    }
            )
            .ToArray();
        object[] outcomes = (object[])
            Json.DeserializeObject(
                fixture.Storage.EvidenceActionBatch(
                    fixture.SystemId,
                    Encoding.UTF8.GetBytes(Json.Serialize(items)),
                    () => true
                )
            );
        return outcomes
            .Cast<Dictionary<string, object>>()
            .Select(outcome =>
            {
                Assert(Equals(outcome["ok"], true), "The batch archive is recorded: " + Json.Serialize(outcome));
                var result = (Dictionary<string, object>)outcome["result"];
                Assert(Equals(result["queued"], true), "The batch archive waits for Commit: " + Json.Serialize(result));
                return (string)result["archived"];
            })
            .ToArray();
    }

    private static ParityRow[] ParityRows()
    {
        return new[]
        {
            new ParityRow
            {
                Name = "archive-user-batch",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> first = ParityDocument(fixture, state, "ParityA"),
                        second = ParityDocument(fixture, state, "ParityB");
                    string[] archived = ParityArchiveBatch(fixture, first, second);
                    PointArtifact(first, archived[0]);
                    PointArtifact(second, archived[1]);
                    return null;
                },
                Check = (fixture, state, again) => ParityApplied(fixture, state, "ParityA", "ParityB"),
            },
            new ParityRow
            {
                Name = "archive-user-single",
                Arrange = (fixture, state) =>
                {
                    // Both Documents are committed first, so one Commit applies both moves, as in the batch row.
                    Dictionary<string, object>[] artifacts =
                    {
                        ParityDocument(fixture, state, "ParityA"),
                        ParityDocument(fixture, state, "ParityB"),
                    };
                    foreach (Dictionary<string, object> artifact in artifacts)
                        PointArtifact(
                            artifact,
                            ParityArchive(fixture, (string)artifact["path"], (string)artifact["sha256"])
                        );
                    return null;
                },
                Check = (fixture, state, again) => ParityApplied(fixture, state, "ParityA", "ParityB"),
            },
            // The file is gone from the system folder: before PR 8 the runner reported it and dropped it; now the
            // move is recorded, and the Commit leaves it for review with the records back at the old path.
            new ParityRow
            {
                Name = "missing",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> artifact = ParityDocument(fixture, state, "ParityMissing");
                    string source = (string)artifact["path"];
                    PointArtifact(artifact, ParityArchive(fixture, source, (string)artifact["sha256"]));
                    File.Delete(SharePath(fixture, source));
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    string source = state.Sources["ParityMissing"];
                    Assert(
                        ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                            && ReviewOf(fixture, source) != null
                            && Logged(fixture, "COMMIT FILE MOVE REVIEW: " + source) == 1
                            && ArchiveFiles(fixture).Length == 0,
                        "missing: review, records at the old path, nothing archived: " + ParitySnapshot(fixture, state)
                    );
                },
            },
            // The file is locked on the system folder during the Commit: before PR 8 the runner kept the request;
            // now the Commit leaves the move for review, and Try Again moves it at the next Commit.
            new ParityRow
            {
                Name = "busy",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> artifact = ParityDocument(fixture, state, "ParityBusy");
                    string source = (string)artifact["path"];
                    PointArtifact(artifact, ParityArchive(fixture, source, (string)artifact["sha256"]));
                    return Lock(fixture, source);
                },
                Check = (fixture, state, again) =>
                {
                    string source = state.Sources["ParityBusy"];
                    Dictionary<string, object> review = ReviewOf(fixture, source);
                    Assert(
                        ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                            && review != null
                            && File.Exists(SharePath(fixture, source))
                            && Logged(fixture, "COMMIT FILE MOVE REVIEW: " + source) == 1,
                        "busy: review with the records at the old path: " + ParitySnapshot(fixture, state)
                    );
                    string retried = (string)PostReview(fixture, "retry", source, source)["to"];
                    PointArtifact(state.Documents["ParityBusy"], retried);
                    again();
                    Assert(
                        ReadOnlyPaths(fixture).SequenceEqual(new[] { retried })
                            && File.Exists(SharePath(fixture, retried))
                            && !File.Exists(SharePath(fixture, source)),
                        "busy: Try Again moves the file at the next Commit: " + LoggedMoves(fixture)
                    );
                },
            },
            // Full Access is lost: both kinds of Commit stop before the records file and copy nothing.
            new ParityRow
            {
                Name = "lease-lost",
                LeaseLost = true,
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> artifact = ParityDocument(fixture, state, "ParityLease");
                    PointArtifact(
                        artifact,
                        ParityArchive(fixture, (string)artifact["path"], (string)artifact["sha256"])
                    );
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    string source = state.Sources["ParityLease"];
                    Assert(
                        state.Outcome == "stopped"
                            && ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                            && File.Exists(SharePath(fixture, source))
                            && ArchiveFiles(fixture).Length == 0,
                        "lease-lost: stopped before any copy and the records file: " + state.Outcome
                    );
                },
            },
            // The queued moves run renames before archives: the archive of the renamed file chains onto the waiting
            // rename, so the Commit makes one move.
            new ParityRow
            {
                Name = "record-at-commit-order",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> artifact = ParityDocument(fixture, state, "ParityOrder");
                    string renamed = (string)
                        Relabel(
                            fixture,
                            (string)artifact["path"],
                            "GOV",
                            RelabeledName("Ord", "GOV"),
                            (string)artifact["sha256"]
                        )["path"];
                    PointArtifact(artifact, ParityArchive(fixture, renamed, (string)artifact["sha256"]));
                    Assert(
                        LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1,
                        "The archive chains onto the rename: one waiting move."
                    );
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    ParityApplied(fixture, state, "ParityOrder");
                    Assert(
                        ReadOnlyPaths(fixture).Single().Contains("_Ord_")
                            && ArchiveFiles(fixture).Single().Contains("_Ord_"),
                        "The renamed name is the one archived: " + ParitySnapshot(fixture, state)
                    );
                },
            },
            // restore-saar: the relabel route with no hash (the launcher finds it); whether a restore is needed and
            // how the SAAR kind is spelled are decided on the page's side.
            new ParityRow
            {
                Name = "restore-saar",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> artifact = ParityDocument(fixture, state, "ParityRestore");
                    Dictionary<string, object> answer = Relabel(
                        fixture,
                        (string)artifact["path"],
                        "GOV",
                        RelabeledName("ParityRestored", "GOV"),
                        null
                    );
                    Assert(
                        Equals(answer["queued"], true) && (string)answer["sha256"] == (string)artifact["sha256"],
                        "The restore is recorded with the recorded hash: " + Json.Serialize(answer)
                    );
                    PointArtifact(artifact, (string)answer["path"]);
                    return null;
                },
                Check = (fixture, state, again) => ParityApplied(fixture, state, "ParityRestore"),
            },
            // Archive recovery of a Full Rescan (PortableRestoreActiveQueue.cs): the record names the place the
            // archived file goes back to, or the archived file until Apply.
            new ParityRow
            {
                Name = "restore-active",
                Arrange = (fixture, state) =>
                {
                    foreach (string tag in new[] { "ParityBack", "ParityFound" })
                    {
                        state.Sources[tag] = RestoreArchive + OrganizeName(tag);
                        string sha256 = Sha256(AddSharedFile(fixture, state.Sources[tag], "restore " + tag));
                        state.Tags[sha256] = tag;
                        state.Documents[tag] = RecordFile(
                            fixture,
                            tag == "ParityBack" ? OrganizeCyber + OrganizeName(tag) : state.Sources[tag],
                            sha256
                        );
                    }
                    Publish(fixture);
                    StartFullRescan(fixture);
                    foreach (Dictionary<string, object> artifact in fixture.Artifacts)
                    {
                        string path = (string)artifact["path"],
                            name = Path.GetFileName(path);
                        Dictionary<string, object> answer = RecoverActive(fixture, path, name);
                        Assert(
                            IsQueuedRestore(answer, RestoreArchive + name, OrganizeCyber + name),
                            "The restore waits for Commit: " + Json.Serialize(answer)
                        );
                        PointArtifact(artifact, OrganizeCyber + name);
                    }
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    ParityApplied(fixture, state, "ParityBack");
                    ParityApplied(fixture, state, "ParityFound");
                },
            },
            // Files no record names: one is organized in the batch a Sync sends, one renamed. Both kinds of Commit
            // apply the moves with neither name in the records.
            new ParityRow
            {
                Name = "unrecorded-organize",
                Arrange = (fixture, state) =>
                {
                    ParityDocument(fixture, state, "ParityRecorded");
                    foreach (string tag in new[] { "ParityLoose", "ParityOther" })
                    {
                        state.Sources[tag] = OrganizeCyber + OrganizeName(tag);
                        state.Tags[Sha256(AddSharedFile(fixture, state.Sources[tag], "unrecorded " + tag))] = tag;
                    }
                    Dictionary<string, object> organized = OrganizeBatchItem(
                            fixture,
                            state.Sources["ParityLoose"],
                            "DTA Training"
                        ),
                        renamed = NormalizeBatchItem(
                            fixture,
                            state.Sources["ParityOther"],
                            OrganizeName("ParityRenamed")
                        );
                    Assert(
                        Equals(organized["queued"], true) && Equals(renamed["queued"], true),
                        "Both moves are recorded for Commit: " + Json.Serialize(new object[] { organized, renamed })
                    );
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    string snapshot = ParitySnapshot(fixture, state);
                    Assert(
                        ReadOnlyPaths(fixture).SequenceEqual(new[] { state.Sources["ParityRecorded"] })
                            && snapshot.Contains(
                                "file " + OrganizeTraining + OrganizeName("ParityLoose") + " = ParityLoose"
                            )
                            && snapshot.Contains(
                                "file " + OrganizeCyber + OrganizeName("ParityRenamed") + " = ParityOther"
                            )
                            && !File.Exists(SharePath(fixture, state.Sources["ParityLoose"]))
                            && !File.Exists(SharePath(fixture, state.Sources["ParityOther"]))
                            && Logged(fixture, "COMMIT FILE MOVES APPLIED: 2 ") == 1
                            && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                        "unrecorded-organize: both files moved, the records unchanged: " + snapshot
                    );
                },
            },
            // Files that Rework drops from the records: a PDF, renamed at Commit, and a ZIP whose relabel waited, which
            // goes on to its new name. Both kinds of Commit apply the moves with neither name in the records.
            new ParityRow
            {
                Name = "rework-pdf",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> zip = ParityDocument(fixture, state, "ParityZip"),
                        pdf = RecordFile(
                            fixture,
                            AddSharedPdf(fixture, "ParityPdf"),
                            Sha256(TaggedPdf("rework ParityPdf"))
                        );
                    state.Sources["ParityPdf"] = (string)pdf["path"];
                    state.Tags[(string)pdf["sha256"]] = "ParityPdf";
                    Publish(fixture);
                    string relabeled = (string)
                        Relabel(fixture, state.Sources["ParityZip"], "GOV", RelabeledName("ParityMoved", "GOV"), null)[
                            "path"
                        ];
                    Assert(
                        IsQueuedRework(
                            ReworkBatch(fixture, state.Sources["ParityPdf"], false),
                            ReworkMarked("ParityPdf")
                        ) && Equals(ReworkBatch(fixture, relabeled, false)["extracted"], true),
                        "Both files are reworked for Commit."
                    );
                    fixture.Artifacts.Clear();
                    SaveRecords(fixture);
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    string snapshot = ParitySnapshot(fixture, state);
                    Assert(
                        ReadOnlyPaths(fixture).Length == 0
                            && snapshot.Contains("file " + ReworkMarked("ParityPdf") + " = ParityPdf")
                            && snapshot.Contains(
                                "file " + OrganizeCyber + RelabeledName("ParityMoved", "GOV") + " = ParityZip"
                            )
                            && state.Sources.Values.All(source => !File.Exists(SharePath(fixture, source)))
                            && Logged(fixture, "COMMIT FILE MOVES APPLIED: 2 ") == 1
                            && Logged(fixture, "COMMIT FILE MOVE REVIEW: ") == 0
                            && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                        "rework-pdf: both files moved with no record: " + snapshot
                    );
                },
            },
            // A Commit while the Sync review of a Full Rescan run is open: the run's organize waits with its record at the
            // old name, another move is done, and once the review is cleared the next Commit cancels the organize. The same
            // with a stop in between is held-stop-rerun (PortableSyncRunCasesTests.cs).
            new ParityRow
            {
                Name = "held",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> held = ParityDocument(fixture, state, "ParityHeld"),
                        moved = ParityDocument(fixture, state, "ParityBeside");
                    PointArtifact(moved, ParityArchive(fixture, (string)moved["path"], (string)moved["sha256"]));
                    QueueHeldOrganize(fixture, (string)held["path"], (string)held["sha256"]);
                    SaveSyncReview(fixture);
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    string source = state.Sources["ParityHeld"];
                    Assert(
                        WaitsHeld(fixture, source, OrganizeTraining + Path.GetFileName(source))
                            && ReadOnlyPaths(fixture).Contains(source)
                            && ArchiveFiles(fixture).Length == 1
                            && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == 1
                            && Logged(fixture, "COMMIT FILE MOVE ") == 0,
                        "held: the run's move waits, the other is done: " + ParitySnapshot(fixture, state)
                    );
                    ClearSyncReview(fixture);
                    again();
                    Assert(
                        LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                            && File.Exists(SharePath(fixture, source))
                            && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name " + source) == 1,
                        "held: cancelled once the review is cleared: " + ParitySnapshot(fixture, state)
                    );
                },
            },
            // A released file (archive-file, with the hash its release kept) and a deleted user's file
            // (archive-deleted-user, no hash): no record names either; the deleted user's old copy cannot be removed
            // (pinned), so it waits as an old copy for the next Commit.
            new ParityRow
            {
                Name = "released-and-deleted",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> released = ParityDocument(fixture, state, "ParityReleased"),
                        deleted = ParityDocument(fixture, state, "ParityDeleted");
                    fixture.Artifacts.Remove(released);
                    fixture.Artifacts.Remove(deleted);
                    // As the page saves the user records before the queued moves run.
                    fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
                    ParityArchive(fixture, (string)released["path"], (string)released["sha256"]);
                    ParityArchive(fixture, (string)deleted["path"], null);
                    return Pin(fixture, (string)deleted["path"]);
                },
                Check = (fixture, state, again) =>
                {
                    string releasedSource = state.Sources["ParityReleased"],
                        deletedSource = state.Sources["ParityDeleted"];
                    var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                    Assert(
                        ReadOnlyPaths(fixture).Length == 0
                            && ArchiveFiles(fixture).Length == 2
                            && !File.Exists(SharePath(fixture, releasedSource))
                            && File.Exists(SharePath(fixture, deletedSource))
                            && map.Values.Count(entry =>
                                entry.ContainsKey("retireSource") && (string)entry["retireSource"] == deletedSource
                            ) == 1
                            && LedgerCount(map) == 0,
                        "released-and-deleted: both archived, the pinned old copy waits for the next Commit: "
                            + LoggedMoves(fixture)
                    );
                },
            },
        };
    }

    // Every named Document is at its archived or renamed path, and its old copy is gone.
    private static void ParityApplied(MoveFixture fixture, ParityState state, params string[] tags)
    {
        string[] records = ReadOnlyPaths(fixture);
        foreach (string tag in tags)
        {
            string target = (string)state.Documents[tag]["path"],
                source = state.Sources[tag];
            Assert(
                records.Contains(target)
                    && File.Exists(SharePath(fixture, target))
                    && !File.Exists(SharePath(fixture, source))
                    && state.Tags[Sha256(File.ReadAllBytes(SharePath(fixture, target)))] == tag,
                tag + ": moved with its own bytes and its old copy removed: " + LoggedMoves(fixture)
            );
        }
        Assert(LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0, "No move waits after the Commit.");
    }

    private static string ParityRun(string parent, ParityRow row, int index, bool background)
    {
        MoveFixture fixture = NewMoveFixture(parent, ParitySystemId(index, background));
        var state = new ParityState();
        try
        {
            IDisposable held = row.Arrange(fixture, state);
            try
            {
                state.Outcome = ParityCommit(fixture, background, row.LeaseLost);
            }
            finally
            {
                if (held != null)
                    held.Dispose();
            }
            string snapshot = ParitySnapshot(fixture, state);
            row.Check(
                fixture,
                state,
                () =>
                {
                    string outcome = ParityCommit(fixture, background, false);
                    Assert(outcome == "completed", row.Name + ": the next Commit completes: " + outcome);
                }
            );
            return snapshot + "\nafter:\n" + ParitySnapshot(fixture, state);
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // One Commit of the fixture's records: "completed", "stopped" (Full Access lost) or the failure.
    private static string ParityCommit(MoveFixture fixture, bool background, bool loseLease)
    {
        bool lost = false;
        if (loseLease)
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage != "moves-staging" || lost)
                    return;
                lost = true;
                ParityMoveFence(fixture);
            };
        try
        {
            if (!background)
            {
                // As the workspace-publish route calls it; with the lease check the lease-lost row needs.
                string failure = RefusalMessage(() =>
                {
                    if (loseLease)
                        fixture.Storage.PublishWorkspace(fixture.SystemId, MoveRequest(fixture), () => !lost);
                    else
                        fixture.Storage.PublishWorkspace(fixture.SystemId, MoveRequest(fixture));
                });
                return failure == null ? "completed"
                    : failure.StartsWith("PublicationLeaseLostException", StringComparison.Ordinal) ? "stopped"
                    : failure;
            }
            // The page holds Full Access before it hands the Commit over (again after an earlier job released it).
            Assert(
                fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session"),
                "The page holds Full Access before the hand-off."
            );
            HandToJob(fixture);
            PortableStorage.CommitJobRunResult run = fixture.Storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock)
            );
            return run.Outcome == PortableStorage.CommitJobRunOutcome.Completed ? "completed"
                : run.Outcome == PortableStorage.CommitJobRunOutcome.Stopped ? "stopped"
                : run.Outcome + ": " + run.Message;
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
        }
    }

    // Another computer takes Full Access: the fence moves to its session.
    private static void ParityMoveFence(MoveFixture fixture)
    {
        string path = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json");
        var fence = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(path));
        fence["generation"] = Convert.ToInt64(fence["generation"]) + 1;
        fence["sessionId"] = "other-workstation-session";
        fence["actor"] = "DOMAIN\\other";
        fence["computer"] = "WORKSTATION-02";
        File.WriteAllText(path, Json.Serialize(fence));
    }

    // The records Read-Only sees, every file under Organizations/ on the system folder (named by its Document), and the
    // file move audit lines without their identifiers. The folders of the systems that are compared have paths of the
    // same length (ParitySystemId), so a line cut short is cut at the same place.
    private static string ParitySnapshot(MoveFixture fixture, ParityState state)
    {
        var lines = new List<string>();
        lines.AddRange(
            ReadOnlyPaths(fixture).OrderBy(path => path, StringComparer.Ordinal).Select(path => "record " + path)
        );
        string organizations = Path.Combine(fixture.Shared, "Organizations");
        foreach (
            string file in Directory
                .GetFiles(organizations, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
        )
        {
            string tag;
            lines.Add(
                "file "
                    + file.Substring(fixture.Shared.Length + 1).Replace(Path.DirectorySeparatorChar, '/')
                    + " = "
                    + (state.Tags.TryGetValue(Sha256(File.ReadAllBytes(file)), out tag) ? tag : "other")
            );
        }
        lines.AddRange(
            AuditActions(fixture)
                .Where(action => action.StartsWith("COMMIT FILE MOVE", StringComparison.Ordinal))
                .Select(action =>
                {
                    int marker = action.LastIndexOf("; line ", StringComparison.Ordinal);
                    // A copy error names the file by its full path, which differs between the two systems.
                    return "audit "
                        + (marker < 0 ? action : action.Substring(0, marker)).Replace(
                            fixture.Shared,
                            "<system folder>"
                        );
                })
        );
        return String.Join("\n", lines);
    }

    // The job stopped at each move phase, then resumed by a restarted launcher, as after a power loss: the records file
    // names the archived path once, the old copy is removed, the file holds its own bytes, and the COMMIT line and the
    // applied line are written once.
    private static void RunShareMoveParityJobStops(string parent)
    {
        string[] stages =
        {
            "moves-staging",
            "move-copy",
            "publication-prepared",
            "publication-manifest-committed",
            // The names file is written before the old copies go; the APPLIED line is kept before the map write.
            "move-names-kept",
            "move-retire",
            "move-lines-kept",
            "move-retire-map-written",
            "publication-local-finalize",
        };
        MoveFixture fixture = NewMoveFixture(parent, "share-move-parity-stops");
        string cache = Path.Combine(parent, fixture.SystemId, "mappings.json");
        try
        {
            for (int index = 0; index < stages.Length; index++)
            {
                string stage = stages[index];
                Dictionary<string, object> artifact = CommitDocument(fixture, "ParityStop" + (char)('A' + index));
                string source = (string)artifact["path"];
                byte[] committed = File.ReadAllBytes(SharePath(fixture, source));
                string archived = ParityArchive(fixture, source, (string)artifact["sha256"]);
                PointArtifact(artifact, archived);
                // A new local Document in the same Commit, so the local completion step runs too.
                AddLocalDocument(fixture, "ParityNew" + (char)('A' + index));
                int appliedBefore = Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 "),
                    commitsBefore = Logged(fixture, "COMMIT LOCAL WORKSPACE: ");
                HandToJob(fixture);
                PortableStorage.CommitJobRunResult first;
                PortableStorage.FailAfterStageForTests = stage;
                try
                {
                    first = fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
                }
                finally
                {
                    PortableStorage.FailAfterStageForTests = null;
                }
                fixture.Storage.Dispose();
                fixture.Storage = new PortableStorage("DOMAIN\\" + fixture.SystemId, cache);
                fixture.Storage.Map(fixture.SystemId, fixture.Shared);
                PortableStorage.CommitJobRunResult second = fixture.Storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock.AddHours(1))
                );
                Assert(
                    first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && second.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && ReadOnlyPaths(fixture).Count(path => path == archived) == 1
                        && !ReadOnlyPaths(fixture).Contains(source)
                        && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(committed)
                        && !File.Exists(SharePath(fixture, source))
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == appliedBefore + 1
                        && Logged(fixture, "COMMIT LOCAL WORKSPACE: ") == commitsBefore + 1,
                    stage
                        + ": the job stopped there resumes after a restart and finishes the move once: "
                        + first.Outcome
                        + " "
                        + first.Message
                        + " / "
                        + second.Outcome
                        + " "
                        + second.Message
                        + " / "
                        + LoggedMoves(fixture)
                );
                Assert(
                    fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session"),
                    "The page takes Full Access again after the job."
                );
            }
            // A job file an older release left in the reserved queued-moves phase still loads and runs from the lease.
            Dictionary<string, object> old = CommitDocument(fixture, "ParityOldPhase");
            string oldSource = (string)old["path"];
            PointArtifact(old, ParityArchive(fixture, oldSource, (string)old["sha256"]));
            HandToJob(fixture);
            PortableStorage.CommitJob job = fixture.Storage.LoadCommitJob(fixture.SystemId).Job;
            job.Phase = "queued-moves";
            InvokePrivate(fixture.Storage, "SaveCommitJob", job);
            var phases = new List<string>();
            PortableStorage.BeforeCommitJobPublishForTests = id =>
                phases.Add(fixture.Storage.LoadCommitJob(id).Job.Phase);
            PortableStorage.CommitJobRunResult resumed;
            try
            {
                resumed = fixture.Storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
            }
            Assert(
                resumed.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && phases.SequenceEqual(new[] { "publish" })
                    && ReadOnlyPaths(fixture).Contains((string)old["path"])
                    && !File.Exists(SharePath(fixture, oldSource)),
                "A job saved in queued-moves completes through the publish step: "
                    + resumed.Outcome
                    + " "
                    + resumed.Message
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }
}
