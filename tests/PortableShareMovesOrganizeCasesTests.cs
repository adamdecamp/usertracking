using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// More cases of Organize and Rename through the move ledger (local-first PR 8e, PortableShareMovesOrganize.cs): a
// rename chained onto a relabel into a new organization, the queue branch's own refusals (an archived file, an invalid
// local copy), an old name (alias) with a live system-folder file, a rename of a waiting move onto a name another
// Document holds, files no record names (moved at once), and a file only the last committed records name (queued, with
// the case-only guard). The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveOrganizeCases(string parent)
    {
        RunShareMoveOrganizeRelabelNewOrganization(parent);
        RunShareMoveOrganizeRefusals(parent);
        RunShareMoveOrganizeAlias(parent);
        RunShareMoveOrganizeWaitingCollision(parent);
        RunShareMoveOrganizeUnrecorded(parent);
        RunShareMoveOrganizeLastCommitted(parent);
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
    // another computer has moved the file back to Q and the records name Q, an organize through Q moves the file at Q,
    // not the map's R, which is gone.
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
            // The other computer's records, pulled here, name Q again (only files the records name are queued).
            File.Move(SharePath(fixture, renamed), SharePath(fixture, organized));
            PointArtifact(artifact, organized);
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            fixture.Revision--;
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

    // System-folder files no record names (such as most loose PDFs the Document Renamer lists) still move at once
    // outside a Full Rescan run, as before PR 8e, until PR 9: Commit applies a move only while a record names it. A
    // rename (single and batched, as Sync sends it), a REWORK marker cleared and an organize each move the file now,
    // with nothing queued and nothing left for the next Commit.
    private static void RunShareMoveOrganizeUnrecorded(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-organize-unrecorded");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                renamed = OrganizeCyber + OrganizeName("LooseRenamed"),
                batched = OrganizeCyber + OrganizeName("LooseBatched"),
                marked = OrganizeCyber + "REWORK_" + OrganizeName("Marked"),
                cleared = OrganizeCyber + OrganizeName("Marked"),
                sorting = OrganizeCyber + OrganizeName("Sorting"),
                organized = OrganizeTraining + OrganizeName("Sorting");
            byte[] looseBytes = AddSharedFile(fixture, loose, "unrecorded loose"),
                markedBytes = AddSharedFile(fixture, marked, "unrecorded rework"),
                sortingBytes = AddSharedFile(fixture, sorting, "unrecorded organize");
            Dictionary<string, object> rename = Rename(fixture, loose, OrganizeName("LooseRenamed")),
                batch = NormalizeBatchItem(fixture, renamed, OrganizeName("LooseBatched")),
                clear = Rename(fixture, marked, OrganizeName("Marked")),
                organize = Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, sorting, "DTA Training"));
            Dictionary<string, object>[] answers = { rename, batch, clear, organize };
            Assert(
                (string)rename["renamed"] == renamed
                    && (string)batch["renamed"] == batched
                    && (string)clear["renamed"] == cleared
                    && (string)organize["organized"] == organized
                    && answers.All(answer => !answer.ContainsKey("queued") && !answer.ContainsKey("collision"))
                    && File.ReadAllBytes(SharePath(fixture, batched)).SequenceEqual(looseBytes)
                    && !File.Exists(SharePath(fixture, loose))
                    && !File.Exists(SharePath(fixture, renamed))
                    && File.ReadAllBytes(SharePath(fixture, cleared)).SequenceEqual(markedBytes)
                    && !File.Exists(SharePath(fixture, marked))
                    && File.ReadAllBytes(SharePath(fixture, organized)).SequenceEqual(sortingBytes)
                    && !File.Exists(SharePath(fixture, sorting))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Files no record names move at once with nothing queued: " + Json.Serialize(answers)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 0
                    && MoveCount(result, "reviewed") == 0
                    && File.Exists(SharePath(fixture, batched))
                    && File.Exists(SharePath(fixture, cleared))
                    && File.Exists(SharePath(fixture, organized)),
                "The next Commit has no move of a file no record names: " + MoveLines(result)
            );
        }
    }

    // A file the working records dropped since the last Commit is still named by the records on the system folder, so
    // its rename is queued (Read-Only never meets a recorded path with no file), on a computer with no local copy and
    // an empty map. There no local check finds a change of letter case only of such a file: the case-only guard alone
    // keeps it out of the ledger, and the route's own branch answers it (a collision with the file itself). A rename
    // back cancels the move; with the local copy of the last committed records gone the move is queued all the same
    // (fail closed); and Commit leaves the move for review with a line that is true of the published records.
    private static void RunShareMoveOrganizeLastCommitted(string parent)
    {
        MoveFixture fixture = NewMoveFixture(Path.Combine(parent, "share-move-organize-last-committed"), "system-1");
        PortableStorage first = fixture.Storage;
        Dictionary<string, object> dropped = CommitDocument(fixture, "Dropped"),
            cased = CommitDocument(fixture, "Cased");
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
            // The page drops both from the working records; the last committed records still name them.
            fixture.Artifacts.Clear();
            other.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            fixture.Revision--;
            string source = (string)dropped["path"],
                target = OrganizeCyber + OrganizeName("Dropped2"),
                casedSource = (string)cased["path"];
            Dictionary<string, object> queued = null;
            string[] touches = Touches(
                () => queued = Rename(fixture, source, OrganizeName("Dropped2")),
                fixture.Shared
            );
            Dictionary<string, object> caseOnly = Rename(
                fixture,
                casedSource,
                Path.GetFileName(casedSource).ToUpperInvariant()
            );
            var map = MoveLedgerMap(other, fixture.SystemId);
            Assert(
                ShareWrites(touches).Length == 0
                    && Equals(queued["queued"], true)
                    && (string)queued["renamed"] == target
                    && (string)map[target]["shareSource"] == source
                    && Equals(map[target]["shareMoveRecordsNamedSource"], true)
                    && (string)map[target]["shareMoveSha256"] == (string)dropped["sha256"]
                    && File.Exists(SharePath(fixture, source))
                    && Equals(caseOnly["collision"], true)
                    && (string)caseOnly["renamed"] == casedSource
                    && !caseOnly.ContainsKey("queued")
                    && File.Exists(SharePath(fixture, casedSource))
                    && LedgerCount(map) == 1,
                "A file only the last committed records name is queued; a case-only rename of it is not: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(new object[] { queued, caseOnly })
            );
            // Renamed back, as the Document Renamer undoes a rename the records cannot follow: the move is cancelled.
            Dictionary<string, object> back = Rename(fixture, target, Path.GetFileName(source));
            Assert(
                Equals(back["cancelled"], true)
                    && (string)back["renamed"] == source
                    && LedgerCount(MoveLedgerMap(other, fixture.SystemId)) == 0
                    && File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, target)),
                "A rename back cancels the queued move: " + Json.Serialize(back)
            );
            // With no readable copy of the last committed records the launcher cannot tell whether they name the
            // file, so it queues the move (fail closed) with the hash read from the file, and moves nothing now.
            string basePath = Path.Combine(
                other.LocalWorkspacePath(fixture.SystemId),
                "System",
                "information-system-user-tracker.base.json"
            );
            byte[] baseBytes = File.ReadAllBytes(basePath),
                baseSum = File.ReadAllBytes(basePath + ".sha256");
            File.Delete(basePath);
            File.Delete(basePath + ".sha256");
            Dictionary<string, object> blind = Rename(fixture, source, OrganizeName("Dropped2"));
            map = MoveLedgerMap(other, fixture.SystemId);
            Assert(
                Equals(blind["queued"], true)
                    && Equals(blind["legacyHash"], true)
                    && (string)blind["renamed"] == target
                    && (string)map[target]["shareSource"] == source
                    && Equals(map[target]["shareMoveRecordsNamedSource"], false)
                    && File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, target)),
                "Unreadable last committed records queue the move and leave the file in place: " + Json.Serialize(blind)
            );
            Rename(fixture, target, Path.GetFileName(source));
            File.WriteAllBytes(basePath, baseBytes);
            File.WriteAllBytes(basePath + ".sha256", baseSum);
            // Queued again with the records readable, then Commit: the published records name neither path, so the
            // move is left for review, and its line says the records no longer name the file and claims no path kept.
            Assert(Equals(Rename(fixture, source, OrganizeName("Dropped2"))["queued"], true), "Queued again.");
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, target))
                    && MoveCount(result, "reviewed") == 1
                    && Strings(result["moveLines"])
                        .Contains(
                            "COMMIT FILE MOVE REVIEW: "
                                + source
                                + " → "
                                + target
                                + " (rename) not moved: records no longer name this file"
                        ),
                "A move of a file the published records dropped is left for review, truthfully: " + MoveLines(result)
            );
        }
    }
}
