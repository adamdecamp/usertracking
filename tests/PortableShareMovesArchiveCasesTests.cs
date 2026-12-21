using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// More cases of the archive queue branch (local-first PR 8c, PortableShareMovesArchive.cs): layouts outside
// Organizations/, a waiting archive of a same-named file in another organization, archives whose file the page drops
// from the records, a relabel of a file whose archive waits, the local-copy check and a move left for review. The
// fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveArchiveCases(string parent)
    {
        RunShareMoveArchiveOtherLayouts(parent);
        RunShareMoveArchiveOtherOrganization(parent);
        RunShareMoveArchiveDroppedFromRecords(parent);
        RunShareMoveArchiveThenRelabel(parent);
        RunShareMoveArchiveInvalidLocalCopy(parent);
        RunShareMoveArchiveLeftForReview(parent);
    }

    // The ledger holds only paths under Organizations/. A file in an older layout ('User Evidence/<Org>/...' or a
    // top-level '<Org>/...') is archived at once, as before PR 8c, without a ledger entry.
    private static void RunShareMoveArchiveOtherLayouts(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive-layouts");
        using (fixture.Storage)
        {
            foreach (
                string source in new[]
                {
                    "User Evidence/GOV/Sample_Legacy/Sample_Legacy_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                    "GOV/Sample_Top_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                }
            )
            {
                byte[] bytes = AddSharedFile(fixture, source, "layout " + source);
                Dictionary<string, object> archived = null;
                string failure = RefusalMessage(() =>
                    archived = Decode(
                        fixture.Storage.ArchiveEvidence(fixture.SystemId, source, "", false, Sha256(bytes))
                    )
                );
                string target = archived == null ? null : (string)archived["archived"];
                Assert(
                    failure == null
                        && !archived.ContainsKey("queued")
                        && target.Contains(" Archive/")
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                        && !File.Exists(SharePath(fixture, source))
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                    "A file outside Organizations/ is archived at once: " + source + " " + (failure ?? target)
                );
            }
        }
    }

    // A waiting archive answers only for its own Document: a missing file of the same name in another organization is
    // reported missing, not as that archive.
    private static void RunShareMoveArchiveOtherOrganization(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive-cross");
        using (fixture.Storage)
        {
            string name = "Sample_Cross_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                source = "Organizations/GOV/GOV DoD Cyber Cert/" + name,
                other = "Organizations/OTHER/OTHER DoD Cyber Cert/" + name;
            byte[] bytes = AddSharedFile(fixture, source, "cross organization");
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, other)));
            Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, source, "", false, Sha256(bytes)));
            string failure = RefusalMessage(() => fixture.Storage.ArchiveEvidence(fixture.SystemId, other));
            Assert(
                failure == "FileNotFoundException: The selected evidence file no longer exists."
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1,
                "A same-named missing file in another organization is not taken for the waiting archive: " + failure
            );
        }
    }

    // Clean Up's superseded archive and a collision kept-incoming drop the archived file from the records and never
    // record the archive name. The page says so (dropFromRecords), and Commit applies the move.
    private static void RunShareMoveArchiveDroppedFromRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive-dropped");
        using (fixture.Storage)
        {
            Dictionary<string, object> single = CommitDocument(fixture, "DroppedSingle"),
                batch = CommitDocument(fixture, "DroppedBatch");
            string singleSource = (string)single["path"],
                batchSource = (string)batch["path"];
            Dictionary<string, object> queued = Decode(
                fixture.Storage.ArchiveEvidence(
                    fixture.SystemId,
                    singleSource,
                    "",
                    false,
                    (string)single["sha256"],
                    false,
                    true
                )
            );
            var item = new Dictionary<string, object>
            {
                { "action", "archive" },
                { "path", batchSource },
                { "sha256", (string)batch["sha256"] },
                { "dropFromRecords", true },
            };
            var outcome =
                (Dictionary<string, object>)
                    (
                        (object[])
                            Json.DeserializeObject(
                                fixture.Storage.EvidenceActionBatch(
                                    fixture.SystemId,
                                    Encoding.UTF8.GetBytes(Json.Serialize(new object[] { item })),
                                    () => true
                                )
                            )
                    )[0];
            string singleTarget = (string)queued["archived"],
                batchTarget = (string)((Dictionary<string, object>)outcome["result"])["archived"];
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(queued["queued"], true)
                    && Equals(map[singleTarget]["shareMoveRecordsNamedSource"], false)
                    && Equals(map[batchTarget]["shareMoveRecordsNamedSource"], false),
                "An archive the page drops from the records is queued as not named: " + Json.Serialize(outcome)
            );
            fixture.Artifacts.Clear();
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && File.Exists(SharePath(fixture, singleTarget))
                    && !File.Exists(SharePath(fixture, singleSource))
                    && File.Exists(SharePath(fixture, batchTarget))
                    && !File.Exists(SharePath(fixture, batchSource)),
                "Commit applies archives whose files left the records: " + MoveLines(result)
            );
        }
    }

    // A relabel (restore-saar or relabel-user) of a file whose archive waits chains the move in the ledger to the
    // name the route gives the archived file, with nothing done on the system folder; Commit moves P to that name.
    // A relabel of a file with another kind of waiting move is still refused.
    private static void RunShareMoveArchiveThenRelabel(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive-relabel");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Relabel");
            string source = (string)artifact["path"],
                archived =
                    (string)
                        Decode(
                            fixture.Storage.ArchiveEvidence(
                                fixture.SystemId,
                                source,
                                "",
                                false,
                                (string)artifact["sha256"]
                            )
                        )["archived"],
                renamed = "Sample_Restored_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                expected = "Organizations/GOV/GOV Archive/" + fixture.Today + "/" + renamed;
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            Dictionary<string, object> relabeled = null;
            string failure = null;
            string[] touches = Touches(
                () =>
                    failure = RefusalMessage(() =>
                        relabeled = Decode(
                            fixture.Storage.RelabelUserEvidence(
                                fixture.SystemId,
                                archived,
                                "GOV",
                                "DoD Cyber Cert",
                                renamed,
                                (string)artifact["sha256"]
                            )
                        )
                    ),
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                failure == null
                    && (string)relabeled["path"] == expected
                    && touches.Length == 0
                    && map.ContainsKey(expected)
                    && (string)map[expected]["shareSource"] == source
                    && (string)map[expected]["shareMoveAction"] == "relabel"
                    && File.Exists(SharePath(fixture, source)),
                "A relabel of a file whose archive waits is chained in the ledger: "
                    + (failure ?? Json.Serialize(relabeled))
                    + " "
                    + String.Join(", ", touches)
            );
            PointArtifact(artifact, expected);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.ReadAllBytes(SharePath(fixture, expected)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, archived)),
                "Commit moves the file once, to the relabeled archive name: " + MoveLines(result)
            );
            Dictionary<string, object> organized = CommitDocument(fixture, "Organized");
            string organizedSource = (string)organized["path"],
                organizedTarget = "Organizations/GOV/GOV SAAR/" + Path.GetFileName(organizedSource);
            Queue(fixture, organizedSource, organizedTarget, "organize", null);
            // Since PR 8e a relabel of a file whose organize waits chains onto it (PortableShareMovesOrganizeTests.cs).
            string chainedTarget = "Organizations/GOV/GOV DoD Cyber Cert/" + renamed;
            relabeled = Decode(
                fixture.Storage.RelabelUserEvidence(fixture.SystemId, organizedTarget, "GOV", "DoD Cyber Cert", renamed)
            );
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(relabeled["queued"], true)
                    && (string)relabeled["path"] == chainedTarget
                    && !map.ContainsKey(organizedTarget)
                    && (string)map[chainedTarget]["shareSource"] == organizedSource
                    && (string)map[chainedTarget]["shareMoveAction"] == "relabel",
                "A relabel of a file whose organize waits is chained in the ledger: " + Json.Serialize(relabeled)
            );
        }
    }

    // A local copy with the expected bytes that is not valid evidence is refused, as the route refused the file
    // before PR 8c, with no ledger entry and nothing read on the system folder.
    private static void RunShareMoveArchiveInvalidLocalCopy(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive-invalid");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Invalid");
            string source = (string)artifact["path"];
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            byte[] invalid = EvidenceZip("Sample_Invalid.txt", Encoding.UTF8.GetBytes("not a PDF"));
            File.WriteAllBytes(
                Path.Combine(
                    fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                    ((string)map[source]["localPath"]).Replace('/', Path.DirectorySeparatorChar)
                ),
                invalid
            );
            map[source]["publishedSha256"] = Sha256(invalid);
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            string failure = null;
            string[] touches = Touches(
                () => failure = RefusalMessage(() => fixture.Storage.ArchiveEvidence(fixture.SystemId, source)),
                fixture.Shared
            );
            Assert(
                failure != null
                    && failure.StartsWith("InvalidDataException: ", StringComparison.Ordinal)
                    && touches.Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && File.Exists(SharePath(fixture, source)),
                "An invalid local copy with the expected bytes is refused: " + failure
            );
        }
    }

    // An entry whose earlier move is left for review is not queued again until the Recovery Center settles it.
    private static void RunShareMoveArchiveLeftForReview(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive-review");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Review");
            string source = (string)artifact["path"],
                sha256 = (string)artifact["sha256"],
                archived =
                    (string)
                        Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, source, "", false, sha256))[
                            "archived"
                        ];
            PointArtifact(artifact, archived);
            using (Lock(fixture, source))
                Publish(fixture);
            PointArtifact(artifact, source);
            Assert(ReviewOf(fixture, source) != null, "A locked file is left for review.");
            string failure = null;
            string[] touches = Touches(
                () =>
                    failure = RefusalMessage(() =>
                        fixture.Storage.ArchiveEvidence(fixture.SystemId, source, "", false, sha256)
                    ),
                fixture.Shared
            );
            Assert(
                failure
                    == "InvalidDataException: This file has a move left for review. Choose Try Again or Keep Where It Is in the Recovery Center first."
                    && touches.Length == 0
                    && ReviewOf(fixture, source) != null
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, archived)),
                "An archive of a file left for review is refused: " + failure
            );
        }
    }
}
