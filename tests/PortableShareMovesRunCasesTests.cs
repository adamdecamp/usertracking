using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// The moves of a Full Rescan run (PortableShareMovesRunTests.cs), the harder cases: a batch with files that are refused
// and one that the launcher is killed in, a move that Try Again retries while a run's review is open, a stored file
// whose local ZIP still waits, a local file at a listed path, a file in an older layout, files that are hashed from
// their staged copies, a file changed before the scan, an organized file that Clean Up archives and drops from the
// records, a collision that keeps the file already there, and a name that the run itself frees. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    // Records with no hash: an archive, a relabel and a Rework after the scan hash the staged copy, so no line says that
    // the file was read from the system folder. Staged bytes that are no valid evidence are not used: the file itself
    // answers, and is refused, or moved with its own hash. With working records that cannot be read, a record may name
    // the file, so its move is held.
    private static void RunMovesFromStagedCopies(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-stage");
        using (fixture.Storage)
        {
            string[] sources = new[] { "StageA", "StageB", "StageC" }
                .Select(tag => AddSharedPdf(fixture, tag))
                .ToArray();
            foreach (string source in sources)
                RecordFile(fixture, source, null);
            string broken = AddSharedPdf(fixture, "StageD"),
                loose = AddSharedPdf(fixture, "StageE");
            Publish(fixture);
            fixture.Storage.RunSyncPipeline(fixture.SystemId, "run-rules", true, null, false);
            var answers = new List<Dictionary<string, object>>();
            string[] touches = Touches(
                () =>
                {
                    answers.Add(RunResult(RunBatch(fixture, "evidence-batch", new[] { sources[0], "archive" })[0]));
                    answers.Add(
                        Decode(
                            fixture.Storage.RelabelUserEvidence(
                                fixture.SystemId,
                                sources[1],
                                "GOV",
                                "DoD Cyber Cert",
                                ReworkPdfName("StageB2"),
                                null,
                                true
                            )
                        )
                    );
                    answers.Add(RunResult(RunBatch(fixture, "evidence-batch", new[] { sources[2], "rework" })[0]));
                },
                fixture.Shared
            );
            Assert(
                answers.All(answer => Equals(answer["queued"], true) && !answer.ContainsKey("legacyHash"))
                    && !touches.Any(touch => touch.StartsWith("hash ", StringComparison.Ordinal))
                    && !File.Exists(MoveAuditFile(fixture)),
                "Files hashed from their staged copies are not said to be read: "
                    + Json.Serialize(answers)
                    + String.Join(", ", touches)
            );
            foreach (string source in new[] { broken, loose })
            {
                var file = new FileInfo(SharePath(fixture, source));
                DateTime time = file.LastWriteTimeUtc;
                byte[] invalid = Encoding.UTF8.GetBytes(new string('x', (int)file.Length));
                File.WriteAllBytes(
                    (string)InvokePrivate(
                        fixture.Storage,
                        "StagedEvidencePath",
                        fixture.Shared,
                        source,
                        file.Length,
                        new DateTimeOffset(time).ToUnixTimeMilliseconds(),
                        ".pdf"
                    ),
                    invalid
                );
                if (source != broken)
                    continue;
                File.WriteAllBytes(file.FullName, invalid);
                File.SetLastWriteTimeUtc(file.FullName, time);
            }
            Dictionary<string, object> refused =
                    RunBatch(fixture, "organize-batch", new[] { broken, "DTA Training" })[0],
                read = RunResult(RunBatch(fixture, "organize-batch", new[] { loose, "DTA Training" })[0]);
            string[] hashes = Strings(read["sha256"]);
            Assert(
                Equals(refused["ok"], false)
                    && !MoveLedgerMap(fixture.Storage, fixture.SystemId)
                        .ContainsKey(OrganizeTraining + Path.GetFileName(broken))
                    && Equals(read["legacyHash"], true)
                    && hashes.SequenceEqual(new[] { SharedSha256(fixture, loose) }),
                "Staged bytes that are no evidence are not used: " + Json.Serialize(new object[] { refused, read })
            );
            string blind = AddSharedPdf(fixture, "StageF");
            File.WriteAllText(
                (string)InvokePrivate(
                    null,
                    "LocalWorkspaceManifestPath",
                    fixture.Storage.LocalWorkspacePath(fixture.SystemId)
                ),
                "damaged"
            );
            string blindAt = (string)
                RunResult(RunBatch(fixture, "organize-batch", new[] { blind, "DTA Training" })[0])["organized"];
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                map[blindAt].ContainsKey(HeldField) && !map[(string)read["organized"]].ContainsKey(HeldField),
                "A move is held when the records cannot be read: " + Json.Serialize(map[blindAt])
            );
        }
    }

    // Somebody changed two committed Documents before the scan, one with its size kept. The run organizes both with their
    // recorded hash, and Apply records the hash they have now at the new name: Commit moves them as they are now, reads
    // give the new bytes and not the local copy's, and the next move has their hash. One more cannot be read at Commit:
    // it is left for review, and its record goes back to its old name.
    private static void RunMoveOfChangedFile(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-new");
        using (fixture.Storage)
        {
            string other = AddSharedPdf(fixture, "NewC");
            Dictionary<string, object> last = RecordFile(fixture, other, SharedSha256(fixture, other));
            Dictionary<string, object>[] own =
            {
                CommitDocument(fixture, "NewA"),
                CommitDocument(fixture, "NewB"),
                last,
            };
            fixture.Artifacts.Remove(last);
            fixture.Artifacts.Add(last);
            string[] sources = own.Select(artifact => (string)artifact["path"]).ToArray();
            byte[][] changed = sources
                .Select(
                    (path, index) =>
                    {
                        byte[] bytes = File.ReadAllBytes(SharePath(fixture, path));
                        // The second keeps its size and its PDF: only the time in the ZIP's first header differs.
                        if (index == 1)
                            bytes[10] ^= 1;
                        else if (index == 2)
                            bytes = TaggedPdf("updated by hand 2");
                        else
                            bytes = TimestampedEvidenceZip("Updated.pdf", TaggedPdf("updated by hand"), 9);
                        File.WriteAllBytes(SharePath(fixture, path), bytes);
                        return bytes;
                    }
                )
                .ToArray();
            string[] targets = RunBatch(
                    fixture,
                    "organize-batch",
                    sources.Select(path => new[] { path, "DTA Training" }).ToArray()
                )
                .Select(outcome => (string)RunResult(outcome)["organized"])
                .ToArray();
            for (int index = 0; index < own.Length; index++)
            {
                PointArtifact(own[index], targets[index]);
                own[index]["sha256"] = Sha256(changed[index]);
            }
            Dictionary<string, object> result;
            using (Lock(fixture, sources[2]))
                result = Publish(fixture);
            string[] recorded = { targets[0], targets[1], sources[2] };
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 1
                    && ReadOnlyPaths(fixture).SequenceEqual(recorded)
                    && own.Select(HashOf).SequenceEqual(changed.Select(Sha256))
                    && recorded
                        .Select((path, index) => new { path, index })
                        .All(item =>
                            File.ReadAllBytes(SharePath(fixture, item.path)).SequenceEqual(changed[item.index])
                            && fixture
                                .Storage.ReadRelativeFile(fixture.SystemId, item.path)
                                .SequenceEqual(changed[item.index])
                        )
                    && OrganizationFiles(fixture).Length == 3,
                "A file changed before the scan is moved as it is, or its record goes back: " + LoggedMoves(fixture)
            );
            Dictionary<string, object> again = RunResult(
                RunBatch(fixture, "organize-batch", new[] { targets[0], "DoD Cyber Cert" })[0]
            );
            PostReview(fixture, "retry", sources[2], sources[2]);
            PointArtifact(own[0], sources[0]);
            PointArtifact(own[2], targets[2]);
            Dictionary<string, object> next = Publish(fixture);
            Assert(
                Strings(again["sha256"]).Contains(HashOf(own[0]))
                    && MoveCount(next, "applied") == 2
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { sources[0], targets[1], targets[2] })
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReviewItems(fixture).Length == 0,
                "The next move has the file's hash, and Try Again finishes the other: "
                    + Json.Serialize(again)
                    + LoggedMoves(fixture)
            );
        }
    }

    // The scan organizes three recorded files, and Clean Up archives them and drops them from the records. The first had
    // an archive waiting already, asked for without saying so; the third is a relabel by then. Before Apply a Commit
    // leaves all three waiting, and the one after it archives them with no record.
    private static void RunArchiveOfDroppedFile(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-drop");
        using (fixture.Storage)
        {
            string[] sources = new[] { "DropA", "DropB", "DropC" }.Select(tag => AddSharedPdf(fixture, tag)).ToArray();
            foreach (string source in sources)
                RecordFile(fixture, source, SharedSha256(fixture, source));
            Publish(fixture);
            string[] waiting = RunBatch(
                    fixture,
                    "organize-batch",
                    sources.Select(path => new[] { path, "DTA Training" }).ToArray()
                )
                .Select(outcome => (string)RunResult(outcome)["organized"])
                .ToArray();
            RunResult(RunBatch(fixture, "evidence-batch", new[] { waiting[0], "archive" })[0]);
            waiting[2] = (string)
                Decode(
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        waiting[2],
                        "GOV",
                        "DTA Training",
                        ReworkPdfName("DropC2"),
                        null,
                        true
                    )
                )["path"];
            SaveSyncReview(fixture);
            string[] archived = waiting
                .Select(path =>
                    (string)
                        Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, path, "", false, null, true, true))[
                            "archived"
                        ]
                )
                .ToArray();
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Dictionary<string, object> open = Publish(fixture);
            string[] untouched = OrganizationFiles(fixture);
            fixture.Artifacts.Clear();
            ClearSyncReview(fixture);
            Dictionary<string, object> applied = Publish(fixture);
            Assert(
                archived.All(path =>
                    map[path].ContainsKey(HeldField)
                    && Equals(map[path]["shareMoveRecordsNamedSource"], false)
                    && (string)map[path]["shareMoveAction"] == "archive"
                )
                    && MoveCount(open, "held") == 3
                    && untouched.SequenceEqual(sources.OrderBy(path => path, StringComparer.Ordinal))
                    && MoveCount(applied, "applied") == 3
                    && MoveCount(applied, "reviewed") == 0
                    && OrganizationFiles(fixture).SequenceEqual(archived.OrderBy(path => path, StringComparer.Ordinal)),
                "Files that were organized before Clean Up are archived with no record: "
                    + Json.Serialize(map)
                    + LoggedMoves(fixture)
            );
        }
    }

    // Two recorded files clash with a file that has their name in the right folder. Apply keeps that one: it archives each
    // incoming file, dropped from the records, and records the kept file for the first user only. The next Commit archives
    // the first; the second is still named where it is, so its archive is cancelled.
    private static void RunArchiveOfDroppedIncoming(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-keep");
        using (fixture.Storage)
        {
            Dictionary<string, object>[] incoming =
            {
                CommitDocument(fixture, "KeepA"),
                CommitDocument(fixture, "KeepB"),
            };
            string[] sources = incoming.Select(artifact => (string)artifact["path"]).ToArray(),
                existing = sources.Select(path => OrganizeTraining + Path.GetFileName(path)).ToArray();
            foreach (string path in existing)
                AddSharedFile(fixture, path, "kept " + path);
            bool collided = RunBatch(
                    fixture,
                    "organize-batch",
                    sources.Select(path => new[] { path, "DTA Training" }).ToArray()
                )
                .Select(RunResult)
                .All(answer => Equals(answer["collision"], true));
            string[] archived = incoming
                .Select(artifact =>
                    (string)
                        Decode(
                            fixture.Storage.ArchiveEvidence(
                                fixture.SystemId,
                                (string)artifact["path"],
                                "",
                                true,
                                HashOf(artifact),
                                true,
                                true
                            )
                        )["archived"]
                )
                .ToArray();
            PointArtifact(incoming[0], existing[0]);
            incoming[0]["sha256"] = SharedSha256(fixture, existing[0]);
            ClearSyncReview(fixture);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                collided
                    && MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && ReviewItems(fixture).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { existing[0], sources[1] })
                    && OrganizationFiles(fixture)
                        .SequenceEqual(
                            new[] { archived[0], sources[1], existing[0], existing[1] }.OrderBy(
                                path => path,
                                StringComparer.Ordinal
                            )
                        ),
                "A recorded file whose collision kept the other one is archived at Commit: " + LoggedMoves(fixture)
            );
        }
    }

    // The run renames one file, and the next one needs its old name: the answer is a collision with that name, which the
    // page knows as one that a move of this run frees (sync-run-moves.ts). Asked again after the Commit it is free.
    private static void RunNameFreedByRun(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-free");
        using (fixture.Storage)
        {
            Dictionary<string, object> first = CommitDocument(fixture, "FreeA"),
                second = CommitDocument(fixture, "FreeB");
            string name = Path.GetFileName((string)first["path"]);
            Dictionary<string, object>[] answers = RunBatch(
                    fixture,
                    "normalize-batch",
                    new[] { (string)first["path"], OrganizeName("FreeC") },
                    new[] { (string)second["path"], name }
                )
                .Select(RunResult)
                .ToArray();
            string freed = (string)first["path"];
            PointArtifact(first, (string)answers[0]["renamed"]);
            ClearSyncReview(fixture);
            Publish(fixture);
            Dictionary<string, object> later = RunResult(
                RunBatch(fixture, "normalize-batch", new[] { (string)second["path"], name })[0]
            );
            Assert(
                Equals(answers[0]["queued"], true)
                    && Equals(answers[1]["collision"], true)
                    && (string)answers[1]["existing"] == freed
                    && Equals(later["queued"], true)
                    && (string)later["renamed"] == freed,
                "A name that the run frees is taken until the Commit: "
                    + Json.Serialize(answers)
                    + Json.Serialize(later)
            );
        }
    }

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

    // Two moves left for review, whose lines could not be written, are tried again while the review of a run is open.
    // They are not the run's moves: they have no hold, so the next Commit decides them, and the lines of the earlier
    // reviews go. The page pointed the record of the first at its new name; the second still has the old one.
    private static void RunRetryWhileReviewIsOpen(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-retry");
        using (fixture.Storage)
        {
            Dictionary<string, object>[] own =
            {
                CommitDocument(fixture, "RunRetryA"),
                CommitDocument(fixture, "RunRetryB"),
                CommitDocument(fixture, "RunOther"),
            };
            string[] sources = own.Select(artifact => (string)artifact["path"]).ToArray(),
                targets = sources.Select(source => OrganizeTraining + Path.GetFileName(source)).ToArray();
            foreach (int index in new[] { 0, 1 })
            {
                Organize(fixture, sources[index], "DTA Training");
                PointArtifact(own[index], targets[index]);
            }
            AddLocalDocument(fixture, "RunRetryEvidence");
            PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
            using (Lock(fixture, sources[0]))
            using (Lock(fixture, sources[1]))
                CommitFailure(fixture);
            Assert(ReviewItems(fixture).Length == 2, "The locked files are left for review.");
            // The run has a move of its own.
            RunResult(RunBatch(fixture, "organize-batch", new[] { sources[2], "DTA Training" })[0]);
            SaveSyncReview(fixture);
            foreach (int index in new[] { 0, 1 })
                PostReview(fixture, "retry", sources[index], sources[index]);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            PointArtifact(own[1], sources[1]);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                targets.Select(target => map[target].ContainsKey(HeldField)).SequenceEqual(new[] { false, false, true })
                    && MoveCount(result, "held") == 1
                    && MoveCount(result, "applied") == 1
                    && Logged(fixture, "COMMIT FILE MOVE REVIEW: ") == 0
                    && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name ") == 1
                    && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name " + sources[1]) == 1
                    && File.Exists(SharePath(fixture, targets[0]))
                    && File.Exists(SharePath(fixture, sources[1]))
                    && WaitsHeld(fixture, sources[2], targets[2]),
                "Try Again in an open review is decided by the next Commit, with one line each: "
                    + Json.Serialize(map)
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
    // run-applied: an organize of the scan, and an archive and a matched user's relabel of Apply, with the
    // records saved and the review cleared. run-unapplied: the run stopped, so no review holds its moves: that of a
    // recorded file is cancelled, and a file no record names is moved. run-keep-incoming: the other file of a collision
    // is archived and dropped from the records; the kept one is recorded where it is, and gets the name after the
    // Commit. retention-disabled-saar: Archive Preflight's moves of three recorded disabled SAARs. All are held by a Commit
    // with the review open; after Apply that of the disabled user, whose record follows it, and that of the SAAR dropped
    // from the records are applied and not reviewed; the one the records still name is cancelled.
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
                    ParityApplied(fixture, state, "ParityRunA", "ParityRunC", "ParityRunD"),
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
                    Assert(
                        Equals(renamed["queued"], true) && (string)renamed["renamed"] == name,
                        "run-keep-incoming: after the Commit the kept file gets the name: " + Json.Serialize(renamed)
                    );
                },
            },
            new ParityRow
            {
                Name = "retention-disabled-saar",
                Arrange = (fixture, state) =>
                {
                    string[] tags = { "ParityFollows", "ParityDropped", "ParityStays" };
                    foreach (string tag in tags)
                    {
                        string path = "Organizations/GOV/" + DisabledSaarName(tag);
                        byte[] bytes = AddSharedFile(fixture, path, tag);
                        state.Tags[Sha256(bytes)] = tag;
                        state.Sources[tag] = path;
                        state.Documents[tag] = RecordFile(fixture, path, Sha256(bytes));
                        state.Documents[tag]["kind"] = "SAAR";
                    }
                    Publish(fixture);
                    Dictionary<string, object>[] rows = RetentionRows(RunFullRescan(fixture));
                    SaveSyncReview(fixture);
                    Dictionary<string, object> open = Publish(fixture);
                    Assert(
                        rows.Length == 3
                            && rows.All(row => Equals(row["queued"], true))
                            && MoveCount(open, "applied") == 0
                            && tags.All(tag => File.Exists(SharePath(fixture, state.Sources[tag])))
                            && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 3,
                        "retention-disabled-saar: held while the review is open: " + Json.Serialize(open)
                    );
                    PointArtifact(
                        state.Documents["ParityFollows"],
                        RetentionSaarArchive + DisabledSaarName("ParityFollows")
                    );
                    fixture.Artifacts.Remove(state.Documents["ParityDropped"]);
                    SaveRecords(fixture);
                    ClearSyncReview(fixture);
                    return null;
                },
                Check = (fixture, state, again) =>
                {
                    ParityApplied(fixture, state, "ParityFollows");
                    string dropped = state.Sources["ParityDropped"],
                        stays = state.Sources["ParityStays"];
                    Assert(
                        !File.Exists(SharePath(fixture, dropped))
                            && File.Exists(SharePath(fixture, RetentionSaarArchive + Path.GetFileName(dropped)))
                            && File.Exists(SharePath(fixture, stays))
                            && !File.Exists(SharePath(fixture, RetentionSaarArchive + Path.GetFileName(stays)))
                            && ReadOnlyPaths(fixture).Contains(stays)
                            && state.Sources.Values.All(source => ReviewOf(fixture, source) == null)
                            && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name " + stays) == 1
                            && Logged(fixture, "COMMIT FILE MOVES APPLIED: 2 ") == 1,
                        "retention-disabled-saar: applied, not reviewed, and cancelled: " + LoggedMoves(fixture)
                    );
                },
            },
        };
    }

    // A matched document that Apply gives the name of its user and does not record, as the user has one as new or newer:
    // no record names the file before or after. Its relabel waits, in a daily Sync and in a run, and Commit makes it,
    // also with the review of the run open. A file that Commit could not move then keeps this through Try Again. A
    // relabel that Apply did not name so is left for review as before.
    private static void RunRelabelLeftUnrecorded(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-unrecorded");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "UnrecHolder");
            string[] tags =  { "UnrecDaily", "UnrecRun", "UnrecBlocked", "UnrecPlain" },
                sources = tags.Select(DocumentPath).ToArray(),
                targets = tags.Select(tag => DocumentPath(tag + "User")).ToArray();
            foreach (string source in sources)
                AddSharedFile(fixture, source, "older document " + source);
            Publish(fixture);
            Func<int, bool, bool, Dictionary<string, object>> relabel = (index, run, unrecorded) =>
                Decode(
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        unrecorded ? targets[index] : sources[index],
                        "GOV",
                        "DoD Cyber Cert",
                        Path.GetFileName(targets[index]),
                        null,
                        run,
                        unrecorded
                    )
                );
            string before = ShareSnapshot(fixture);
            Dictionary<string, object> queued = relabel(0, false, false),
                named = relabel(0, false, true);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(queued["queued"], true)
                    && (string)queued["path"] == targets[0]
                    && (string)named["path"] == targets[0]
                    && Equals(map[targets[0]]["shareMoveRecordsNamedSource"], false)
                    && Equals(map[targets[0]]["shareMoveUnrecorded"], true)
                    && ShareSnapshot(fixture) == before,
                "The relabel of a document left out of the records waits for Commit: " + Json.Serialize(named)
            );
            Dictionary<string, object> daily = Publish(fixture);
            Assert(
                MoveCount(daily, "applied") == 1
                    && MoveCount(daily, "reviewed") == 0
                    && File.Exists(SharePath(fixture, targets[0]))
                    && !File.Exists(SharePath(fixture, sources[0]))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit renames a matched document that is not recorded: " + MoveLines(daily)
            );
            fixture.Storage.RunSyncPipeline(fixture.SystemId, "run-rules", true, null, false);
            for (int index = 1; index < 4; index++)
            {
                Assert(
                    Equals(relabel(index, true, false)["queued"], true),
                    "The relabel of an unrecorded file waits in a run: " + sources[index]
                );
                if (index < 3)
                    relabel(index, true, true);
            }
            string refusal = RefusalMessage(() => relabel(0, true, true));
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                refusal != null
                    && refusal.Contains("No relabel of this file to that name waits for Commit.")
                    && targets.Skip(1).All(target => !map[target].ContainsKey(HeldField))
                    && !map[targets[3]].ContainsKey("shareMoveUnrecorded"),
                "Only a waiting relabel is named, and a file that no record names is not held: " + refusal
            );
            AddSharedFile(fixture, targets[2], "another file with the name");
            SaveSyncReview(fixture);
            Dictionary<string, object> open = Publish(fixture);
            string never =
                "COMMIT FILE MOVE REVIEW: "
                + sources[3]
                + " → "
                + targets[3]
                + " (relabel) not moved: no record names this file";
            Assert(
                MoveCount(open, "applied") == 1
                    && MoveCount(open, "reviewed") == 2
                    && File.Exists(SharePath(fixture, targets[1]))
                    && !File.Exists(SharePath(fixture, sources[1]))
                    && File.Exists(SharePath(fixture, sources[2]))
                    && File.Exists(SharePath(fixture, sources[3]))
                    && !File.Exists(SharePath(fixture, targets[3]))
                    && Strings(open["moveLines"]).Contains(never)
                    && LineCount(open, "no record names this file") == 1,
                "With the review open the named relabel is made; the other and a taken name are left for review: "
                    + MoveLines(open)
            );
            File.Delete(SharePath(fixture, targets[2]));
            Dictionary<string, object> retried = PostReview(fixture, "retry", sources[2], sources[2]);
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                (string)retried["to"] == targets[2] && Equals(map[targets[2]]["shareMoveUnrecorded"], true),
                "Try Again queues the relabel as it was: " + Json.Serialize(retried)
            );
            Dictionary<string, object> again = Publish(fixture);
            Assert(
                MoveCount(again, "applied") == 1
                    && MoveCount(again, "reviewed") == 0
                    && File.Exists(SharePath(fixture, targets[2]))
                    && !File.Exists(SharePath(fixture, sources[2])),
                "The next Commit makes the relabel that was tried again: " + MoveLines(again)
            );
        }
    }

    // The name of an unrecorded relabel is the one Apply named. The answer of a relabel asked for again says that it
    // still waits, so an Apply that is sent again names it. An organize chained onto it keeps this, as Commit makes an
    // organize with no record. A relabel chained to another name was not named for that one: it is left for review
    // until it is. A value that is not true or false is an invalid map.
    private static void RunUnrecordedRelabelChained(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-unrecorded-chain");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "UnrecChainHolder");
            string[] sources = new[] { "UnrecAgain", "UnrecOrganized", "UnrecChained" }.Select(DocumentPath).ToArray(),
                targets =
                {
                    DocumentPath("UnrecAgainUser"),
                    DocumentPath("UnrecOrganizedUser"),
                    DocumentPath("UnrecChainedUser"),
                };
            string other = DocumentPath("UnrecChainedOther"),
                organized = OrganizeTraining + Path.GetFileName(targets[1]),
                invalid = "InvalidDataException: A local evidence-map file move is invalid.";
            foreach (string source in sources)
                AddSharedFile(fixture, source, "older document " + source);
            Publish(fixture);
            Func<string, string, bool, Dictionary<string, object>> relabel = (path, name, unrecorded) =>
                Decode(
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        path,
                        "GOV",
                        "DoD Cyber Cert",
                        Path.GetFileName(name),
                        null,
                        false,
                        unrecorded
                    )
                );
            relabel(sources[0], targets[0], false);
            // Apply stopped before it named the file, and is sent again with the old name of the file.
            Dictionary<string, object> again = relabel(sources[0], targets[0], false);
            Assert(
                Equals(again["alreadyCompleted"], true)
                    && again.ContainsKey("queued")
                    && Equals(again["queued"], true)
                    && (string)again["path"] == targets[0],
                "A relabel asked for again that still waits says so: " + Json.Serialize(again)
            );
            relabel(targets[0], targets[0], true);
            for (int index = 1; index < 3; index++)
            {
                relabel(sources[index], targets[index], false);
                relabel(targets[index], targets[index], true);
            }
            string text = MapEntryRejection(
                fixture.Storage,
                fixture.SystemId,
                targets[0],
                entry => entry["shareMoveUnrecorded"] = "yes"
            );
            Organize(fixture, targets[1], "DTA Training");
            Dictionary<string, object> chained = relabel(sources[2], other, false);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                text == invalid
                    && Equals(map[organized]["shareMoveUnrecorded"], true)
                    && (string)map[organized]["shareMoveAction"] == "relabel"
                    && Equals(chained["queued"], true)
                    && (string)chained["path"] == other
                    && (string)map[other]["shareSource"] == sources[2]
                    && !map[other].ContainsKey("shareMoveUnrecorded"),
                "Only the name that Apply named is left unrecorded: " + text + " " + Json.Serialize(map[other])
            );
            Dictionary<string, object> result = Publish(fixture);
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            string never =
                "COMMIT FILE MOVE REVIEW: "
                + sources[2]
                + " → "
                + other
                + " (relabel) not moved: no record names this file";
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 1
                    && File.Exists(SharePath(fixture, targets[0]))
                    && File.Exists(SharePath(fixture, organized))
                    && File.Exists(SharePath(fixture, sources[2]))
                    && !File.Exists(SharePath(fixture, other))
                    && !File.Exists(SharePath(fixture, targets[2]))
                    && Strings(result["moveLines"]).Contains(never)
                    && !((Dictionary<string, object>)map[sources[2]]["shareMoveReview"]).ContainsKey("unrecorded"),
                "A relabel chained to a name that Apply did not name is left for review: " + MoveLines(result)
            );
            text = MapEntryRejection(
                fixture.Storage,
                fixture.SystemId,
                sources[2],
                entry => ((Dictionary<string, object>)entry["shareMoveReview"])["unrecorded"] = 1
            );
            Dictionary<string, object> retried = PostReview(fixture, "retry", sources[2], sources[2]);
            relabel(other, other, true);
            result = Publish(fixture);
            Assert(
                text == "InvalidDataException: A local evidence-map file move review is invalid."
                    && (string)retried["to"] == other
                    && MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && File.Exists(SharePath(fixture, other))
                    && !File.Exists(SharePath(fixture, sources[2])),
                "Named for its new name, the relabel is made: " + text + " " + MoveLines(result)
            );
        }
    }
}
