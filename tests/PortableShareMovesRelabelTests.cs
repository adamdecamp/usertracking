using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Relabel of a committed Document through the move ledger (local-first PR 8d, PortableShareMovesRelabel.cs): the
// relabel route queues the move and changes nothing on the system folder; Commit applies it, and a name taken only on
// the system folder becomes a review with the records put back. The fixture is in PortableShareMovesCommitTests.cs;
// all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveRelabel(string parent)
    {
        RunShareMoveRelabelQueued(parent);
        RunShareMoveRelabelChains(parent);
        RunShareMoveRelabelClash(parent);
        RunShareMoveRelabelStale(parent);
        RunShareMoveRelabelEmptyMap(parent);
        RunShareMoveRelabelAlias(parent);
    }

    private static string RelabeledName(string tag, string organization)
    {
        return "Sample_" + tag + "_(" + organization + ")_DoD_Cyber_Cert_02JAN2026.pdf.zip";
    }

    private static Dictionary<string, object> Relabel(
        MoveFixture fixture,
        string path,
        string organization,
        string filename,
        string sha256
    )
    {
        return Decode(
            fixture.Storage.RelabelUserEvidence(
                fixture.SystemId,
                path,
                organization,
                "DoD Cyber Cert",
                filename,
                sha256
            )
        );
    }

    private static string[] ShareWrites(string[] touches)
    {
        return touches.Where(touch => !ShareReadTouches.Contains(touch.Substring(0, touch.IndexOf(' ')))).ToArray();
    }

    // An identity change (relabel-user, with the recorded hash) into another organization and a restore-saar (no hash)
    // make no system-folder operation; Read-Only keeps P until Commit, which moves both files and makes the new
    // organization's document-type folders.
    private static void RunShareMoveRelabelQueued(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-relabel");
        using (fixture.Storage)
        {
            Dictionary<string, object> edited = CommitDocument(fixture, "Edited"),
                restored = CommitDocument(fixture, "Restored");
            string editedSource = (string)edited["path"],
                restoredSource = (string)restored["path"],
                editedTarget = "Organizations/EDITORG/EDITORG DoD Cyber Cert/" + RelabeledName("Edited", "EDITORG"),
                restoredTarget = "Organizations/GOV/GOV DoD Cyber Cert/" + RelabeledName("Restored2", "GOV");
            byte[] editedBytes = File.ReadAllBytes(SharePath(fixture, editedSource));
            Dictionary<string, object> identity = null,
                restore = null;
            string[] touches = Touches(
                () =>
                {
                    identity = Relabel(
                        fixture,
                        editedSource,
                        "EDITORG",
                        RelabeledName("Edited", "EDITORG"),
                        (string)edited["sha256"]
                    );
                    restore = Relabel(fixture, restoredSource, "GOV", RelabeledName("Restored2", "GOV"), null);
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                touches.Length == 0
                    && (string)identity["path"] == editedTarget
                    && (string)identity["filename"] == RelabeledName("Edited", "EDITORG")
                    && Equals(identity["queued"], true)
                    && (string)identity["sha256"] == (string)edited["sha256"]
                    && (string)restore["path"] == restoredTarget
                    && (string)restore["sha256"] == (string)restored["sha256"]
                    && (string)map[editedTarget]["shareSource"] == editedSource
                    && (string)map[editedTarget]["shareMoveAction"] == "relabel"
                    && Equals(map[editedTarget]["shareMoveRecordsNamedSource"], true)
                    && (string)map[restoredTarget]["shareMoveSha256"] == (string)restored["sha256"]
                    && File.Exists(SharePath(fixture, editedSource))
                    && !Directory.Exists(Path.Combine(fixture.Shared, "Organizations", "EDITORG"))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { editedSource, restoredSource }),
                "A relabel of a committed Document queues the move and touches nothing on the system folder: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(identity)
                    + " "
                    + Json.Serialize(restore)
            );
            PointArtifact(edited, editedTarget);
            PointArtifact(restored, restoredTarget);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && File.ReadAllBytes(SharePath(fixture, editedTarget)).SequenceEqual(editedBytes)
                    && !File.Exists(SharePath(fixture, editedSource))
                    && File.Exists(SharePath(fixture, restoredTarget))
                    && !File.Exists(SharePath(fixture, restoredSource))
                    && Directory.Exists(Path.Combine(fixture.Shared, "Organizations", "EDITORG", "EDITORG SAAR"))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { editedTarget, restoredTarget })
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit applies the queued relabels: " + MoveLines(result)
            );
            // Inside a Full Rescan run the relabel still moves at once (PR 9 scope), with no ledger entry.
            string immediate = "Organizations/GOV/GOV DoD Cyber Cert/" + RelabeledName("Edited3", "GOV");
            Dictionary<string, object> moved = Decode(
                fixture.Storage.RelabelUserEvidence(
                    fixture.SystemId,
                    restoredTarget,
                    "GOV",
                    "DoD Cyber Cert",
                    Path.GetFileName(immediate),
                    null,
                    true
                )
            );
            Assert(
                (string)moved["path"] == immediate
                    && !moved.ContainsKey("queued")
                    && File.Exists(SharePath(fixture, immediate))
                    && !File.Exists(SharePath(fixture, restoredTarget))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A relabel inside a Full Rescan run moves at once: " + Json.Serialize(moved)
            );
        }
    }

    // Two relabels in one session leave one move P to R; asking again from P (a v9 runner run again before the records
    // were saved) finds the same R; a relabel back to P cancels the move; a relabel of a waiting archive chains onto it.
    private static void RunShareMoveRelabelChains(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-relabel-chain");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Chain"),
                archived = CommitDocument(fixture, "ChainArchive");
            string source = (string)artifact["path"],
                sha256 = (string)artifact["sha256"],
                first = "Organizations/GOV/GOV DoD Cyber Cert/" + RelabeledName("ChainOne", "GOV"),
                second = "Organizations/GOV/GOV DoD Cyber Cert/" + RelabeledName("ChainTwo", "GOV");
            Dictionary<string, object> one = null,
                two = null,
                again = null,
                archive = null,
                chained = null;
            string[] touches = Touches(
                () =>
                {
                    one = Relabel(fixture, source, "GOV", RelabeledName("ChainOne", "GOV"), sha256);
                    two = Relabel(fixture, first, "GOV", RelabeledName("ChainTwo", "GOV"), sha256);
                    again = Relabel(fixture, source, "GOV", RelabeledName("ChainTwo", "GOV"), sha256);
                    archive = Decode(
                        fixture.Storage.ArchiveEvidence(
                            fixture.SystemId,
                            (string)archived["path"],
                            "",
                            false,
                            (string)archived["sha256"]
                        )
                    );
                    chained = Relabel(
                        fixture,
                        (string)archive["archived"],
                        "GOV",
                        RelabeledName("ChainArchived", "GOV"),
                        null
                    );
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            string archivedTarget =
                "Organizations/GOV/GOV Archive/" + fixture.Today + "/" + RelabeledName("ChainArchived", "GOV");
            Assert(
                touches.Length == 0
                    && (string)one["path"] == first
                    && (string)two["path"] == second
                    && Equals(again["alreadyCompleted"], true)
                    && (string)again["path"] == second
                    && LedgerCount(map) == 2
                    && (string)map[second]["shareSource"] == source
                    && !map.ContainsKey(first)
                    && (string)chained["path"] == archivedTarget
                    && (string)map[archivedTarget]["shareSource"] == (string)archived["path"]
                    && (string)map[archivedTarget]["shareMoveAction"] == "relabel",
                "Relabels chain into one move per file: "
                    + Json.Serialize(new object[] { one, two, again, chained })
                    + " "
                    + String.Join(", ", touches)
            );
            Dictionary<string, object> back = Relabel(fixture, second, "GOV", Path.GetFileName(source), sha256);
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(back["cancelled"], true)
                    && (string)back["path"] == source
                    && !map.ContainsKey(second)
                    && LedgerCount(map) == 1,
                "A relabel back to where the file is cancels its move: " + Json.Serialize(back)
            );
            string archivedSource = (string)archived["path"];
            PointArtifact(archived, archivedTarget);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.Exists(SharePath(fixture, archivedTarget))
                    && !File.Exists(SharePath(fixture, archivedSource))
                    && File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, second)),
                "Commit applies the chained move once and leaves the cancelled file in place: " + MoveLines(result)
            );
        }
    }

    // A name another record holds is a collision, worked out locally with nothing queued. A name taken only on the
    // system folder is found at Commit: review, with the record's path and filename back at P, and the review line
    // says compliance status may change.
    private static void RunShareMoveRelabelClash(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-relabel-clash");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Clash"),
                other = CommitDocument(fixture, "Holder");
            string source = (string)artifact["path"],
                target = "Organizations/GOV/GOV DoD Cyber Cert/" + RelabeledName("Clashed", "GOV");
            Dictionary<string, object> collision = null;
            string[] touches = Touches(
                () =>
                    collision = Relabel(fixture, source, "GOV", (string)other["filename"], (string)artifact["sha256"]),
                fixture.Shared
            );
            Assert(
                touches.Length == 0
                    && Equals(collision["collision"], true)
                    && (string)collision["existing"] == (string)other["path"]
                    && (string)collision["path"] == source
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A relabel onto a recorded name is a local collision: " + Json.Serialize(collision)
            );
            Dictionary<string, object> queued = Relabel(
                fixture,
                source,
                "GOV",
                RelabeledName("Clashed", "GOV"),
                (string)artifact["sha256"]
            );
            byte[] foreign = AddSharedFile(fixture, target, "taken on the system folder");
            PointArtifact(artifact, target);
            Dictionary<string, object> result = Publish(fixture);
            var manifest = (Dictionary<string, object>)result["manifest"];
            var recorded = ((object[])((Dictionary<string, object>)((object[])manifest["users"])[0])["artifacts"])
                .Cast<Dictionary<string, object>>()
                .Single(item => ((string)item["path"]).Contains("Clash"));
            string lines = MoveLines(result);
            Assert(
                Equals(queued["queued"], true)
                    && MoveCount(result, "reviewed") == 1
                    && (string)recorded["path"] == source
                    && (string)recorded["filename"] == Path.GetFileName(source)
                    && File.Exists(SharePath(fixture, source))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(foreign)
                    && ReadOnlyPaths(fixture).Contains(source)
                    && (string)ReviewOf(fixture, source)["reason"] == "name taken on the system folder"
                    && lines.Contains(
                        "COMMIT FILE MOVE REVIEW: "
                            + source
                            + " → "
                            + target
                            + " (relabel) not moved: name taken on the system folder; records keep "
                            + source
                            + " and its filename, so compliance status may change"
                    ),
                "A name taken only on the system folder becomes a review with the record put back: "
                    + lines
                    + " "
                    + Json.Serialize(recorded)
            );
            // The move left for review is answered in the Recovery Center before the file is relabeled again.
            string failure = RefusalMessage(() =>
                Relabel(fixture, source, "GOV", RelabeledName("ClashedAgain", "GOV"), (string)artifact["sha256"])
            );
            Assert(
                failure
                    == "InvalidDataException: This file has a move left for review. Choose Try Again or Keep Where It Is in the Recovery Center first.",
                "A relabel of a file with a move left for review is refused: " + failure
            );
        }
    }

    // A record whose path is stale while the map knows the Document by its hash: the relabel queues the move from where
    // the file is without reading the published catalog on the system folder.
    private static void RunShareMoveRelabelStale(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-relabel-stale");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Known");
            string source = (string)artifact["path"],
                stale = "Organizations/GOV/GOV DoD Cyber Cert/Sample_Before_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                target = "Organizations/GOV/GOV DoD Cyber Cert/" + RelabeledName("KnownNew", "GOV");
            Dictionary<string, object> answer = null;
            string[] touches = Touches(
                () =>
                    answer = Relabel(
                        fixture,
                        stale,
                        "GOV",
                        RelabeledName("KnownNew", "GOV"),
                        (string)artifact["sha256"]
                    ),
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(answer["queued"], true)
                    && (string)answer["path"] == target
                    && (string)map[target]["shareSource"] == source
                    && ShareWrites(touches).Length == 0
                    && !touches.Any(touch =>
                        touch.Contains(Path.DirectorySeparatorChar + "System" + Path.DirectorySeparatorChar)
                    ),
                "A stale record of a Document the map knows is relabeled without the published catalog: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(answer)
            );
        }
    }

    // A computer with no local copy (an empty map): a restore-saar (no hash; the last committed records have it) reads
    // the system folder only to find the file and writes nothing; an unrecorded file is hashed once (LEGACY HASH).
    // Commit applies the move.
    private static void RunShareMoveRelabelEmptyMap(string parent)
    {
        MoveFixture fixture = NewMoveFixture(Path.Combine(parent, "share-move-relabel-other"), "system-1");
        PortableStorage first = fixture.Storage;
        Dictionary<string, object> artifact = CommitDocument(fixture, "Elsewhere");
        string stray = DocumentPath("Unrecorded");
        AddSharedFile(fixture, stray, "unrecorded on the system folder");
        first.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
        first.Dispose();
        using (
            var other = new PortableStorage(
                "DOMAIN\\other",
                Path.Combine(Path.GetDirectoryName(fixture.Shared), "other", "mappings.json")
            )
        )
        {
            Assert(
                other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                "The second computer takes Full Access."
            );
            fixture.Storage = other;
            other.VerifyLatest(fixture.SystemId, "system-1");
            string source = (string)artifact["path"],
                target = "Organizations/GOV/GOV DoD Cyber Cert/" + RelabeledName("ElsewhereNew", "GOV");
            Dictionary<string, object> answer = null,
                legacy = null;
            string[] touches = Touches(
                () =>
                {
                    answer = Relabel(fixture, source, "GOV", RelabeledName("ElsewhereNew", "GOV"), null);
                    legacy = Relabel(fixture, stray, "GOV", RelabeledName("UnrecordedNew", "GOV"), null);
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(other, fixture.SystemId);
            Assert(
                Equals(answer["queued"], true)
                    && (string)answer["path"] == target
                    && (string)map[target]["shareMoveSha256"] == (string)artifact["sha256"]
                    && Equals(legacy["legacyHash"], true)
                    && touches.Length > 0
                    && ShareWrites(touches).Length == 0
                    && File.Exists(SharePath(fixture, source)),
                "Relabels on a computer with an empty map write nothing on the system folder: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(answer)
            );
            PointArtifact(artifact, target);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, target))
                    && !File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, stray))
                    && MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 1
                    && Strings(result["moveLines"])
                        .Contains(
                            "COMMIT FILE MOVE REVIEW: "
                                + stray
                                + " → Organizations/GOV/GOV DoD Cyber Cert/"
                                + RelabeledName("UnrecordedNew", "GOV")
                                + " (relabel) not moved: records no longer name this file; records keep "
                                + stray
                        )
                    && Logged(fixture, "LEGACY HASH: " + stray + " hashed from the system folder to queue relabel")
                        == 1,
                "Commit applies the relabel; the unrecorded file is left for review: "
                    + MoveLines(result)
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }
}
