using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// The file moves of a Full Rescan run (local-first PR 9e, PortableShareMovesRun.cs), asked for with the run flag as the
// page does: they wait for Commit and change nothing on the system folder before it. The moves of recorded files are
// held while the run's review is open, and a clash with a file on the system folder shows at once. More cases are in
// PortableShareMovesRunCasesTests.cs, the stop points in PortableShareMovesSweepRunTests.cs and both kinds of Commit in
// PortableShareMovesParityTests.cs. The fixture is in PortableShareMovesCommitTests.cs; all names and files are
// synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveRun(string parent)
    {
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        PortableStorage.NetworkRetryDelayForTests = milliseconds => 0;
        try
        {
            RunMovesOfRun(parent);
            RunMovesOntoTakenNames(parent);
            RunMoveOfLeftoverCopy(parent);
            RunMovesFromStagedCopies(parent);
            RunMoveOfChangedFile(parent);
            RunArchiveOfDroppedFile(parent);
            RunArchiveOfDroppedIncoming(parent);
            RunNameFreedByRun(parent);
            RunMovesWhileLocalZipWaits(parent);
            RunRetryWhileReviewIsOpen(parent);
            RunBatchWithRefusedFiles(parent);
            RunBatchKilled(parent);
            RunLocalFileAtListedPath(parent);
            RunOlderLayoutOntoHeldName(parent);
            RunRelabelLeftUnrecorded(parent);
            RunUnrecordedRelabelChained(parent);
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
    }

    // A file that gets another name on the system folder at once, with nothing in the local evidence map, as the Full
    // Rescan of a release before PR 9e moved it.
    private static void MoveOnShare(MoveFixture fixture, string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, to)));
        File.Move(SharePath(fixture, from), SharePath(fixture, to));
    }

    // One batch of a run. Each item: the path, then the folder (organize-batch), the filename (normalize-batch) or the
    // action (evidence-batch).
    private static Dictionary<string, object>[] RunBatch(MoveFixture fixture, string batch, params string[][] items)
    {
        string field =
            batch == "organize-batch" ? "folder"
            : batch == "normalize-batch" ? "filename"
            : "action";
        byte[] body = Encoding.UTF8.GetBytes(
            Json.Serialize(
                items
                    .Select(item =>
                        (object)
                            new Dictionary<string, object>
                            {
                                { "path", item[0] },
                                { field, item[1] },
                                { "fullRescanRun", true },
                            }
                    )
                    .ToArray()
            )
        );
        string answer =
            batch == "organize-batch" ? fixture.Storage.OrganizeEvidenceBatch(fixture.SystemId, body, () => true)
            : batch == "normalize-batch"
                ? fixture.Storage.NormalizeEvidenceFilenameBatch(fixture.SystemId, body, () => true)
            : fixture.Storage.EvidenceActionBatch(fixture.SystemId, body, () => true);
        return ((object[])Json.DeserializeObject(answer)).Cast<Dictionary<string, object>>().ToArray();
    }

    private static Dictionary<string, object> RunResult(Dictionary<string, object> outcome)
    {
        Assert(Equals(outcome["ok"], true), "The batch item succeeds: " + Json.Serialize(outcome));
        return (Dictionary<string, object>)outcome["result"];
    }

    // A Full Rescan lists a Document this computer committed, a recorded PDF, a recorded PDF with no hash and one that
    // no record names, and then organizes them. Before Commit the system folder is untouched: each move costs one
    // lookup of its new name, and the files without a recorded hash one more of their size and time, as they are hashed
    // from the copies that the scan staged. A second listing in the run has the files at their new names. A Commit with
    // the review open moves the unrecorded file only, and after Apply the next one moves the others.
    private static void RunMovesOfRun(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-all");
        using (fixture.Storage)
        {
            Dictionary<string, object> own = CommitDocument(fixture, "RunOwn");
            RecordFile(fixture, AddSharedPdf(fixture, "RunNamed"), Sha256(TaggedPdf("rework RunNamed")));
            RecordFile(fixture, AddSharedPdf(fixture, "RunBare"), null);
            string loose = AddSharedPdf(fixture, "RunLoose");
            Publish(fixture);
            string[] recorded = fixture.Artifacts.Select(artifact => (string)artifact["path"]).ToArray(),
                sources = recorded.Concat(new[] { loose }).ToArray();
            fixture.Storage.RunSyncPipeline(fixture.SystemId, "run-rules", true, null, false);
            string before = ShareSnapshot(fixture);
            Dictionary<string, object>[] answers = null;
            string[] touches = Touches(
                    () =>
                        answers = RunBatch(
                                fixture,
                                "organize-batch",
                                sources.Select(path => new[] { path, "DTA Training" }).ToArray()
                            )
                            .Select(RunResult)
                            .ToArray(),
                    fixture.Shared
                ),
                targets = answers.Select(answer => (string)answer["organized"]).ToArray();
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                targets.SequenceEqual(sources.Select(path => OrganizeTraining + Path.GetFileName(path)))
                    && answers.All(answer =>
                        Equals(answer["queued"], true)
                        && answer.ContainsKey("sha256")
                        && !answer.ContainsKey("legacyHash")
                    )
                    && touches
                        .OrderBy(touch => touch, StringComparer.Ordinal)
                        .SequenceEqual(
                            targets
                                .Concat(sources.Skip(2))
                                .Select(path => "path " + SharePath(fixture, path))
                                .OrderBy(touch => touch, StringComparer.Ordinal)
                        )
                    && ShareSnapshot(fixture) == before
                    && targets
                        .Select(path => map[path].ContainsKey(HeldField))
                        .SequenceEqual(new[] { true, true, true, false })
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 4
                    && !File.Exists(MoveAuditFile(fixture)),
                "The moves of a run wait for Commit, with one lookup each and no read: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(answers)
            );
            string[] listed = (
                (object[])Decode(fixture.Storage.ScanWithJournal(fixture.SystemId, "run-rules", true))["items"]
            )
                .Cast<Dictionary<string, object>>()
                .Where(item => Equals(item["accepted"], true))
                .Select(item => (string)item["path"])
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            Assert(
                listed.SequenceEqual(targets.OrderBy(path => path, StringComparer.Ordinal)),
                "A listing in the run has each file at its new name: " + String.Join(", ", listed)
            );
            SaveSyncReview(fixture);
            Dictionary<string, object> open = Publish(fixture);
            Assert(
                MoveCount(open, "applied") == 1
                    && MoveCount(open, "held") == 3
                    && ReadOnlyPaths(fixture).SequenceEqual(recorded)
                    && File.Exists(SharePath(fixture, targets[3]))
                    && !File.Exists(SharePath(fixture, loose))
                    && recorded.All(path => File.Exists(SharePath(fixture, path))),
                "With the review open only the file that no record names is moved: " + LoggedMoves(fixture)
            );
            for (int index = 0; index < recorded.Length; index++)
                PointArtifact(fixture.Artifacts[index], targets[index]);
            ClearSyncReview(fixture);
            Dictionary<string, object> applied = Publish(fixture);
            Assert(
                (string)own["path"] == targets[0]
                    && MoveCount(applied, "applied") == 3
                    && MoveCount(applied, "reviewed") == 0
                    && ReadOnlyPaths(fixture).SequenceEqual(targets.Take(3))
                    && OrganizationFiles(fixture).SequenceEqual(targets.OrderBy(path => path, StringComparer.Ordinal))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "After Apply the next Commit moves the recorded files: " + LoggedMoves(fixture)
            );
        }
    }

    // A name that only a file on the system folder has is a collision at once in a run: for a recorded and an unrecorded
    // file, for a move chained onto a waiting one, and also when that file has the same bytes. Nothing is queued.
    private static void RunMovesOntoTakenNames(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-taken");
        using (fixture.Storage)
        {
            Dictionary<string, object> own = CommitDocument(fixture, "TakenOwn");
            string source = (string)own["path"],
                loose = AddSharedPdf(fixture, "TakenLoose"),
                renamed = OrganizeName("TakenRenamed"),
                looseAt = OrganizeTraining + Path.GetFileName(loose),
                free = OrganizeCyber + OrganizeName("TakenFree"),
                chainedAt = OrganizeTraining + OrganizeName("TakenFree");
            AddSharedFile(fixture, OrganizeTraining + Path.GetFileName(source), "taken, organized");
            AddSharedFile(fixture, OrganizeCyber + renamed, "taken, renamed");
            AddSharedFile(fixture, chainedAt, "taken, chained");
            File.Copy(SharePath(fixture, loose), SharePath(fixture, looseAt));
            string before = ShareSnapshot(fixture),
                map = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Dictionary<string, object> relabel = Decode(
                fixture.Storage.RelabelUserEvidence(
                    fixture.SystemId,
                    source,
                    "GOV",
                    "DoD Cyber Cert",
                    renamed,
                    (string)own["sha256"],
                    true
                )
            );
            Dictionary<string, object>[] answers = RunBatch(
                    fixture,
                    "organize-batch",
                    new[] { source, "DTA Training" },
                    new[] { loose, "DTA Training" }
                )
                .Concat(RunBatch(fixture, "normalize-batch", new[] { source, renamed }))
                .Select(RunResult)
                .Concat(new[] { relabel })
                .ToArray();
            Assert(
                answers.All(answer => Equals(answer["collision"], true) && !answer.ContainsKey("queued"))
                    && answers
                        .Select(answer => (string)answer["existing"])
                        .SequenceEqual(
                            new[]
                            {
                                OrganizeTraining + Path.GetFileName(source),
                                looseAt,
                                OrganizeCyber + renamed,
                                OrganizeCyber + renamed,
                            }
                        )
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == map,
                "A name taken on the system folder is a collision in a run: " + Json.Serialize(answers)
            );
            Dictionary<string, object> first = RunResult(
                    RunBatch(fixture, "normalize-batch", new[] { source, Path.GetFileName(free) })[0]
                ),
                chained = RunResult(RunBatch(fixture, "organize-batch", new[] { free, "DTA Training" })[0]);
            Dictionary<string, object>[] onto =
            {
                RunResult(RunBatch(fixture, "normalize-batch", new[] { free, renamed })[0]),
                Decode(
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        free,
                        "GOV",
                        "DoD Cyber Cert",
                        renamed,
                        (string)own["sha256"],
                        true
                    )
                ),
            };
            Assert(
                Equals(first["queued"], true)
                    && Equals(chained["collision"], true)
                    && (string)chained["existing"] == chainedAt
                    && onto.All(answer =>
                        Equals(answer["collision"], true)
                        && !answer.ContainsKey("queued")
                        && (string)answer["existing"] == OrganizeCyber + renamed
                    )
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId).ContainsKey(free)
                    && ShareSnapshot(fixture) == before,
                "A move chained onto a waiting one is a collision too, and the first move stays: "
                    + Json.Serialize(chained)
                    + Json.Serialize(onto)
            );
        }
    }

    // A Commit stopped after its copy, and the operator took the move back. The copy is no other file: the same organize
    // in a run is queued again, and the next Commit uses it.
    private static void RunMoveOfLeftoverCopy(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smrun-copy");
        using (fixture.Storage)
        {
            Dictionary<string, object> own = CommitDocument(fixture, "RunCopy");
            string source = (string)own["path"],
                target = (string)Organize(fixture, source, "DTA Training")["organized"];
            PointArtifact(own, target);
            PublishStoppedAt(fixture, "move-copy");
            bool copied = File.Exists(SharePath(fixture, target));
            Dictionary<string, object> back = Organize(fixture, target, "DoD Cyber Cert");
            PointArtifact(own, source);
            SaveRecords(fixture);
            Dictionary<string, object> again = RunResult(
                RunBatch(fixture, "organize-batch", new[] { source, "DTA Training" })[0]
            );
            PointArtifact(own, target);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                copied
                    && Equals(back["cancelled"], true)
                    && again.ContainsKey("queued")
                    && MoveCount(result, "applied") == 1
                    && OrganizationFiles(fixture).SequenceEqual(new[] { target })
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { target }),
                "The copy of a stopped Commit does not have the name taken: "
                    + Json.Serialize(new object[] { back, again })
                    + LoggedMoves(fixture)
            );
        }
    }
}
