using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// More cases of Organize and Rename through the move ledger (local-first PR 8e, PortableShareMovesOrganize.cs): a
// rename chained onto a relabel into a new organization, the queue branch's own refusals (an archived file, an invalid
// local copy), an old name (alias) with a live system-folder file, a rename of a waiting move onto a name another
// Document holds, and a file only the last committed records name (queued, with the case-only guard). Files no record
// names are in PortableShareMovesUnrecordedTests.cs. The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveOrganizeCases(string parent)
    {
        RunShareMoveOrganizeRelabelNewOrganization(parent);
        RunShareMoveOrganizeRefusals(parent);
        RunShareMoveOrganizeAlias(parent);
        RunShareMoveOrganizeWaitingCollision(parent);
        RunShareMoveUnrecorded(parent);
        RunShareMoveSettle(parent);
        RunShareMoveStopped(parent);
        RunShareMoveNameOwner(parent);
        RunShareMoveOrganizeLastCommitted(parent);
        RunShareMoveRenameHashes(parent);
        RunShareMoveRecordsDisagree(parent);
        RunShareMoveRecordsDisagreeReplaced(parent);
        RunMissingHashCountAudit(parent);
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
            // The other computer's records, pulled here, name Q again.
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

    // A file the working records dropped since the last Commit is still named by the records on the system folder, so
    // its rename is queued (Read-Only never meets a recorded path with no file), on a computer with no local copy and
    // an empty map. There no local check finds a change of letter case only of such a file: the case-only guard alone
    // keeps it out of the ledger (a collision with the file itself). A rename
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

    // The answer of a queued rename gives the hashes of the file: those of its receipt (the ZIP and the PDF in it), the
    // one hash the records give a file with no receipt here, or that of the file read. The hash of another record at the
    // path of a file with a receipt is not among them, also when the last committed records have that record. A repeat,
    // a chained rename, a cancel and an organize answer the same; a collision, which changes no record, gives none.
    private static void RunShareMoveRenameHashes(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-rename-hashes");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Hashes");
            string source = (string)artifact["path"],
                hash = (string)artifact["sha256"],
                loose = OrganizeCyber + OrganizeName("HashLoose"),
                recorded = OrganizeCyber + OrganizeName("HashRecorded"),
                pdf = (string)MoveLedgerMap(fixture.Storage, fixture.SystemId)[source]["pdfSha256"];
            byte[] looseBytes = AddSharedFile(fixture, loose, "rename hash read"),
                recordedBytes = AddSharedFile(fixture, recorded, "rename hash recorded");
            // Another Document's record at the same path, first in the records.
            var other = new Dictionary<string, object>(artifact);
            other["sha256"] = new string('b', 64);
            fixture.Artifacts.Insert(0, other);
            fixture.Artifacts.Add(
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", Path.GetFileName(recorded) },
                    { "path", recorded },
                    { "sha256", Sha256(recordedBytes) },
                }
            );
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).Count(path => path == source) == 2,
                "The committed records name the old path twice: " + String.Join(", ", ReadOnlyPaths(fixture))
            );
            var answers = new List<Dictionary<string, object>>();
            Dictionary<string, object> read = null,
                fromRecord = null,
                collision = null,
                organize = null;
            string[] touches = Touches(
                () =>
                {
                    answers.Add(NormalizeBatchItem(fixture, source, OrganizeName("Hashes2")));
                    answers.Add(Rename(fixture, source, OrganizeName("Hashes2")));
                    answers.Add(Rename(fixture, OrganizeCyber + OrganizeName("Hashes2"), OrganizeName("Hashes3")));
                    collision = Rename(fixture, OrganizeCyber + OrganizeName("Hashes3"), Path.GetFileName(recorded));
                    answers.Add(Rename(fixture, OrganizeCyber + OrganizeName("Hashes3"), Path.GetFileName(source)));
                    fromRecord = Rename(fixture, recorded, OrganizeName("HashRecorded2"));
                    read = Rename(fixture, loose, OrganizeName("HashLoose2"));
                    organize = Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, source, "DTA Training"));
                },
                fixture.Shared
            );
            Assert(
                IsSha256(pdf)
                    && pdf != hash
                    && answers.All(answer =>
                        Equals(answer["queued"], true)
                        && answer.ContainsKey("sha256")
                        && new HashSet<string>(Strings(answer["sha256"])).SetEquals(new[] { hash, pdf })
                    )
                    && Equals(answers[1]["alreadyCompleted"], true)
                    && Equals(answers[3]["cancelled"], true)
                    && Strings(fromRecord["sha256"]).SequenceEqual(new[] { Sha256(recordedBytes) })
                    && Equals(read["legacyHash"], true)
                    && Strings(read["sha256"]).SequenceEqual(new[] { Sha256(looseBytes) })
                    && Equals(collision["collision"], true)
                    && !collision.ContainsKey("sha256")
                    && Equals(organize["queued"], true)
                    && new HashSet<string>(Strings(organize["sha256"])).SetEquals(new[] { hash, pdf })
                    && ShareWrites(touches).Length == 0,
                "A queued rename answers with the hashes of its own file only: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(new object[] { answers, fromRecord, read, collision, organize })
            );
        }
    }

    // Loose PDFs with no receipt here, each named by two records with different hashes, another Document's first: the
    // records do not say which hash is the file's, so it is read once when its move is queued, and the answer of the
    // rename, also of one chained onto a waiting organize or relabel, gives that hash alone. Records that give one hash
    // are believed with no read.
    private static void RunShareMoveRecordsDisagree(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-records-disagree");
        using (fixture.Storage)
        {
            string[] tags = { "Renamed", "Organized", "Relabeled", "Archived", "Agreed" };
            string[] paths = tags.Select(tag => OrganizeCyber + LooseName(tag)).ToArray(),
                hashes = new string[tags.Length];
            CommitDocument(fixture, "DisagreeFirst");
            for (int index = 0; index < tags.Length; index++)
            {
                byte[] bytes = TaggedPdf("records disagree " + tags[index]);
                File.WriteAllBytes(SharePath(fixture, paths[index]), bytes);
                hashes[index] = Sha256(bytes);
                string first = tags[index] == "Agreed" ? hashes[index].ToUpperInvariant() : new string('b', 64);
                foreach (string hash in new[] { first, hashes[index] })
                    fixture.Artifacts.Add(
                        new Dictionary<string, object>
                        {
                            { "kind", "DoD Cyber Cert" },
                            { "filename", Path.GetFileName(paths[index]) },
                            { "path", paths[index] },
                            { "sha256", hash },
                        }
                    );
            }
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            fixture.Revision--;
            var answers = new List<Dictionary<string, object>>();
            string[] touches = Touches(
                () =>
                {
                    answers.Add(Rename(fixture, paths[0], LooseName("Renamed2")));
                    fixture.Storage.OrganizeEvidence(fixture.SystemId, paths[1], "DTA Training");
                    answers.Add(
                        Rename(fixture, OrganizeTraining + Path.GetFileName(paths[1]), LooseName("Organized2"))
                    );
                    Relabel(fixture, paths[2], "GOV", LooseName("Relabeled2"), new string('b', 64));
                    answers.Add(Rename(fixture, OrganizeCyber + LooseName("Relabeled2"), LooseName("Relabeled3")));
                    fixture.Storage.ArchiveEvidence(fixture.SystemId, paths[3]);
                    answers.Add(Rename(fixture, paths[4], LooseName("Agreed2")));
                },
                fixture.Shared
            );
            var queued = MoveLedgerMap(fixture.Storage, fixture.SystemId)
                .Values.Where(entry => entry.ContainsKey("shareSource"))
                .ToDictionary(entry => (string)entry["shareSource"], entry => (string)entry["shareMoveSha256"]);
            Assert(
                answers
                    .Select(answer => String.Join(",", Strings(answer["sha256"])).ToLowerInvariant())
                    .SequenceEqual(new[] { hashes[0], hashes[1], hashes[2], hashes[4] })
                    && queued.Count == paths.Length
                    && Enumerable.Range(0, paths.Length).All(index => queued[paths[index]] == hashes[index])
                    && Equals(answers[0]["legacyHash"], true)
                    && !answers[3].ContainsKey("legacyHash")
                    && ShareWrites(touches).Length == 0,
                "A file whose records give different hashes is queued and answered with its own: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(new object[] { answers, queued, hashes })
            );
            Assert(
                Enumerable
                    .Range(0, paths.Length)
                    .All(index =>
                        touches.Count(touch =>
                            !touch.StartsWith("path ", StringComparison.Ordinal)
                            && touch.Replace('\\', '/').EndsWith(paths[index], StringComparison.OrdinalIgnoreCase)
                        ) == (tags[index] == "Agreed" ? 0 : 1)
                    ),
                "Only a file whose records disagree is read, once: " + String.Join(", ", touches)
            );
        }
    }

    // Files that two published records name with different hashes, replaced by hand before their moves are queued: no
    // record gives the new bytes, so both records follow the move and Commit still leaves the file for review, with its
    // records at the old name. A ZIP not replaced, of which one record gives the hash of the PDF inside, is its file:
    // the move is queued and answered with the hash that record has, and Commit applies it.
    private static void RunShareMoveRecordsDisagreeReplaced(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-disagree-replaced");
        using (fixture.Storage)
        {
            string[] tags = { "Archived", "Relabeled", "Organized", "Renamed", "Zipped", "Kept" };
            string[] paths = tags.Select(tag =>
                    OrganizeCyber
                    + (tag == "Zipped" || tag == "Kept" ? OrganizeName(tag + "Swap") : LooseName(tag + "Swap"))
                )
                .ToArray();
            CommitDocument(fixture, "ReplacedFirst");
            string kept = null;
            for (int index = 0; index < tags.Length; index++)
            {
                byte[] pdf = TaggedPdf("records disagree, replaced " + tags[index]),
                    bytes = paths[index].EndsWith(".zip", StringComparison.Ordinal)
                        ? EvidenceZip(LooseName(tags[index] + "Swap"), pdf)
                        : pdf;
                File.WriteAllBytes(SharePath(fixture, paths[index]), bytes);
                kept = Sha256(tags[index] == "Kept" ? pdf : bytes);
                foreach (string hash in new[] { kept, new string('b', 64) })
                    fixture.Artifacts.Add(
                        new Dictionary<string, object>
                        {
                            { "kind", "DoD Cyber Cert" },
                            { "filename", Path.GetFileName(paths[index]) },
                            { "path", paths[index] },
                            { "sha256", hash },
                        }
                    );
            }
            Publish(fixture);
            for (int index = 0; index < 5; index++)
                File.WriteAllBytes(
                    SharePath(fixture, paths[index]),
                    index == 4
                        ? EvidenceZip(LooseName("ZippedSwap"), TaggedPdf("by hand Zipped"))
                        : TaggedPdf("by hand " + tags[index])
                );
            Dictionary<string, object> answer = null;
            string[] moved = new string[tags.Length],
                touches = Touches(
                    () =>
                    {
                        moved[0] = (string)
                            Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, paths[0]))["archived"];
                        Relabel(fixture, paths[1], "GOV", LooseName("RelabeledSwap2"), null);
                        moved[1] = OrganizeCyber + LooseName("RelabeledSwap2");
                        fixture.Storage.OrganizeEvidence(fixture.SystemId, paths[2], "DTA Training");
                        moved[2] = OrganizeTraining + Path.GetFileName(paths[2]);
                        moved[3] = (string)Rename(fixture, paths[3], LooseName("RenamedSwap2"))["renamed"];
                        moved[4] = (string)Rename(fixture, paths[4], OrganizeName("ZippedSwap2"))["renamed"];
                        answer = Rename(fixture, paths[5], OrganizeName("KeptSwap2"));
                        moved[5] = (string)answer["renamed"];
                    },
                    fixture.Shared
                );
            foreach (Dictionary<string, object> artifact in fixture.Artifacts)
            {
                int index = Array.IndexOf(paths, (string)artifact["path"]);
                if (index >= 0)
                    PointArtifact(artifact, moved[index]);
            }
            Dictionary<string, object> committed = Publish(fixture);
            string[] lines = Strings(committed["moveLines"]),
                recorded = ReadOnlyPaths(fixture);
            Assert(
                Enumerable
                    .Range(0, 5)
                    .All(index =>
                        lines.Count(line =>
                            line.StartsWith("COMMIT FILE MOVE REVIEW: " + paths[index], StringComparison.Ordinal)
                            && line.Contains("not moved: changed on the system folder")
                        ) == 1
                        && File.Exists(SharePath(fixture, paths[index]))
                        && !File.Exists(SharePath(fixture, moved[index]))
                        && recorded.Count(path => path == paths[index]) == 2
                        && !recorded.Contains(moved[index])
                    )
                    && ShareWrites(touches).Length == 0,
                "A file that matches none of its records is left for review: "
                    + Json.Serialize(new object[] { lines, moved, recorded, touches })
            );
            Assert(
                Strings(answer["sha256"]).SequenceEqual(new[] { kept })
                    && !File.Exists(SharePath(fixture, paths[5]))
                    && File.Exists(SharePath(fixture, moved[5]))
                    && recorded.Count(path => path == moved[5]) == 2,
                "A ZIP whose PDF a record gives moves, with the hash of that record: "
                    + Json.Serialize(new object[] { answer, kept, lines, recorded })
            );
        }
    }

    private static string LooseName(string tag)
    {
        return Path.GetFileNameWithoutExtension(OrganizeName(tag));
    }

    // The page's count of Documents without a saved hash (app/application/record-hashes.ts) at its longest: the audit
    // log keeps it whole, as one entry, and the chain with it is accepted at the next entry.
    private static void RunMissingHashCountAudit(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "missing-hash-count");
        using (fixture.Storage)
        {
            string line =
                "DOCUMENTS WITHOUT A SAVED HASH: 99999999 of 99999999 ("
                + new string('W', 80)
                + " Organization); 99999999 at a file Commit published, 99999999 at another file, 99999999 not found,"
                + " 99999999 sharing a path, 99999999 archived, 99999999 with no path";
            fixture.Storage.AppendAuditBatchJson(fixture.SystemId, Json.Serialize(new[] { line }));
            fixture.Storage.AppendAudit(fixture.SystemId, "after the count");
            Assert(
                AuditActions(fixture).Reverse().Take(2).SequenceEqual(new[] { "after the count", line }),
                "The count is one whole audit entry: " + String.Join(" | ", AuditActions(fixture))
            );
        }
    }
}
