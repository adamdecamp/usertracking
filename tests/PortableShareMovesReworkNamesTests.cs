using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Rework (local-first PR 9b) when the local copy and the move ledger want one name: a REWORK PDF made in the local copy
// takes no name that a waiting or reviewed move or a record has, and Rework by a name of a waiting move at which the
// local copy has a file of its own is refused. Also a PDF over the evidence limit, a system folder that cannot be read
// while the new name is looked up, and a name in between of a move left for review, also when another file has it. The
// other cases are in PortableShareMovesReworkTests.cs, the fixture in PortableShareMovesCommitTests.cs; all names and
// files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunShareMoveReworkNames(string parent)
    {
        WithoutRetryDelay(() => RunShareMoveReworkLocalNames(parent));
        RunShareMoveReworkZipAgain(parent);
        RunShareMoveReworkRecordedName(parent);
        RunShareMoveReworkLocalFile(parent);
        RunShareMoveReworkTooLarge(parent);
        RunShareMoveReworkUnreadable(parent);
        RunShareMoveReviewedMiddleName(parent);
        RunShareMoveReviewedMiddleNameOfOther(parent);
        RunShareMoveMiddleNameOfOther(parent);
        RunShareMoveMiddleNameAfterFullRescan(parent);
        RunShareMoveMiddleNameLeft(parent);
        RunShareMoveReworkIntake(parent);
        RunShareMoveReworkZipNames(parent);
    }

    // A PDF on the system folder is reworked first and holds its REWORK name in the ledger only; one was left for
    // review, and Try Again takes the name back. Then the correct PDF of the same name is reworked in the local copy:
    // from a ZIP on the system folder, a local intake PDF and a local intake ZIP. It gets the next number, asked twice
    // as well, so each path reads its own file. The marker is cleared, the PDF is filed and recorded, and Commit gives
    // every record the bytes it was made from.
    private static void RunShareMoveReworkLocalNames(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-local");
        using (fixture.Storage)
        {
            string[] tags =  { "Review", "Zip", "Intake", "IntakeZip" },
                sources = tags.Select(tag => AddSharedPdf(fixture, tag)).ToArray(),
                waiting = tags.Select(tag => ReworkMarked(tag)).ToArray(),
                expected = tags.Select(tag => ReworkMarked(tag, "_1")).ToArray(),
                seconds =
                {
                    sources[0] + ".zip",
                    sources[1] + ".zip",
                    ReworkRoot + ReworkPdfName(tags[2]),
                    ReworkRoot + ReworkPdfName(tags[3]) + ".zip",
                };
            byte[][] good = tags.Select(tag => TaggedPdf("correct " + tag)).ToArray();
            CommitDocument(fixture, "Other");
            ReworkBatch(fixture, sources[0], false);
            using (Lock(fixture, sources[0]))
                Publish(fixture);
            Assert(ReviewOf(fixture, sources[0]) != null, "The locked file is left for review.");
            for (int index = 0; index < tags.Length; index++)
            {
                byte[] bytes = seconds[index].EndsWith(".zip", StringComparison.Ordinal)
                    ? EvidenceZip(ReworkPdfName(tags[index]), good[index])
                    : good[index];
                File.WriteAllBytes(
                    index < 2 ? SharePath(fixture, seconds[index]) : LocalOrganizationFile(fixture, seconds[index]),
                    bytes
                );
            }
            foreach (string source in sources.Skip(1))
                ReworkBatch(fixture, source, false);
            Dictionary<string, object>[] answers = seconds
                .Select(second => ReworkBatch(fixture, second, false))
                .ToArray();
            string again = (string)ReworkBatch(fixture, seconds[1], false)["reworked"],
                retried = (string)PostReview(fixture, "retry", sources[0], sources[0])["to"];
            string[] daily = SyncListing(fixture.Storage, fixture.SystemId, false);
            Assert(
                answers.Select(answer => (string)answer["reworked"]).SequenceEqual(expected)
                    && !answers.Any(answer => answer.ContainsKey("queued"))
                    && again == expected[1]
                    && retried == waiting[0]
                    && expected.All(daily.Contains)
                    && !waiting.Any(daily.Contains)
                    && !File.Exists(LocalOrganizationFile(fixture, ReworkMarked(tags[1], "_2")))
                    && expected
                        .Select(
                            (path, index) =>
                                fixture.Storage.ReadRelativeFile(fixture.SystemId, path).SequenceEqual(good[index])
                        )
                        .All(same => same)
                    && waiting
                        .Select(
                            (path, index) =>
                                fixture
                                    .Storage.ReadRelativeFile(fixture.SystemId, path)
                                    .SequenceEqual(TaggedPdf("rework " + tags[index]))
                        )
                        .All(same => same),
                "A PDF reworked in the local copy takes no name that a move has: "
                    + Json.Serialize(answers)
                    + " | "
                    + String.Join(", ", daily)
            );
            for (int index = 0; index < tags.Length; index++)
            {
                string cleared = (string)Rename(fixture, expected[index], ReworkPdfName(tags[index]))["renamed"],
                    filed = (string)Organize(fixture, cleared, "DTA Training")["organized"];
                RecordFile(fixture, filed, Sha256(good[index]))["kind"] = "DTA Training";
            }
            Dictionary<string, object> result = Publish(fixture);
            string[] recorded = ReadOnlyPaths(fixture).Skip(1).ToArray();
            Assert(
                recorded.SequenceEqual(tags.Select(tag => OrganizeTraining + ReworkPdfName(tag) + ".zip"))
                    && recorded
                        .Select((path, index) => ZipHoldsPdf(SharePath(fixture, path), good[index]))
                        .All(same => same)
                    && MoveCount(result, "applied") == tags.Length
                    && waiting
                        .Select(
                            (path, index) => SharedSha256(fixture, path) == Sha256(TaggedPdf("rework " + tags[index]))
                        )
                        .All(same => same)
                    && !sources.Any(source => File.Exists(SharePath(fixture, source))),
                "Commit gives each record the PDF it was made from: "
                    + String.Join(", ", recorded)
                    + " | "
                    + MoveLines(result)
            );
        }
    }

    // ZIPs marked REWORK again after the Commit gave the REWORK name of the first PDF free: a daily Sync lists a local
    // intake ZIP again, as Rework keeps it. The PDF that has a number is used again, also when a file with another PDF
    // has the number before it, and there is no second copy.
    private static void RunShareMoveReworkZipAgain(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-again");
        using (fixture.Storage)
        {
            string[] tags =  { "Zip", "IntakeZip" },
                sources = tags.Select(tag => AddSharedPdf(fixture, tag)).ToArray(),
                seconds =  { sources[0] + ".zip", ReworkRoot + ReworkPdfName(tags[1]) + ".zip" },
                expected =  { ReworkMarked(tags[0], "_1"), ReworkMarked(tags[1], "_2") };
            byte[][] good = tags.Select(tag => TaggedPdf("correct " + tag)).ToArray();
            byte[] another = TaggedPdf("another file");
            string numbered = ReworkMarked(tags[1], "_1"),
                between = LocalOrganizationFile(fixture, numbered);
            CommitDocument(fixture, "Other");
            File.WriteAllBytes(SharePath(fixture, seconds[0]), EvidenceZip(ReworkPdfName(tags[0]), good[0]));
            File.WriteAllBytes(
                LocalOrganizationFile(fixture, seconds[1]),
                EvidenceZip(ReworkPdfName(tags[1]), good[1])
            );
            File.WriteAllBytes(between, another);
            foreach (string source in sources)
                ReworkBatch(fixture, source, false);
            string[] first = seconds
                .Select(second => (string)ReworkBatch(fixture, second, false)["reworked"])
                .ToArray();
            Dictionary<string, object> result = Publish(fixture);
            string[] again = seconds
                    .Select(second => (string)ReworkBatch(fixture, second, false)["reworked"])
                    .ToArray(),
                local = Directory
                    .GetFiles(Path.GetDirectoryName(between), "REWORK_*")
                    .Select(file => ReworkRoot + Path.GetFileName(file))
                    .ToArray();
            Assert(
                MoveCount(result, "applied") == tags.Length
                    && first.SequenceEqual(expected)
                    && again.SequenceEqual(expected)
                    && new HashSet<string>(local).SetEquals(expected.Concat(new[] { numbered }))
                    && File.ReadAllBytes(between).SequenceEqual(another)
                    && expected
                        .Select(
                            (path, index) =>
                                fixture.Storage.ReadRelativeFile(fixture.SystemId, path).SequenceEqual(good[index])
                        )
                        .All(same => same),
                "A ZIP marked REWORK again after the Commit makes no second PDF: "
                    + String.Join(", ", first.Concat(again))
                    + " | "
                    + String.Join(", ", local)
            );
        }
    }

    // A record names a REWORK PDF that is only on the system folder, with no waiting move and no local copy: two that
    // a Commit published and two the page has only saved. A local PDF and a local ZIP of the same name get the next
    // number, and the recorded name still gives the recorded file.
    private static void RunShareMoveReworkRecordedName(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-named");
        using (fixture.Storage)
        {
            string[] tags =  { "Published", "PublishedZip", "Saved", "SavedZip" },
                recorded = tags.Select(tag => AddSharedPdf(fixture, tag, ReworkMarked(tag))).ToArray();
            byte[][] good = tags.Select(tag => TaggedPdf("correct " + tag)).ToArray();
            CommitDocument(fixture, "Other");
            for (int index = 0; index < tags.Length; index++)
            {
                RecordFile(fixture, recorded[index], SharedSha256(fixture, recorded[index]));
                if (index == 1)
                    Publish(fixture);
            }
            SaveRecords(fixture);
            int waiting = LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            var answers = new List<string>();
            for (int index = 0; index < tags.Length; index++)
            {
                bool zip = tags[index].EndsWith("Zip", StringComparison.Ordinal);
                string intake = ReworkRoot + ReworkPdfName(tags[index]) + (zip ? ".zip" : "");
                File.WriteAllBytes(
                    LocalOrganizationFile(fixture, intake),
                    zip ? EvidenceZip(ReworkPdfName(tags[index]), good[index]) : good[index]
                );
                answers.Add((string)ReworkBatch(fixture, intake, false)["reworked"]);
            }
            Assert(
                waiting == 0
                    && answers.SequenceEqual(tags.Select(tag => ReworkMarked(tag, "_1")))
                    && !recorded.Any(path => File.Exists(LocalOrganizationFile(fixture, path)))
                    && answers
                        .Select(
                            (path, index) =>
                                fixture.Storage.ReadRelativeFile(fixture.SystemId, path).SequenceEqual(good[index])
                        )
                        .All(same => same)
                    && recorded
                        .Select(
                            (path, index) =>
                                fixture
                                    .Storage.ReadRelativeFile(fixture.SystemId, path)
                                    .SequenceEqual(TaggedPdf("rework " + tags[index]))
                        )
                        .All(same => same),
                "A PDF reworked in the local copy takes no name that a record has: " + String.Join(", ", answers)
            );
        }
    }

    // A new file in the local copy at the old name of a waiting move, a name in between or its new name, for a PDF and
    // a ZIP: Rework by that name changes neither. Without that file, or with the Document's own local copy there, it
    // reworks the Document, and once a Commit is done it reworks the local file.
    private static void RunShareMoveReworkLocalFile(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-intake");
        using (fixture.Storage)
        {
            Dictionary<string, object> zip = CommitDocument(fixture, "IntakeZip");
            string pdfSource = AddSharedPdf(fixture, "Moved"),
                zipSource = (string)zip["path"];
            Dictionary<string, object> pdf = RecordFile(fixture, pdfSource, SharedSha256(fixture, pdfSource));
            Publish(fixture);
            var names = new List<string>();
            foreach (Dictionary<string, object> artifact in new[] { pdf, zip })
            {
                string source = (string)artifact["path"],
                    middle = (string)Organize(fixture, source, "DTA Training")["organized"],
                    target = (string)Rename(fixture, middle, "Renamed_" + Path.GetFileName(source))["renamed"];
                PointArtifact(artifact, target);
                names.AddRange(new[] { source, middle, target });
            }
            SaveRecords(fixture);
            string before = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            byte[] intake = TaggedPdf("another file");
            var refusals = new List<string>();
            foreach (string name in names)
            {
                string local = LocalOrganizationFile(fixture, name);
                Directory.CreateDirectory(Path.GetDirectoryName(local));
                File.WriteAllBytes(
                    local,
                    name.EndsWith(".zip", StringComparison.Ordinal) ? EvidenceZip("Another.pdf", intake) : intake
                );
                refusals.Add(RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, name)));
                File.Delete(local);
            }
            Assert(
                refusals.All(refusal => refusal == ReworkWaitingRefusal)
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == before,
                "A name of a waiting move with a file of the local copy: " + String.Join(" | ", refusals)
            );
            // The ZIP's own local copy, kept at the name it had before.
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            string own = LocalOrganizationFile(fixture, (string)map[names[5]]["localPath"]);
            File.Move(own, LocalOrganizationFile(fixture, zipSource));
            map[names[5]]["localPath"] = zipSource;
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            Dictionary<string, object> extracted = ReworkBatch(fixture, zipSource, false),
                queued = ReworkBatch(fixture, names[1], false);
            fixture.Artifacts.Clear();
            string late = LocalOrganizationFile(fixture, pdfSource);
            File.WriteAllBytes(late, intake);
            string[] moved = { (string)queued["reworked"], names[5] };
            Dictionary<string, object> result = Publish(fixture),
                local2 = ReworkBatch(fixture, pdfSource, false);
            Assert(
                Equals(extracted["extracted"], true)
                    && IsQueuedRework(queued, ReworkRoot + "REWORK_Renamed_" + ReworkPdfName("Moved"))
                    && MoveCount(result, "applied") == 2
                    && moved.All(path => File.Exists(SharePath(fixture, path)))
                    && (string)local2["reworked"] == ReworkMarked("Moved")
                    && Equals(local2["sourceRemoved"], true)
                    && !File.Exists(late)
                    && File.ReadAllBytes(LocalOrganizationFile(fixture, ReworkMarked("Moved"))).SequenceEqual(intake)
                    && !File.Exists(SharePath(fixture, ReworkMarked("Moved"))),
                "Rework changes the Document that is asked for, and the local file after the Commit: "
                    + Json.Serialize(new[] { extracted, queued, local2 })
                    + " "
                    + MoveLines(result)
            );
        }
    }

    // A PDF over the evidence limit, which Commit cannot read or copy: refused in words, with nothing read or queued,
    // and renamed at once inside a Full Rescan run.
    private static void RunShareMoveReworkTooLarge(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-large");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Other");
            string source = AddSharedPdf(fixture, "Large");
            using (var file = new FileStream(SharePath(fixture, source), FileMode.Open))
                file.SetLength(110L * 1024 * 1024 + 1);
            string refused = null;
            string[] touches = Touches(
                () => refused = RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, source)),
                fixture.Shared
            );
            Assert(
                refused
                    == "InvalidDataException: The file exceeds the 100 MB evidence limit, so a Commit cannot move it. Mark it REWORK in a Full Rescan."
                    && FullReads(fixture, touches, source) == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && File.Exists(SharePath(fixture, source)),
                "A PDF over the limit is refused: " + refused
            );
            Assert(
                Equals(ReworkBatch(fixture, source, true)["sourceRemoved"], true)
                    && File.Exists(SharePath(fixture, ReworkMarked("Large"))),
                "A Full Rescan run marks it at once."
            );
        }
    }

    // The system folder cannot be read once the new name is looked up there, or the folder of the new name is a junction
    // by then, for a file with and without a waiting move: Rework ends with that error, and nothing is queued. A file
    // that is only locked at the name has it, and the next number is used.
    private static void RunShareMoveReworkUnreadable(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-unread");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Other");
            string waiting = AddSharedPdf(fixture, "Waiting"),
                loose = AddSharedPdf(fixture, "Loose"),
                middle = (string)Organize(fixture, waiting, "DTA Training")["organized"],
                before = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            foreach (bool junction in new[] { false, true })
            foreach (string path in new[] { middle, loose })
            {
                int probes = 0;
                string source = path == middle ? waiting : loose,
                    refused = null;
                bool read = path == middle;
                try
                {
                    // The first check of the root after the read of the loose file is that of its new name. Reads work
                    // again after 50 checks, so a lookup that goes on to the next number ends.
                    PortableStorage.ReparseTagOverrideForTests = checkedPath =>
                    {
                        if (SamePathText(checkedPath, SharePath(fixture, source)))
                            read = true;
                        else if (read && SamePathText(checkedPath, fixture.Shared) && ++probes <= 50)
                        {
                            if (junction)
                                return 0xA0000003u;
                            throw new IOException("The network path was not found.");
                        }
                        return null;
                    };
                    refused = RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, path));
                }
                finally
                {
                    PortableStorage.ReparseTagOverrideForTests = null;
                }
                Assert(
                    refused
                        == (
                            junction
                                ? "UnauthorizedAccessException: The requested path crosses a symbolic link or junction and is not allowed."
                                : "IOException: The network path was not found."
                        )
                        && probes <= 5
                        && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == before,
                    path + ": the lookup of the REWORK name ends with the error: " + refused + ", " + probes
                );
            }
            string[] targets = { ReworkMarked("Waiting"), ReworkMarked("Loose") };
            foreach (string target in targets)
                File.WriteAllBytes(SharePath(fixture, target), new byte[TaggedPdf("rework Loose").Length]);
            File.WriteAllBytes(SharePath(fixture, targets[0]), new byte[TaggedPdf("rework Waiting").Length]);
            using (Lock(fixture, targets[0]))
            using (Lock(fixture, targets[1]))
                Assert(
                    IsQueuedRework(ReworkBatch(fixture, middle, false), ReworkMarked("Waiting", "_1"))
                        && IsQueuedRework(ReworkBatch(fixture, loose, false), ReworkMarked("Loose", "_1")),
                    "A locked file at the REWORK name has that name."
                );
        }
    }

    private static bool SamePathText(string left, string right)
    {
        return String.Equals(left.TrimEnd('\\'), right.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    // No record names two files that are organized and then reworked, and another file has each REWORK name: both are left
    // for review, and one is kept where it is. A file that somebody puts at the name in between, recorded with no hash,
    // keeps its record, as does its Document while the review waits and after it was answered.
    private static void RunShareMoveReviewedMiddleNameOfOther(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-mid-other");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Other");
            string[] sources = new[] { "Waits", "Kept" }.Select(tag => AddSharedPdf(fixture, tag)).ToArray(),
                middles = sources
                    .Select(source => (string)Organize(fixture, source, "DTA Training")["organized"])
                    .ToArray();
            foreach (string middle in middles)
                AddSharedPdf(fixture, "somebody else's", (string)ReworkBatch(fixture, middle, false)["reworked"]);
            Publish(fixture);
            Assert(
                sources.All(source => ReviewOf(fixture, source) != null),
                "Both reworks are left for review: " + LoggedMoves(fixture)
            );
            foreach (string middle in middles)
            {
                AddSharedPdf(fixture, "put at " + middle, middle);
                RecordFile(fixture, middle, null);
            }
            Dictionary<string, object> answer = PostReview(fixture, "dismiss", sources[1], sources[1]);
            for (int commit = 0; commit < 2; commit++)
            {
                Publish(fixture);
                Assert(
                    ReadOnlyPaths(fixture).Skip(1).SequenceEqual(middles)
                        && middles.All(middle =>
                            SharedSha256(fixture, middle) == Sha256(TaggedPdf("rework put at " + middle))
                        )
                        && sources.All(source => File.Exists(SharePath(fixture, source)))
                        && ReviewOf(fixture, sources[0]) != null,
                    "A record of another file at a name in between stays there: "
                        + String.Join(", ", ReadOnlyPaths(fixture))
                        + " | "
                        + Json.Serialize(answer)
                );
            }
        }
    }

    // A recorded PDF is organized, which the page saved, and then reworked or renamed, which it did not. Another file
    // takes the last name, so Commit leaves the move for review and stops before it writes the records. The records
    // still have the name in between, and no file ever had it: sent again, after Keep Where It Is or Try Again, with and
    // without a hash, each Commit publishes a name where the file is.
    private static void RunShareMoveReviewedMiddleName(string parent)
    {
        string[][] cases =
        {
            new[] { "rework", "publication-prepared", "resend", "hash" },
            new[] { "rename", "publication-evidence-verified", "resend", "none" },
            new[] { "rework", "publication-evidence-verified", "dismiss", "none" },
            new[] { "rename", "publication-prepared", "dismiss", "hash" },
            new[] { "rework", "publication-prepared", "retry", "hash" },
            new[] { "rename", "publication-prepared", "retry", "none" },
        };
        for (int index = 0; index < cases.Length; index++)
        {
            string action = cases[index][0],
                then = cases[index][2],
                where = String.Join(", ", cases[index]) + ": ";
            MoveFixture fixture = NewMoveFixture(parent, "smr-mid-" + index);
            using (fixture.Storage)
            {
                string source = AddSharedPdf(fixture, "Mid"),
                    sha256 = SharedSha256(fixture, source);
                Dictionary<string, object> artifact = RecordFile(
                    fixture,
                    source,
                    cases[index][3] == "hash" ? sha256 : null
                );
                Publish(fixture);
                string middle = (string)Organize(fixture, source, "DTA Training")["organized"];
                PointArtifact(artifact, middle);
                SaveRecords(fixture);
                string target =
                    action == "rework"
                        ? (string)ReworkBatch(fixture, middle, false)["reworked"]
                        : (string)Rename(fixture, middle, "Renamed_" + ReworkPdfName("Mid"))["renamed"];
                AddSharedPdf(fixture, "somebody else's", target);
                string stopped = PublishStoppedAt(fixture, cases[index][1]);
                Assert(
                    stopped != null && stopped.Contains("Synthetic stop") && ReviewOf(fixture, source) != null,
                    where + "the move is left for review and the Commit stops: " + stopped
                );
                fixture.Revision--;
                if (then == "retry")
                    File.Delete(SharePath(fixture, target));
                Dictionary<string, object> answer = then == "resend" ? null : PostReview(fixture, then, source, source);
                bool readable = fixture
                    .Storage.ReadRelativeFile(fixture.SystemId, then == "dismiss" ? (string)answer["to"] : middle)
                    .SequenceEqual(TaggedPdf("rework Mid"));
                for (int commit = 0; commit < 2; commit++)
                {
                    string expected = then == "retry" ? target : source;
                    // The page has the records of the first Commit by the second one.
                    if (commit > 0)
                        PointArtifact(artifact, expected);
                    Publish(fixture);
                    Assert(
                        readable
                            && ReadOnlyPaths(fixture).SequenceEqual(new[] { expected })
                            && File.Exists(SharePath(fixture, expected))
                            && SharedSha256(fixture, expected) == sha256
                            && (then != "dismiss" || (string)answer["alsoFrom"] == middle),
                        where
                            + "the record names the file where it is: "
                            + String.Join(", ", ReadOnlyPaths(fixture))
                            + " | "
                            + Json.Serialize(answer)
                    );
                }
                if (then != "resend")
                    continue;
                // Another file has the name in between by now, with a record of its own that may give no hash.
                AddSharedPdf(fixture, "a later file", middle);
                RecordFile(fixture, middle, cases[index][3] == "hash" ? SharedSha256(fixture, middle) : null);
                Publish(fixture);
                Assert(
                    ReviewOf(fixture, source) != null && ReadOnlyPaths(fixture).SequenceEqual(new[] { source, middle }),
                    where + "the record of another file keeps the name: " + String.Join(", ", ReadOnlyPaths(fixture))
                );
            }
        }
    }

    // A recorded file is organized to a name in between and renamed. Then the name in between gets another recorded
    // file of the same filename: on this computer while the first move is left for review, which is then tried again,
    // or from another operator while it waits and the page has not saved it yet. No local copy of either file (PDF;
    // copy: both hold the same bytes), or one of the first (ZIP). Reading that name gives the file that has it, also
    // while the review waits, and an archive, rename or rework by it moves that file alone. The next Commit records
    // each file where it is, for the archive also when it stops after it wrote the records and is sent again.
    private static void RunShareMoveMiddleNameOfOther(string parent)
    {
        string[][] cases =
        {
            new[] { "retry", "archive", "hash", "pdf" },
            new[] { "retry", "rename", "none", "zip" },
            new[] { "waiting", "rework", "hash", "copy" },
        };
        for (int index = 0; index < cases.Length; index++)
            RunShareMoveMiddleNameOfOther(parent, "smr-has-" + index, cases[index]);
    }

    private static void RunShareMoveMiddleNameOfOther(string parent, string id, string[] given)
    {
        string state = given[0],
            action = given[1],
            where = String.Join(", ", given) + ": ";
        bool zip = given[3] == "zip";
        MoveFixture fixture = NewMoveFixture(parent, id);
        using (fixture.Storage)
        {
            Dictionary<string, object> first = zip ? CommitDocument(fixture, "Same") : null;
            if (first == null)
            {
                string added = AddSharedPdf(fixture, "Same");
                first = RecordFile(fixture, added, SharedSha256(fixture, added));
            }
            string source = (string)first["path"],
                name = Path.GetFileName(source),
                otherSource = "Organizations/GOV/GOV User Agreement/" + name;
            if (zip)
                AddSharedFile(fixture, otherSource, "the other file");
            else
                AddSharedPdf(fixture, given[3] == "copy" ? "Same" : "the other file", otherSource);
            byte[] own = File.ReadAllBytes(SharePath(fixture, source)),
                otherBytes = File.ReadAllBytes(SharePath(fixture, otherSource));
            Dictionary<string, object> other = RecordFile(
                fixture,
                otherSource,
                given[2] == "hash" ? Sha256(otherBytes) : null
            );
            Publish(fixture);
            string middle = (string)Organize(fixture, source, "DTA Training")["organized"];
            PointArtifact(first, middle);
            if (state != "waiting")
                SaveRecords(fixture);
            string last = (string)Rename(fixture, middle, "Renamed_" + name)["renamed"];
            PointArtifact(first, last);
            Action<MoveFixture> takeMiddle = computer =>
            {
                PointArtifact(first, source);
                PointArtifact(other, (string)Organize(computer, otherSource, "DTA Training")["organized"]);
                Publish(computer);
            };
            if (state == "waiting")
            {
                OtherOperator(fixture, parent, takeMiddle);
                PointArtifact(first, last);
            }
            else
            {
                AddSharedPdf(fixture, "somebody else's", last);
                Publish(fixture);
                Assert(ReviewOf(fixture, source) != null, where + "the move is left for review.");
                takeMiddle(fixture);
                Assert(
                    fixture.Storage.ReadRelativeFile(fixture.SystemId, middle).SequenceEqual(otherBytes),
                    where + "the name reads the file that has it while the review waits."
                );
                File.Delete(SharePath(fixture, last));
                FollowReviewAnswer(fixture, PostReview(fixture, "retry", source, source));
            }
            SaveRecords(fixture);
            string entryBefore = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)[last]);
            Assert(
                (string)first["path"] == last
                    && (string)other["path"] == middle
                    && File.ReadAllBytes(SharePath(fixture, middle)).SequenceEqual(otherBytes)
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, middle).SequenceEqual(otherBytes)
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, last).SequenceEqual(own),
                where + "each name reads the file that has it."
            );
            string resultKey =
                action == "archive" ? "archived"
                : action == "rename" ? "renamed"
                : "reworked";
            Dictionary<string, object> answer =
                action == "archive" ? Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, middle))
                : action == "rename" ? Rename(fixture, middle, "Other_" + name)
                : ReworkBatch(fixture, middle, false);
            string moved = (string)answer[resultKey];
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(answer["queued"], true)
                    && map.ContainsKey(moved)
                    && (string)map[moved]["shareSource"] == middle
                    && Json.Serialize(map[last]) == entryBefore
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, moved).SequenceEqual(otherBytes),
                where + "the file that has the name moves, and the first move stays: " + Json.Serialize(map)
            );
            if (action == "rework")
                fixture.Artifacts.Remove(other);
            else
                PointArtifact(other, moved);
            if (action == "archive")
            {
                string stopped = PublishStoppedAt(fixture, "publication-manifest-committed");
                Assert(
                    stopped != null && stopped.Contains("Synthetic stop"),
                    where + "the Commit stops after it wrote the records: " + stopped
                );
                fixture.Revision--;
            }
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(fixture.Artifacts.Select(item => (string)item["path"]))
                    && File.ReadAllBytes(SharePath(fixture, last)).SequenceEqual(own)
                    && File.ReadAllBytes(SharePath(fixture, moved)).SequenceEqual(otherBytes)
                    && !File.Exists(SharePath(fixture, middle)),
                where
                    + "each file is recorded where it is: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }

    // A recorded PDF is organized and then reworked, so no record names it, and its move is left for review. A Full
    // Rescan run then gives the name in between to another file, whose record gives no hash and is not committed yet.
    // After Try Again that name reads the other file, and the next Commit leaves its record there.
    private static void RunShareMoveMiddleNameAfterFullRescan(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-has-run");
        using (fixture.Storage)
        {
            string source = AddSharedPdf(fixture, "Same"),
                otherSource = AddSharedPdf(
                    fixture,
                    "the other file",
                    "Organizations/GOV/GOV User Agreement/" + ReworkPdfName("Same")
                );
            byte[] own = File.ReadAllBytes(SharePath(fixture, source)),
                otherBytes = File.ReadAllBytes(SharePath(fixture, otherSource));
            Dictionary<string, object> first = RecordFile(fixture, source, Sha256(own)),
                other = RecordFile(fixture, otherSource, null);
            Publish(fixture);
            string middle = (string)Organize(fixture, source, "DTA Training")["organized"];
            PointArtifact(first, middle);
            SaveRecords(fixture);
            string last = (string)ReworkBatch(fixture, middle, false)["reworked"];
            fixture.Artifacts.Remove(first);
            AddSharedPdf(fixture, "somebody else's", last);
            Publish(fixture);
            Assert(ReviewOf(fixture, source) != null, "The rework is left for review: " + LoggedMoves(fixture));
            Dictionary<string, object> run = Decode(
                fixture.Storage.OrganizeEvidence(fixture.SystemId, otherSource, "DTA Training", true)
            );
            PointArtifact(other, (string)run["organized"]);
            SaveRecords(fixture);
            File.Delete(SharePath(fixture, last));
            PostReview(fixture, "retry", source, source);
            byte[] read = fixture.Storage.ReadRelativeFile(fixture.SystemId, middle);
            Publish(fixture);
            Assert(
                (string)other["path"] == middle
                    && read.SequenceEqual(otherBytes)
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { middle })
                    && File.ReadAllBytes(SharePath(fixture, middle)).SequenceEqual(otherBytes)
                    && File.ReadAllBytes(SharePath(fixture, last)).SequenceEqual(own)
                    && !File.Exists(SharePath(fixture, source)),
                "The record of a file that a Full Rescan run moved to a name in between stays with it: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }

    // Recorded PDFs are organized and renamed, and are left for review because they are locked. A Full Rescan run then
    // gives each name in between to another file, whose record gives no hash. The first file's record leaves its old
    // name before the next Commit, while the review waits (Waits) or after Keep Where It Is: archived, reworked, renamed
    // or reworked in the run, or dropped, once a record with no hash (Bare). The record of each other file stays with
    // its file.
    private static void RunShareMoveMiddleNameLeft(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-left");
        using (fixture.Storage)
        {
            string[] tags =  { "Archive", "Rework", "RunRename", "RunRework", "Bare", "Waits" },
                sources = tags.Select(tag => AddSharedPdf(fixture, tag)).ToArray(),
                others = tags.Select(tag =>
                        AddSharedPdf(
                            fixture,
                            "other " + tag,
                            "Organizations/GOV/GOV User Agreement/" + ReworkPdfName(tag)
                        )
                    )
                    .ToArray();
            Dictionary<string, object>[] first = tags.Select(
                        (tag, index) =>
                            RecordFile(
                                fixture,
                                sources[index],
                                tag == "Bare" ? null : SharedSha256(fixture, sources[index])
                            )
                    )
                    .ToArray(),
                second = others.Select(other => RecordFile(fixture, other, null)).ToArray();
            Publish(fixture);
            string[] middles = sources
                .Select(source => (string)Organize(fixture, source, "DTA Training")["organized"])
                .ToArray();
            for (int index = 0; index < tags.Length; index++)
                PointArtifact(first[index], middles[index]);
            SaveRecords(fixture);
            for (int index = 0; index < tags.Length; index++)
                PointArtifact(
                    first[index],
                    (string)Rename(fixture, middles[index], "Renamed_" + ReworkPdfName(tags[index]))["renamed"]
                );
            FileStream[] locks = sources.Select(source => Lock(fixture, source)).ToArray();
            WithoutRetryDelay(() => Publish(fixture));
            foreach (FileStream held in locks)
                held.Dispose();
            for (int index = 0; index < tags.Length; index++)
            {
                string source = sources[index];
                Assert(ReviewOf(fixture, source) != null, source + " is left for review.");
                PointArtifact(first[index], source);
                if (tags[index] != "Waits")
                    FollowReviewAnswer(fixture, PostReview(fixture, "dismiss", source, source));
                PointArtifact(
                    second[index],
                    (string)
                        Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, others[index], "DTA Training", true))[
                            "organized"
                        ]
                );
            }
            SaveRecords(fixture);
            for (int index = 0; index < tags.Length; index++)
            {
                string source = sources[index],
                    tag = tags[index];
                if (tag == "Archive")
                    PointArtifact(
                        first[index],
                        (string)Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, source))["archived"]
                    );
                else if (tag == "RunRename")
                    PointArtifact(
                        first[index],
                        (string)
                            Decode(
                                fixture.Storage.NormalizeEvidenceFilename(
                                    fixture.SystemId,
                                    source,
                                    "Again_" + ReworkPdfName(tag),
                                    true
                                )
                            )["renamed"]
                    );
                else
                {
                    if (tag.EndsWith("Rework", StringComparison.Ordinal))
                        ReworkBatch(fixture, source, tag == "RunRework");
                    fixture.Artifacts.Remove(first[index]);
                }
            }
            Publish(fixture);
            string[] paths = ReadOnlyPaths(fixture);
            Assert(
                second.Select(other => (string)other["path"]).SequenceEqual(middles)
                    && paths.SequenceEqual(fixture.Artifacts.Select(item => (string)item["path"]))
                    && paths.All(path => File.Exists(SharePath(fixture, path)))
                    && tags.Select(
                            (tag, index) =>
                                SharedSha256(fixture, middles[index]) == Sha256(TaggedPdf("rework other " + tag))
                        )
                        .All(same => same),
                "The records at the names in between stay with their files: "
                    + String.Join(", ", paths)
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }
}
