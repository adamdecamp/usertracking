using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// More cases of Organize and Rename through the move ledger (local-first PR 8e, PortableShareMovesOrganize.cs): a
// rename chained onto a relabel into a new organization, the queue branch's own refusals (an archived file, an invalid
// local copy), an old name (alias) with a live system-folder file, a rename of a waiting move onto a name another
// Document holds, and an unrecorded file renamed with no record naming it at Commit. The fixture is in
// PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveOrganizeCases(string parent)
    {
        RunShareMoveOrganizeRelabelNewOrganization(parent);
        RunShareMoveOrganizeRefusals(parent);
        RunShareMoveOrganizeAlias(parent);
        RunShareMoveOrganizeWaitingCollision(parent);
        RunShareMoveOrganizeUnrecorded(parent);
    }

    private const string OrganizeAgreement = "Organizations/GOV/GOV User Agreement/";

    // A rename of a file whose relabel into an organization with no folder on the system folder waits stays a relabel:
    // Commit makes the new organization's document-type folders, and a review would name the relabel.
    private static void RunShareMoveOrganizeRelabelNewOrganization(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-neworg");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "NewOrg");
            string source = (string)artifact["path"],
                folder = "Organizations/NEWORG/NEWORG DoD Cyber Cert/",
                relabeled = folder + RelabeledName("NewOrg", "NEWORG"),
                renamed = folder + RelabeledName("NewOrg2", "NEWORG");
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            Relabel(fixture, source, "NEWORG", RelabeledName("NewOrg", "NEWORG"), (string)artifact["sha256"]);
            Dictionary<string, object> rename = Rename(fixture, relabeled, RelabeledName("NewOrg2", "NEWORG"));
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(rename["queued"], true)
                    && (string)rename["renamed"] == renamed
                    && LedgerCount(map) == 1
                    && (string)map[renamed]["shareSource"] == source
                    && (string)map[renamed]["shareMoveAction"] == "relabel",
                "A rename chained onto a waiting relabel keeps the relabel: "
                    + Json.Serialize(new object[] { rename, map })
            );
            PointArtifact(artifact, renamed);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, source))
                    && Directory.Exists(Path.Combine(fixture.Shared, "Organizations", "NEWORG", "NEWORG SAAR")),
                "Commit applies the relabel and makes the new organization's folders: " + MoveLines(result)
            );
        }
    }

    // Committed files with no waiting move: an organize or rename of an archived file is refused before anything is
    // queued, and so is an organize whose local copy (with the expected bytes) is not valid evidence.
    private static void RunShareMoveOrganizeRefusals(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-refusals");
        using (fixture.Storage)
        {
            Dictionary<string, object> archivedDocument = CommitDocument(fixture, "Archived"),
                invalidDocument = CommitDocument(fixture, "BadCopy");
            string archived = (string)
                Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, (string)archivedDocument["path"]))["archived"];
            PointArtifact(archivedDocument, archived);
            Dictionary<string, object> applied = Publish(fixture);
            Assert(
                MoveCount(applied, "applied") == 1 && File.Exists(SharePath(fixture, archived)),
                "The archive is applied: " + MoveLines(applied)
            );
            string invalidSource = (string)invalidDocument["path"];
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            byte[] invalid = EvidenceZip("Sample_BadCopy.txt", Encoding.UTF8.GetBytes("not a PDF"));
            File.WriteAllBytes(
                Path.Combine(
                    fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                    ((string)map[invalidSource]["localPath"]).Replace('/', Path.DirectorySeparatorChar)
                ),
                invalid
            );
            map[invalidSource]["publishedSha256"] = Sha256(invalid);
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            string[] refusals = null;
            string[] touches = Touches(
                () =>
                    refusals = new[]
                    {
                        RefusalMessage(() => fixture.Storage.OrganizeEvidence(fixture.SystemId, archived, "SAAR")),
                        RefusalMessage(() => Rename(fixture, archived, OrganizeName("Archived2"))),
                        RefusalMessage(() =>
                            fixture.Storage.OrganizeEvidence(fixture.SystemId, invalidSource, "DTA Training")
                        ),
                    },
                fixture.Shared
            );
            Assert(
                refusals[0]
                    == "InvalidDataException: "
                        + "Only active evidence or corrected REWORK-marked evidence can be organized by document type."
                    && refusals[1]
                        == "InvalidDataException: Only active evidence or REWORK-marked evidence can be normalized."
                    && refusals[2] != null
                    && refusals[2].StartsWith("InvalidDataException: ", StringComparison.Ordinal)
                    && ShareWrites(touches).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && File.Exists(SharePath(fixture, archived))
                    && File.Exists(SharePath(fixture, invalidSource)),
                "An archived file and an invalid local copy are refused with nothing queued: "
                    + String.Join(" | ", refusals)
            );
        }
    }

    // An organize P to Q then a normalize Q to R in one session leave Q as an alias of the committed entry R. Once
    // another computer has moved the file back to Q, an organize through Q moves the file at Q, not the map's R, which
    // is gone.
    private static void RunShareMoveOrganizeAlias(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-alias");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "AliasOrg");
            string source = (string)artifact["path"],
                organized = OrganizeTraining + Path.GetFileName(source),
                renamed = OrganizeTraining + OrganizeName("AliasOrgR"),
                target = OrganizeAgreement + Path.GetFileName(source);
            fixture.Storage.OrganizeEvidence(fixture.SystemId, source, "DTA Training");
            Rename(fixture, organized, OrganizeName("AliasOrgR"));
            PointArtifact(artifact, renamed);
            Dictionary<string, object> first = Publish(fixture);
            var applied = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                MoveCount(first, "applied") == 1
                    && applied.ContainsKey(renamed)
                    && applied[renamed].ContainsKey("aliases")
                    && Strings(applied[renamed]["aliases"]).Contains(organized),
                "The chained move is applied and the committed entry keeps Q as an alias: "
                    + MoveLines(first)
                    + " "
                    + Json.Serialize(applied)
            );
            File.Move(SharePath(fixture, renamed), SharePath(fixture, organized));
            Dictionary<string, object> again = Decode(
                fixture.Storage.OrganizeEvidence(fixture.SystemId, organized, "User Agreement")
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(again["queued"], true)
                    && (string)again["organized"] == target
                    && map.ContainsKey(target)
                    && (string)map[target]["shareSource"] == organized,
                "An organize through an alias moves the file the system folder holds at that name: "
                    + Json.Serialize(new object[] { again, map })
            );
        }
    }

    // A rename of a file whose move waits, onto a name another Document holds, is a local collision with the ledger
    // unchanged.
    private static void RunShareMoveOrganizeWaitingCollision(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-waiting-collision");
        using (fixture.Storage)
        {
            Dictionary<string, object> moving = CommitDocument(fixture, "Waiting"),
                holder = CommitDocument(fixture, "Holder");
            string source = (string)moving["path"],
                relabeled = OrganizeCyber + RelabeledName("Waiting2", "GOV");
            Relabel(fixture, source, "GOV", RelabeledName("Waiting2", "GOV"), (string)moving["sha256"]);
            string before = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Dictionary<string, object> answer = Rename(fixture, relabeled, (string)holder["filename"]);
            Assert(
                Equals(answer["collision"], true)
                    && (string)answer["existing"] == (string)holder["path"]
                    && (string)answer["renamed"] == relabeled
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == before,
                "A rename of a waiting move onto another Document's name is a collision: " + Json.Serialize(answer)
            );
        }
    }

    // A REWORK-marked file on the system folder that no record names has its marker cleared at Commit only if a record
    // then names the new name: otherwise the move is left for review, and the review says the records did not name
    // the file when the move was queued (not that they no longer name it).
    private static void RunShareMoveOrganizeUnrecorded(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-unrecorded");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string marked = OrganizeCyber + "REWORK_" + OrganizeName("Loose"),
                cleared = OrganizeCyber + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, marked, "unrecorded rework");
            Dictionary<string, object> clear = Rename(fixture, marked, OrganizeName("Loose"));
            Dictionary<string, object> result = Publish(fixture);
            Dictionary<string, object> review = ReviewOf(fixture, marked);
            Assert(
                Equals(clear["queued"], true)
                    && (string)clear["renamed"] == cleared
                    && MoveCount(result, "reviewed") == 1
                    && review != null
                    && (string)review["reason"] == "no record names this file"
                    && Equals(review["recordsNamedSource"], false)
                    && File.ReadAllBytes(SharePath(fixture, marked)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, cleared)),
                "An unrecorded file renamed with no record naming it is left for review: "
                    + MoveLines(result)
                    + " "
                    + Json.Serialize(review)
            );
        }
    }
}
