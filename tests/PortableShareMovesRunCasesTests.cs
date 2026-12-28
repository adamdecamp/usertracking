using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// The moves of a Full Rescan run (PortableShareMovesRunTests.cs), the harder cases: a batch with files that are refused
// and one that the launcher is killed in, a move that Try Again retries while a run's review is open, a stored file
// whose local ZIP still waits, a local file at a listed path, and a file in an older layout. All names and files are
// synthetic.
internal static partial class PortableStorageTests
{
    // Commit stored a local ZIP and could not finish it, so the file still waits (RefuseMoveOfWaitingLocalZip). In a run
    // every move and the Rework of the stored file are refused as outside one, and the next Commit finishes.
    private static void RunMovesWhileLocalZipWaits(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-wait");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string stored = DocumentPath("Wait");
            AddRootZip(fixture, Path.GetFileName(stored), "own Wait", 7, "DoD Cyber Cert");
            PortableStorage.FailAfterStageForTests = "commit-completion-map-written";
            Publish(fixture);
            ReopenOlderCommit(fixture);
            string before = ShareSnapshot(fixture),
                map = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)),
                relabel = RefusalMessage(() =>
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        stored,
                        "GOV",
                        "DoD Cyber Cert",
                        OrganizeName("Moved"),
                        HashOf(fixture.Artifacts[1]),
                        true
                    )
                );
            string[] refusals = RunBatch(
                    fixture,
                    "evidence-batch",
                    new[] { stored, "archive" },
                    new[] { stored, "rework" }
                )
                .Concat(RunBatch(fixture, "organize-batch", new[] { stored, "DTA Training" }))
                .Concat(RunBatch(fixture, "normalize-batch", new[] { stored, OrganizeName("Moved") }))
                .Select(outcome => "InvalidDataException: " + (outcome.ContainsKey("error") ? outcome["error"] : ""))
                .Concat(new[] { relabel })
                .ToArray();
            bool unchanged =
                ShareSnapshot(fixture) == before
                && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == map;
            string finished = RefusalMessage(() => Publish(fixture));
            Dictionary<string, object> queued = RunResult(
                RunBatch(fixture, "organize-batch", new[] { stored, "DTA Training" })[0]
            );
            Assert(
                refusals.All(refusal => refusal == WaitingLocalZipRefusal)
                    && unchanged
                    && finished == null
                    && Equals(queued["queued"], true),
                "A stored file whose local ZIP still waits is not moved in a run: "
                    + String.Join(" | ", refusals)
                    + " | "
                    + finished
                    + Json.Serialize(queued)
            );
        }
    }

    // A move left for review, whose line could not be written, is tried again while the review of a run is open. It is
    // not one of the run's moves: it has no hold, so the next Commit decides it, and the line of the earlier review
    // goes. follows: the page pointed the record at the new name.
    private static void RunRetryWhileReviewIsOpen(string parent, bool follows)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-retry" + (follows ? "" : "-not"));
        using (fixture.Storage)
        {
            Dictionary<string, object> own = CommitDocument(fixture, "RunRetry"),
                other = CommitDocument(fixture, "RunOther");
            string source = (string)own["path"],
                target = (string)Organize(fixture, source, "DTA Training")["organized"];
            PointArtifact(own, target);
            AddLocalDocument(fixture, "RunRetryEvidence");
            PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
            using (Lock(fixture, source))
                CommitFailure(fixture);
            Assert(ReviewOf(fixture, source) != null, "The locked file is left for review.");
            // The run has a move of its own.
            string held = (string)
                RunResult(RunBatch(fixture, "organize-batch", new[] { (string)other["path"], "DTA Training" })[0])[
                    "organized"
                ];
            SaveSyncReview(fixture);
            PostReview(fixture, "retry", source, source);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            PointArtifact(own, follows ? target : source);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                !map[target].ContainsKey(HeldField)
                    && map[held].ContainsKey(HeldField)
                    && MoveCount(result, "held") == 1
                    && MoveCount(result, "applied") == (follows ? 1 : 0)
                    && Logged(fixture, "COMMIT FILE MOVE REVIEW: ") == 0
                    && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name " + source) == (follows ? 0 : 1)
                    && File.Exists(SharePath(fixture, follows ? target : source))
                    && WaitsHeld(fixture, (string)other["path"], held),
                "Try Again in an open review is decided by the next Commit, with one line: "
                    + Json.Serialize(map[target])
                    + LoggedMoves(fixture)
            );
        }
    }

    // One batch with a PDF over the evidence limit, a path that is too long, and files that are fine around them: the
    // two are refused in words, the others are queued, and no entry the map had before changes.
    private static void RunBatchWithRefusedFiles(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-batch");
        using (fixture.Storage)
        {
            string kept = (string)CommitDocument(fixture, "RunKept")["path"],
                first = AddSharedPdf(fixture, "RunFirst"),
                large = AddSharedPdf(fixture, "RunLarge"),
                last = AddSharedPdf(fixture, "RunLast"),
                end = AddSharedPdf(fixture, "RunEnd"),
                longName =
                    OrganizeCyber + PathLengthName(fixture.Shared.Length, OrganizeCyber, 259, "DoD_Cyber_Cert", ".pdf"),
                waiting = (string)Organize(fixture, AddSharedPdf(fixture, "RunWaiting"), "DTA Training")["organized"];
            using (var file = new FileStream(SharePath(fixture, large), FileMode.Open))
                file.SetLength(110L * 1024 * 1024 + 1);
            File.WriteAllBytes(SharePath(fixture, longName), TaggedPdf("run long"));
            var before = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            string share = String.Join("|", OrganizationFiles(fixture));
            Dictionary<string, object>[] outcomes = RunBatch(
                    fixture,
                    "evidence-batch",
                    new[] { first, "rework" },
                    new[] { large, "rework" },
                    new[] { last, "rework" }
                )
                .Concat(
                    RunBatch(
                        fixture,
                        "organize-batch",
                        new[] { large, "DTA Training" },
                        new[] { longName, "Privileged User Training" },
                        new[] { end, "DTA Training" }
                    )
                )
                .ToArray();
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            string[] errors = outcomes
                .Select(outcome => outcome.ContainsKey("error") ? (string)outcome["error"] : "")
                .ToArray();
            Assert(
                errors[0] + errors[2] + errors[5] == ""
                    && errors[1] == "The file exceeds the 100 MB evidence limit, so a Commit cannot move it."
                    && errors[3] == "The requested file exceeds its size limit."
                    && errors[4].Contains("too long")
                    && LedgerCount(map) == 4
                    && new[] { kept, waiting }.All(path => Json.Serialize(map[path]) == Json.Serialize(before[path]))
                    && String.Join("|", OrganizationFiles(fixture)) == share,
                "A file that is refused leaves the rest of its batch as it is: "
                    + String.Join(" | ", errors)
                    + " "
                    + Json.Serialize(map)
            );
        }
    }

    // The launcher is killed in a batch: the first file's move waits in the ledger, the second is a local file that had
    // just been renamed, and the third was not reached. After a restart nothing is lost: the first move waits, the local
    // file is there once, under its new name, and the same batch queues the rest.
    private static void RunBatchKilled(string parent)
    {
        string live = Path.Combine(parent, "smrun-kill"),
            killed = live + "-kept";
        MoveFixture fixture = NewMoveFixture(live, "smrun-k");
        try
        {
            string first = AddSharedPdf(fixture, "KillFirst"),
                last = AddSharedPdf(fixture, "KillLast"),
                local = "Organizations/GOV/" + ReworkPdfName("KillLocal"),
                localAt = "Organizations/GOV/" + ReworkPdfName("KillLocal2");
            Publish(fixture);
            File.WriteAllBytes(LocalOrganizationFile(fixture, local), TaggedPdf("kill local"));
            string before = ShareSnapshot(fixture);
            string[][] items =
            {
                new[] { first, ReworkPdfName("KillFirst2") },
                new[] { local, Path.GetFileName(localAt) },
                new[] { last, ReworkPdfName("KillLast2") },
            };
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage == "rename-move" && !Directory.Exists(killed))
                    SweepCopy(live, killed);
            };
            try
            {
                RunBatch(fixture, "normalize-batch", items);
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
            }
            Assert(Directory.Exists(killed), "The batch reaches the local file.");
            fixture.Storage.Dispose();
            SweepDelete(live);
            Directory.Move(killed, live);
            fixture.Storage = SweepOpen(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                LedgerCount(map) == 1
                    && map.ContainsKey(OrganizeCyber + ReworkPdfName("KillFirst2"))
                    && ShareSnapshot(fixture) == before,
                "The move made before the stop is in the map: " + Json.Serialize(map)
            );
            Dictionary<string, object>[] again = RunBatch(fixture, "normalize-batch", items);
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            byte[][] kept = Directory
                .GetFiles(
                    LocalOrganizationFile(fixture, "Organizations/GOV"),
                    "*KillLocal*",
                    SearchOption.AllDirectories
                )
                .Select(File.ReadAllBytes)
                .ToArray();
            Assert(
                Equals(again[0]["ok"], true)
                    && Equals(again[2]["ok"], true)
                    && LedgerCount(map) == 2
                    && map.ContainsKey(OrganizeCyber + ReworkPdfName("KillLast2"))
                    && kept.Length == 1
                    && kept[0].SequenceEqual(TaggedPdf("kill local"))
                    && fixture
                        .Storage.ReadRelativeFile(fixture.SystemId, localAt)
                        .SequenceEqual(TaggedPdf("kill local"))
                    && ShareSnapshot(fixture) == before,
                "The same batch after the restart queues the rest, and the local file is there once: "
                    + Json.Serialize(again)
                    + Json.Serialize(map)
            );
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // A new file of the local copy has the path of a file that a Full Rescan listed on the system folder. The routes
    // mean the local one, in a run as outside it: it is organized in the local copy, nothing is queued, so the page
    // points no record, and the listed file stays.
    private static void RunLocalFileAtListedPath(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-local");
        using (fixture.Storage)
        {
            string path = "Organizations/GOV/" + ReworkPdfName("RunLocal");
            AddSharedPdf(fixture, "RunLocal", path);
            Publish(fixture);
            fixture.Storage.RunSyncPipeline(fixture.SystemId, "run-rules", true, null, false);
            File.WriteAllBytes(LocalOrganizationFile(fixture, path), TaggedPdf("the local one"));
            string before = ShareSnapshot(fixture);
            Dictionary<string, object> answer = RunResult(
                RunBatch(fixture, "organize-batch", new[] { path, "DoD Cyber Cert" })[0]
            );
            string at = (string)answer["organized"];
            Assert(
                at == OrganizeCyber + Path.GetFileName(path)
                    && !answer.ContainsKey("queued")
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, at).SequenceEqual(TaggedPdf("the local one"))
                    && ShareSnapshot(fixture) == before,
                "A local file at the listed path is the one that is organized: " + Json.Serialize(answer)
            );
        }
    }

    // A file in an older layout is still relabeled at once. A name the ledger holds, which no file has yet, is a
    // collision, in a run and outside one, and the file stays. A free name is taken.
    private static void RunOlderLayoutOntoHeldName(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-old");
        using (fixture.Storage)
        {
            Dictionary<string, object> own = CommitDocument(fixture, "OldLayoutOwn");
            string held = OrganizeName("OldLayoutHeld"),
                older = "User Evidence/GOV/" + OrganizeName("OldLayout");
            byte[] bytes = AddSharedFile(fixture, older, "older layout");
            RunResult(RunBatch(fixture, "normalize-batch", new[] { (string)own["path"], held })[0]);
            Func<string, bool, Dictionary<string, object>> relabel = (name, inRun) =>
                Decode(
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        older,
                        "GOV",
                        "DoD Cyber Cert",
                        name,
                        Sha256(bytes),
                        inRun
                    )
                );
            Dictionary<string, object>[] clashes = { relabel(held, true), relabel(held, false) };
            bool stays =
                File.Exists(SharePath(fixture, older)) && !File.Exists(SharePath(fixture, OrganizeCyber + held));
            Dictionary<string, object> moved = relabel(OrganizeName("OldLayoutFree"), true);
            Assert(
                clashes.All(answer =>
                    Equals(answer["collision"], true) && (string)answer["existing"] == OrganizeCyber + held
                )
                    && stays
                    && !moved.ContainsKey("queued")
                    && File.ReadAllBytes(SharePath(fixture, (string)moved["path"])).SequenceEqual(bytes)
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1,
                "A file in an older layout is not moved onto the new name of a waiting move: "
                    + Json.Serialize(clashes)
                    + Json.Serialize(moved)
            );
        }
    }

    // Parity rows (PortableShareMovesParityTests.cs) of a Full Rescan run, for both kinds of Commit.
    // run-applied: an organize of the scan, and a rename, an archive and a matched user's relabel of Apply, with the
    // records saved and the review cleared. run-unapplied: the run stopped, so no review holds its moves: that of a
    // recorded file is cancelled, and a file no record names is moved. run-keep-incoming: the other file of a collision
    // is archived and dropped from the records; the kept one is recorded where it is, and gets the name after the
    // Commit.
    private static ParityRow[] ParityRunRows()
    {
        return new[]
        {
            new ParityRow
            {
                Name = "run-applied",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> organized = ParityDocument(fixture, state, "ParityRunA"),
                        renamed = ParityDocument(fixture, state, "ParityRunB"),
                        archived = ParityDocument(fixture, state, "ParityRunC"),
                        relabeled = ParityDocument(fixture, state, "ParityRunD");
                    PointArtifact(
                        organized,
                        (string)
                            RunResult(
                                RunBatch(
                                    fixture,
                                    "organize-batch",
                                    new[] { (string)organized["path"], "DTA Training" }
                                )[0]
                            )["organized"]
                    );
                    PointArtifact(
                        renamed,
                        (string)
                            RunResult(
                                RunBatch(
                                    fixture,
                                    "normalize-batch",
                                    new[] { (string)renamed["path"], OrganizeName("ParityRunB2") }
                                )[0]
                            )["renamed"]
                    );
                    SaveSyncReview(fixture);
                    PointArtifact(
                        archived,
                        (string)
                            RunResult(
                                RunBatch(fixture, "evidence-batch", new[] { (string)archived["path"], "archive" })[0]
                            )["archived"]
                    );
                    PointArtifact(
                        relabeled,
                        (string)
                            Decode(
                                fixture.Storage.RelabelUserEvidence(
                                    fixture.SystemId,
                                    (string)relabeled["path"],
                                    "GOV",
                                    "DoD Cyber Cert",
                                    OrganizeName("ParityRunD2"),
                                    (string)relabeled["sha256"],
                                    true
                                )
                            )["path"]
                    );
                    SaveRecords(fixture);
                    ClearSyncReview(fixture);
                    return null;
                },
                Check = (fixture, state, again) =>
                    ParityApplied(fixture, state, "ParityRunA", "ParityRunB", "ParityRunC", "ParityRunD"),
            },
            new ParityRow
            {
                Name = "run-unapplied",
                Arrange = (fixture, state) =>
                {
                    string source = (string)ParityDocument(fixture, state, "ParityRunLeft")["path"],
                        loose = OrganizeCyber + OrganizeName("ParityRunLoose");
                    state.Sources["ParityRunLoose"] = loose;
                    state.Tags[Sha256(AddSharedFile(fixture, loose, "parity run loose"))] = "ParityRunLoose";
                    foreach (
                        Dictionary<string, object> outcome in RunBatch(
                            fixture,
                            "organize-batch",
                            new[] { source, "DTA Training" },
                            new[] { loose, "DTA Training" }
                        )
                    )
                        Assert(Equals(RunResult(outcome)["queued"], true), "The moves of the run wait.");
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    string source = state.Sources["ParityRunLeft"],
                        loose = state.Sources["ParityRunLoose"];
                    Assert(
                        ReadOnlyPaths(fixture).Contains(source)
                            && File.Exists(SharePath(fixture, source))
                            && !File.Exists(SharePath(fixture, OrganizeTraining + Path.GetFileName(source)))
                            && !File.Exists(SharePath(fixture, loose))
                            && File.Exists(SharePath(fixture, OrganizeTraining + Path.GetFileName(loose)))
                            && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name " + source) == 1
                            && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == 1
                            && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                        "run-unapplied: the recorded file stays, the other is moved: " + LoggedMoves(fixture)
                    );
                },
            },
            new ParityRow
            {
                Name = "run-keep-incoming",
                Arrange = (fixture, state) =>
                {
                    Dictionary<string, object> existing = ParityDocument(fixture, state, "ParityRunOld"),
                        incoming = ParityDocument(fixture, state, "ParityRunNew");
                    string kept = (string)incoming["path"],
                        name = Path.GetFileName((string)existing["path"]);
                    Dictionary<string, object> archived = Decode(
                            fixture.Storage.ArchiveEvidence(
                                fixture.SystemId,
                                (string)existing["path"],
                                "",
                                true,
                                null,
                                true,
                                true
                            )
                        ),
                        renamed = RunResult(RunBatch(fixture, "normalize-batch", new[] { kept, name })[0]);
                    Assert(
                        Equals(archived["queued"], true)
                            && Equals(renamed["collision"], true)
                            && (string)renamed["renamed"] == kept,
                        "The name is not free before the Commit: " + Json.Serialize(renamed)
                    );
                    fixture.Artifacts.Remove(existing);
                    SaveRecords(fixture);
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    string kept = state.Sources["ParityRunNew"],
                        name = state.Sources["ParityRunOld"];
                    Assert(
                        ReadOnlyPaths(fixture).SequenceEqual(new[] { kept })
                            && File.Exists(SharePath(fixture, kept))
                            && !File.Exists(SharePath(fixture, name))
                            && ArchiveFiles(fixture).Length == 1
                            && Logged(fixture, "COMMIT FILE MOVES APPLIED: 1 ") == 1
                            && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                        "run-keep-incoming: the other file is archived, the kept one stays where its record is: "
                            + LoggedMoves(fixture)
                    );
                    // The next Full Rescan gives it the name.
                    Dictionary<string, object> renamed = RunResult(
                        RunBatch(fixture, "normalize-batch", new[] { kept, Path.GetFileName(name) })[0]
                    );
                    PointArtifact(state.Documents["ParityRunNew"], name);
                    again();
                    Assert(
                        Equals(renamed["queued"], true) && ReadOnlyPaths(fixture).SequenceEqual(new[] { name }),
                        "run-keep-incoming: after the Commit the kept file gets the name: " + Json.Serialize(renamed)
                    );
                    ParityApplied(fixture, state, "ParityRunNew");
                },
            },
        };
    }
}
