using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Organize and Rename of a committed Document through the move ledger (local-first PR 8e,
// PortableShareMovesOrganize.cs): the organize and normalize routes queue the move and change nothing on the system
// folder; Commit applies it, and a name taken only on the system folder becomes a review with the records put back.
// The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveOrganize(string parent)
    {
        RunShareMoveOrganizeThenNormalize(parent);
        RunShareMoveOrganizeClash(parent);
        RunShareMoveOrganizeSameFolder(parent);
        RunShareMoveOrganizeChains(parent);
    }

    private const string OrganizeTraining = "Organizations/GOV/GOV DTA Training/";
    private const string OrganizeCyber = "Organizations/GOV/GOV DoD Cyber Cert/";

    private static string OrganizeName(string tag)
    {
        return "Sample_" + tag + "_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
    }

    private static Dictionary<string, object> OrganizeBatchItem(MoveFixture fixture, string path, string folder)
    {
        var item = new Dictionary<string, object> { { "path", path }, { "folder", folder } };
        return BatchOutcome(
            fixture.Storage.OrganizeEvidenceBatch(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(Json.Serialize(new object[] { item })),
                () => true
            )
        );
    }

    private static Dictionary<string, object> NormalizeBatchItem(MoveFixture fixture, string path, string filename)
    {
        var item = new Dictionary<string, object> { { "path", path }, { "filename", filename } };
        return BatchOutcome(
            fixture.Storage.NormalizeEvidenceFilenameBatch(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(Json.Serialize(new object[] { item })),
                () => true
            )
        );
    }

    private static Dictionary<string, object> BatchOutcome(string response)
    {
        var outcome = (Dictionary<string, object>)((object[])Json.DeserializeObject(response))[0];
        Assert(Equals(outcome["ok"], true), "The batch item succeeds: " + Json.Serialize(outcome));
        return (Dictionary<string, object>)outcome["result"];
    }

    private static Dictionary<string, object> Rename(MoveFixture fixture, string path, string filename)
    {
        return Decode(fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, path, filename));
    }

    // A Sync organizes a committed Document into another document-type folder and then normalizes its name (the
    // batches, as Sync sends them): one ledger entry P to R, nothing on the system folder, and Read-Only keeps P until
    // Commit applies the one move. Inside a Full Rescan run both still move at once (PR 9 scope).
    private static void RunShareMoveOrganizeThenNormalize(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Sorted");
            string source = (string)artifact["path"],
                organized = OrganizeTraining + Path.GetFileName(source),
                renamedName = "Sample_Sorted_(GOV)_DTA_Training_03JAN2026.pdf.zip",
                renamed = OrganizeTraining + renamedName;
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            Dictionary<string, object> organize = null,
                normalize = null,
                again = null;
            string[] touches = Touches(
                () =>
                {
                    organize = OrganizeBatchItem(fixture, source, "DTA Training");
                    normalize = NormalizeBatchItem(fixture, (string)organize["organized"], renamedName);
                    // The next Sync still sees P on the system folder and asks again: the same R, no second entry.
                    again = Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, source, "DTA Training"));
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                touches.Length == 0
                    && (string)organize["organized"] == organized
                    && Equals(organize["queued"], true)
                    && (string)normalize["renamed"] == renamed
                    && Equals(normalize["queued"], true)
                    && (string)again["organized"] == renamed
                    && LedgerCount(map) == 1
                    && !map.ContainsKey(organized)
                    && (string)map[renamed]["shareSource"] == source
                    && (string)map[renamed]["shareMoveAction"] == "rename"
                    && Equals(map[renamed]["shareMoveRecordsNamedSource"], true)
                    && (string)map[renamed]["shareMoveSha256"] == (string)artifact["sha256"]
                    && File.Exists(SharePath(fixture, source))
                    && !Directory.Exists(Path.GetDirectoryName(SharePath(fixture, renamed)))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, renamed).SequenceEqual(bytes),
                "An organize then a normalize of a committed Document leave one move P to R and touch nothing: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(new object[] { organize, normalize, again })
            );
            PointArtifact(artifact, renamed);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, organized))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { renamed })
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit applies the one move: " + MoveLines(result)
            );
            // Inside a Full Rescan run the organize and the normalize still move at once, with no ledger entry.
            string back = OrganizeCyber + renamedName,
                backRenamed = OrganizeCyber + OrganizeName("Sorted");
            Dictionary<string, object> immediate = Decode(
                    fixture.Storage.OrganizeEvidence(fixture.SystemId, renamed, "DoD Cyber Cert", true)
                ),
                immediateRename = Decode(
                    fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, back, OrganizeName("Sorted"), true)
                );
            Assert(
                (string)immediate["organized"] == back
                    && !immediate.ContainsKey("queued")
                    && (string)immediateRename["renamed"] == backRenamed
                    && !immediateRename.ContainsKey("queued")
                    && File.Exists(SharePath(fixture, backRenamed))
                    && !File.Exists(SharePath(fixture, renamed))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Inside a Full Rescan run organize and normalize move at once: "
                    + Json.Serialize(new object[] { immediate, immediateRename })
            );
        }
    }

    // A canonical name another Document holds (a recorded or committed name) is a collision, worked out locally with
    // nothing queued, for a committed Document and for a local intake file (Fact 4: the local check once looked only at
    // the local organization folder). A name taken only on the system folder is found at Commit: review, with the
    // records' path and filename back at P.
    private static void RunShareMoveOrganizeClash(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-clash");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Clash"),
                other = CommitDocument(fixture, "Holder");
            string source = (string)artifact["path"],
                holder = (string)other["path"];
            Dictionary<string, object> collision = null;
            string[] touches = Touches(
                () => collision = Rename(fixture, source, (string)other["filename"]),
                fixture.Shared
            );
            Assert(
                touches.Length == 0
                    && Equals(collision["collision"], true)
                    && (string)collision["existing"] == holder
                    && (string)collision["renamed"] == source
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A rename onto a committed name is a local collision: " + Json.Serialize(collision)
            );
            // A local intake file with the committed Document's name: Organize and Normalize report the collision
            // instead of registering a second file under that name.
            string organizationRoot = Path.Combine(
                fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                "Organizations",
                "GOV"
            );
            string holderName = (string)other["filename"],
                localName = OrganizeName("Local");
            File.WriteAllBytes(
                Path.Combine(organizationRoot, holderName),
                TimestampedEvidenceZip(holderName.Replace(".pdf.zip", ".pdf"), TaggedPdf("local clash"), 5)
            );
            byte[] localBytes = TimestampedEvidenceZip(
                localName.Replace(".pdf.zip", ".pdf"),
                TaggedPdf("local rename"),
                5
            );
            File.WriteAllBytes(Path.Combine(organizationRoot, localName), localBytes);
            string holderEntry = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)[holder]),
                sourceEntry = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)[source]);
            Dictionary<string, object> localOrganize = Decode(
                    fixture.Storage.OrganizeEvidence(
                        fixture.SystemId,
                        "Organizations/GOV/" + holderName,
                        "DoD Cyber Cert"
                    )
                ),
                localOrganized = Decode(
                    fixture.Storage.OrganizeEvidence(
                        fixture.SystemId,
                        "Organizations/GOV/" + localName,
                        "DoD Cyber Cert"
                    )
                ),
                localRename = Decode(
                    fixture.Storage.NormalizeEvidenceFilename(
                        fixture.SystemId,
                        (string)localOrganized["organized"],
                        Path.GetFileName(source)
                    )
                );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(localOrganize["collision"], true)
                    && (string)localOrganize["existing"] == holder
                    && (string)localOrganized["organized"] == OrganizeCyber + localName
                    && Equals(localRename["collision"], true)
                    && (string)localRename["existing"] == source
                    && File.Exists(Path.Combine(organizationRoot, holderName))
                    && Json.Serialize(map[holder]) == holderEntry
                    && Json.Serialize(map[source]) == sourceEntry,
                "A local Organize or Normalize onto a committed name is a collision: "
                    + Json.Serialize(new object[] { localOrganize, localOrganized, localRename })
            );
            File.Delete(Path.Combine(organizationRoot, holderName));
            // The local file is a new Document of its own, recorded for the next Commit.
            fixture.Artifacts.Add(
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", localName },
                    { "path", OrganizeCyber + localName },
                    { "sha256", Sha256(localBytes) },
                }
            );
            // Names free locally but taken on the system folder: the rename and the organize are queued, and Commit
            // leaves both for review with the records put back.
            string renamed = OrganizeCyber + "Sample_Clash_(GOV)_DoD_Cyber_Cert_03JAN2026.pdf.zip",
                organized = OrganizeTraining + Path.GetFileName(holder);
            Dictionary<string, object> queuedRename = Rename(fixture, source, Path.GetFileName(renamed)),
                queuedOrganize = Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, holder, "DTA Training"));
            byte[] foreignRename = AddSharedFile(fixture, renamed, "taken on the system folder"),
                foreignOrganize = AddSharedFile(fixture, organized, "also taken on the system folder");
            PointArtifact(artifact, renamed);
            PointArtifact(other, organized);
            Dictionary<string, object> result = Publish(fixture);
            var recorded = (
                (object[])
                    (
                        (Dictionary<string, object>)
                            ((object[])((Dictionary<string, object>)result["manifest"])["users"])[0]
                    )["artifacts"]
            )
                .Cast<Dictionary<string, object>>()
                .ToArray();
            string lines = MoveLines(result);
            Assert(
                Equals(queuedRename["queued"], true)
                    && Equals(queuedOrganize["queued"], true)
                    && MoveCount(result, "reviewed") == 2
                    && recorded.Any(item =>
                        (string)item["path"] == source && (string)item["filename"] == Path.GetFileName(source)
                    )
                    && recorded.Any(item => (string)item["path"] == holder)
                    && File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, holder))
                    && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(foreignRename)
                    && File.ReadAllBytes(SharePath(fixture, organized)).SequenceEqual(foreignOrganize)
                    && ReadOnlyPaths(fixture).Contains(source)
                    && (string)ReviewOf(fixture, source)["reason"] == "name taken on the system folder"
                    && (string)ReviewOf(fixture, holder)["action"] == "organize"
                    && lines.Contains(
                        "COMMIT FILE MOVE REVIEW: "
                            + source
                            + " → "
                            + renamed
                            + " (rename) not moved: name taken on the system folder; records keep "
                            + source
                            + " and its filename, so compliance status may change"
                    )
                    && lines.Contains(
                        "COMMIT FILE MOVE REVIEW: "
                            + holder
                            + " → "
                            + organized
                            + " (organize) not moved: name taken on the system folder; records keep "
                            + holder
                    ),
                "Names taken only on the system folder become reviews with the records put back: "
                    + lines
                    + " "
                    + Json.Serialize(recorded)
            );
            string failure = RefusalMessage(() => Rename(fixture, source, OrganizeName("ClashAgain")));
            Assert(
                failure
                    == "InvalidDataException: This file has a move left for review. Choose Try Again or Keep Where It Is in the Recovery Center first.",
                "A rename of a file with a move left for review is refused: " + failure
            );
        }
    }

    // Renames in the same folder after a Commit: each is queued from the committed name and applied by the next Commit.
    // A REWORK-marked file on the system folder that an older record names with no hash has its marker cleared the same
    // way, with its hash read once (LEGACY HASH). A change of letter case only is not queued: the route's own branch
    // answers it (a collision with the file itself).
    private static void RunShareMoveOrganizeSameFolder(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-rename");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Same");
            string source = (string)artifact["path"],
                first = OrganizeCyber + OrganizeName("SameOne"),
                second = OrganizeCyber + OrganizeName("SameTwo"),
                marked = OrganizeCyber + "REWORK_" + OrganizeName("Fixed"),
                cleared = OrganizeCyber + OrganizeName("Fixed");
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source)),
                markedBytes = AddSharedFile(fixture, marked, "rework cleared");
            // An older record names the REWORK-marked file with no hash (saved locally, not yet committed).
            var recordedMarked = new Dictionary<string, object>
            {
                { "kind", "DoD Cyber Cert" },
                { "filename", Path.GetFileName(marked) },
                { "path", marked },
            };
            fixture.Artifacts.Add(recordedMarked);
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            fixture.Revision--;
            Dictionary<string, object> one = null,
                clear = null;
            string[] touches = Touches(
                () =>
                {
                    one = Rename(fixture, source, OrganizeName("SameOne"));
                    clear = Rename(fixture, marked, OrganizeName("Fixed"));
                },
                fixture.Shared
            );
            Assert(
                ShareWrites(touches).Length == 0
                    && (string)one["renamed"] == first
                    && Equals(one["queued"], true)
                    && (string)clear["renamed"] == cleared
                    && Equals(clear["queued"], true)
                    && Equals(clear["legacyHash"], true)
                    && File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, marked)),
                "Renames of committed and system-folder files are queued with no system-folder write: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(new object[] { one, clear })
            );
            PointArtifact(artifact, first);
            PointArtifact(recordedMarked, cleared);
            recordedMarked["sha256"] = Sha256(markedBytes);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && File.ReadAllBytes(SharePath(fixture, first)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, source))
                    && File.ReadAllBytes(SharePath(fixture, cleared)).SequenceEqual(markedBytes)
                    && !File.Exists(SharePath(fixture, marked))
                    && AuditActions(fixture)
                        .Any(action => action.StartsWith("LEGACY HASH: " + marked + " hashed from the system folder"))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit applies the same-folder renames: " + MoveLines(result)
            );
            Dictionary<string, object> two = Rename(fixture, first, OrganizeName("SameTwo"));
            PointArtifact(artifact, second);
            result = Publish(fixture);
            Assert(
                Equals(two["queued"], true)
                    && MoveCount(result, "applied") == 1
                    && File.ReadAllBytes(SharePath(fixture, second)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, first))
                    && ReadOnlyPaths(fixture).Contains(second),
                "A second rename after Commit is queued from the committed name and applied: " + MoveLines(result)
            );
            // Only the letter case changes: P and R are one file on the system folder, so nothing is queued and the
            // route's own branch answers as before 8e (a collision with the file itself).
            string upper = OrganizeCyber + OrganizeName("SAMETWO");
            Dictionary<string, object> caseOnly = Rename(fixture, second, Path.GetFileName(upper));
            Assert(
                Equals(caseOnly["collision"], true)
                    && (string)caseOnly["renamed"] == second
                    && File.Exists(SharePath(fixture, second))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A change of letter case only is not queued: " + Json.Serialize(caseOnly)
            );
            // The same for a system-folder file no record names, which the route's own branch handles at once (the
            // guard itself is reached without a local check in RunShareMoveOrganizeLastCommitted).
            string loose = OrganizeCyber + OrganizeName("Loose");
            AddSharedFile(fixture, loose, "case only");
            Dictionary<string, object> looseCase = Rename(fixture, loose, OrganizeName("LOOSE"));
            Assert(
                Equals(looseCase["collision"], true)
                    && (string)looseCase["renamed"] == loose
                    && File.Exists(SharePath(fixture, loose))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A change of letter case only of a file no record names is not queued: " + Json.Serialize(looseCase)
            );
        }
    }

    // Chains in both directions: a relabel of a waiting organize, a rename of a waiting relabel (then asked again from
    // P, then back to P, which cancels), an archive of a waiting rename. An organize or rename of an archived file is
    // refused, as on the system folder, and Rework still refuses a waiting move.
    private static void RunShareMoveOrganizeChains(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-chain");
        using (fixture.Storage)
        {
            Dictionary<string, object> a = CommitDocument(fixture, "ChainA"),
                b = CommitDocument(fixture, "ChainB"),
                c = CommitDocument(fixture, "ChainC");
            string aSource = (string)a["path"],
                bSource = (string)b["path"],
                cSource = (string)c["path"],
                aTarget = OrganizeCyber + OrganizeName("ChainA2"),
                bRelabeled = OrganizeCyber + OrganizeName("ChainB2"),
                bRenamed = OrganizeCyber + OrganizeName("ChainB3"),
                cRenamed = OrganizeCyber + OrganizeName("ChainC2");
            Dictionary<string, object> organize = null,
                relabel = null,
                bRelabel = null,
                bRename = null,
                bAgain = null,
                cRename = null,
                cArchive = null;
            string[] touches = Touches(
                () =>
                {
                    organize = Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, aSource, "DTA Training"));
                    relabel = Relabel(fixture, (string)organize["organized"], "GOV", OrganizeName("ChainA2"), null);
                    bRelabel = Relabel(fixture, bSource, "GOV", OrganizeName("ChainB2"), (string)b["sha256"]);
                    bRename = Rename(fixture, bRelabeled, OrganizeName("ChainB3"));
                    bAgain = Rename(fixture, bSource, OrganizeName("ChainB3"));
                    cRename = Rename(fixture, cSource, OrganizeName("ChainC2"));
                    cArchive = Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, cRenamed));
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            string cArchived = (string)cArchive["archived"];
            Assert(
                touches.Length == 0
                    && Equals(relabel["queued"], true)
                    && (string)relabel["path"] == aTarget
                    && (string)map[aTarget]["shareSource"] == aSource
                    && (string)map[aTarget]["shareMoveAction"] == "relabel"
                    && (string)bRename["renamed"] == bRenamed
                    && (string)bAgain["renamed"] == bRenamed
                    && Equals(bAgain["alreadyCompleted"], true)
                    && Equals(bAgain["queued"], true)
                    && !map.ContainsKey(bRelabeled)
                    && (string)map[bRenamed]["shareSource"] == bSource
                    && (string)map[bRenamed]["shareMoveAction"] == "relabel"
                    && Equals(cRename["queued"], true)
                    && cArchived.StartsWith("Organizations/GOV/GOV Archive/", StringComparison.Ordinal)
                    && cArchived.EndsWith(OrganizeName("ChainC2"), StringComparison.Ordinal)
                    && (string)map[cArchived]["shareSource"] == cSource
                    && !map.ContainsKey(cRenamed)
                    && LedgerCount(map) == 3,
                "Organize, rename, relabel and archive chain into one move per file: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(new object[] { organize, relabel, bRelabel, bRename, bAgain, cRename, cArchive })
            );
            // A change of letter case only of the waiting name is a collision with the file itself, as for a file with
            // no waiting move: nothing is renamed, so no answer may read as a rename.
            string ledgerBefore = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Dictionary<string, object> caseOnly = Rename(fixture, bRenamed, OrganizeName("CHAINB3"));
            Assert(
                Equals(caseOnly["collision"], true)
                    && (string)caseOnly["existing"] == bRenamed
                    && (string)caseOnly["renamed"] == bRenamed
                    && !caseOnly.ContainsKey("alreadyCompleted")
                    && !caseOnly.ContainsKey("queued")
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == ledgerBefore,
                "A case-only rename of a waiting name is a collision: " + Json.Serialize(caseOnly)
            );
            Dictionary<string, object> cancel = Rename(fixture, bRenamed, Path.GetFileName(bSource));
            string[] refusals =
            {
                RefusalMessage(() => Rename(fixture, cArchived, OrganizeName("ChainC3"))),
                RefusalMessage(() => fixture.Storage.OrganizeEvidence(fixture.SystemId, cSource, "SAAR")),
                RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, aTarget)),
            };
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(cancel["cancelled"], true)
                    && Equals(cancel["queued"], true)
                    && (string)cancel["renamed"] == bSource
                    && LedgerCount(map) == 2
                    && refusals[0]
                        == "InvalidDataException: Only active evidence or REWORK-marked evidence can be normalized."
                    && refusals[1]
                        == "InvalidDataException: Only active evidence or corrected REWORK-marked evidence can be organized by document type."
                    && refusals[2]
                        == "InvalidDataException: This file moves at the next Commit. Commit first, then change it again.",
                "A rename back to P cancels; an archived file is not organized or renamed; Rework refuses: "
                    + Json.Serialize(cancel)
                    + " "
                    + String.Join(" | ", refusals)
            );
            byte[] aBytes = File.ReadAllBytes(SharePath(fixture, aSource)),
                cBytes = File.ReadAllBytes(SharePath(fixture, cSource));
            PointArtifact(a, aTarget);
            PointArtifact(c, cArchived);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && File.ReadAllBytes(SharePath(fixture, aTarget)).SequenceEqual(aBytes)
                    && !File.Exists(SharePath(fixture, aSource))
                    && File.ReadAllBytes(SharePath(fixture, cArchived)).SequenceEqual(cBytes)
                    && !File.Exists(SharePath(fixture, cSource))
                    && File.Exists(SharePath(fixture, bSource))
                    && !File.Exists(SharePath(fixture, bRenamed))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit applies each chained move once and leaves the cancelled file in place: " + MoveLines(result)
            );
        }
    }
}
