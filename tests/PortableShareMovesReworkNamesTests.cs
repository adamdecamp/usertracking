using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Rework (local-first PR 9b) when the local copy and the move ledger want one name: a REWORK PDF made in the local copy
// takes no name that a waiting or reviewed move has, and Rework by a name of a waiting move at which the local copy has
// a file of its own is refused. Also a PDF over the evidence limit. The other cases are in
// PortableShareMovesReworkTests.cs, the fixture in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunShareMoveReworkNames(string parent)
    {
        WithoutRetryDelay(() => RunShareMoveReworkLocalNames(parent));
        RunShareMoveReworkLocalFile(parent);
        RunShareMoveReworkTooLarge(parent);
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
}
