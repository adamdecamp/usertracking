using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The corrected copy of a PDF that was marked REWORK arrives in the local copy before the next Commit, under the old
// name or the REWORK name, which the waiting move has as well. Every route and read is then for that new file, and the
// waiting move stays as it is. Rework by such a name is refused (PortableShareMovesReworkNamesTests.cs). The fixture is
// in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    // Under the old name of a loose PDF: organized and recorded with no hash, renamed first, archived, relabeled, and
    // recorded where it is. Under the REWORK name of a recorded PDF: the marker cleared and organized, and recorded where
    // it is. Under that of a loose one (Loose): the name without the marker is the old name, which the system folder
    // still has, so the marker stays and the answer names that file; after the Commit it is cleared. A Commit that
    // stopped and is sent again publishes each corrected copy and moves each old file; until then the name the page has
    // still gives the corrected copy.
    private static void RunShareMoveReworkIntake(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-fix");
        using (fixture.Storage)
        {
            string[] tags = { "Bare", "Named", "Gone", "Label", "Left", "Mark", "Kept" };
            Func<string, bool> marked = tag => tag == "Mark" || tag == "Kept";
            var sources = tags.ToDictionary(
                tag => tag,
                tag => AddSharedPdf(fixture, tag, marked(tag) ? null : ReworkRoot + ReworkPdfName(tag))
            );
            Dictionary<string, object>[] recorded = tags.Where(marked)
                .Select(tag => RecordFile(fixture, sources[tag], SharedSha256(fixture, sources[tag])))
                .ToArray();
            CommitDocument(fixture, "Other");
            var given = new Dictionary<string, string>();
            foreach (string tag in tags)
            {
                string target = (string)ReworkBatch(fixture, sources[tag], false)["reworked"];
                Assert(target == ReworkMarked(tag), tag + " is queued to its REWORK name: " + target);
                given[tag] = marked(tag) ? target : sources[tag];
                File.WriteAllBytes(LocalOrganizationFile(fixture, given[tag]), TaggedPdf("correct " + tag));
            }
            string source = AddSharedPdf(fixture, "Loose", ReworkRoot + ReworkPdfName("Loose")),
                loose = (string)ReworkBatch(fixture, source, false)["reworked"];
            File.WriteAllBytes(LocalOrganizationFile(fixture, loose), TaggedPdf("correct Loose"));
            foreach (Dictionary<string, object> artifact in recorded)
                fixture.Artifacts.Remove(artifact);
            Func<string> waiting = () =>
                Json.Serialize(
                    MoveLedgerMap(fixture.Storage, fixture.SystemId)
                        .Values.Where(entry => entry.ContainsKey("shareSource"))
                        .OrderBy(entry => (string)entry["shareSource"], StringComparer.Ordinal)
                );
            string before = waiting();
            string[] daily = SyncListing(fixture.Storage, fixture.SystemId, false);
            // Once Commit has compressed it, the new file is a ZIP.
            Func<string, string, bool> reads = (path, tag) =>
            {
                byte[] bytes = fixture.Storage.ReadRelativeFile(fixture.SystemId, path);
                return SweepPdfHash(bytes, bytes[0] == 'P' ? ".zip" : ".pdf") == Sha256(TaggedPdf("correct " + tag));
            };
            Assert(
                tags.All(tag => daily.Contains(given[tag]) && reads(given[tag], tag))
                    && fixture.Storage.EvidenceLocation(fixture.SystemId, given["Left"])
                        == LocalOrganizationFile(fixture, given["Left"])
                    && !Decode(fixture.Storage.EvidenceLocationResult(fixture.SystemId, given["Left"]))
                        .ContainsKey("movesAtCommit"),
                "The name gives the new file: " + String.Join(", ", daily)
            );
            Func<string, Dictionary<string, object>> organize = path => Organize(fixture, path, "DTA Training");
            var answers = new Dictionary<string, Dictionary<string, object>>
            {
                { "Bare", organize(given["Bare"]) },
                { "Named", Rename(fixture, given["Named"], ReworkPdfName("Fixed")) },
                { "Gone", Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, given["Gone"])) },
                { "Label", Relabel(fixture, given["Label"], "GOV", "Relabeled.pdf", null) },
                { "Mark", Rename(fixture, given["Mark"], ReworkPdfName("Mark")) },
            };
            Assert(
                answers.Values.All(answer => !answer.ContainsKey("queued") && !answer.ContainsKey("collision")),
                "Each new file changes in the local copy: " + Json.Serialize(answers)
            );
            answers["Named"] = organize((string)answers["Named"]["renamed"]);
            answers["Mark"] = organize((string)answers["Mark"]["renamed"]);
            foreach (string tag in tags)
            {
                Dictionary<string, object> answer;
                string path = given[tag];
                if (answers.TryGetValue(tag, out answer))
                    path = (string)(
                        answer.ContainsKey("organized") ? answer["organized"]
                        : answer.ContainsKey("archived") ? answer["archived"]
                        : answer["path"]
                    );
                RecordFile(fixture, path, tag == "Bare" ? null : Sha256(TaggedPdf("correct " + tag)))["kind"] =
                    tag == "Label" || marked(tag) || tag == "Left" ? "DoD Cyber Cert" : "DTA Training";
            }
            Dictionary<string, object> kept = Rename(fixture, loose, ReworkPdfName("Loose"));
            Assert(
                Equals(kept["collision"], true)
                    && (string)kept["existing"] == source
                    && (string)kept["renamed"] == loose,
                "The marker stays while the old file has the name: " + Json.Serialize(kept)
            );
            Assert(waiting() == before, "The waiting reworks stay as they are: " + waiting());
            string stopped = PublishStoppedAt(fixture, "publication-manifest-committed");
            fixture.Revision--;
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && tags.Select((tag, index) => reads((string)fixture.Artifacts[index + 1]["path"], tag))
                        .All(same => same),
                "The Commit stops, and the names the page has still give the new files: " + stopped
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] paths = ReadOnlyPaths(fixture).Skip(1).ToArray();
            Assert(
                paths.Length == tags.Length
                    && paths
                        .Select(
                            (path, index) => ZipHoldsPdf(SharePath(fixture, path), TaggedPdf("correct " + tags[index]))
                        )
                        .All(same => same)
                    && paths.All(path => RecordedHash(fixture, path) == SharedSha256(fixture, path))
                    && tags.All(tag =>
                        SharedSha256(fixture, ReworkMarked(tag)) == Sha256(TaggedPdf("rework " + tag))
                        && !File.Exists(SharePath(fixture, sources[tag]))
                    )
                    && MoveCount(result, "applied") == tags.Length + 1
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Each record has the corrected copy, and each old file its REWORK name: "
                    + String.Join(", ", paths)
                    + " | "
                    + LoggedMoves(fixture)
            );
            Dictionary<string, object> cleared = Rename(fixture, loose, ReworkPdfName("Loose"));
            Assert(
                (string)cleared["renamed"] == source
                    && !cleared.ContainsKey("collision")
                    && reads(source, "Loose")
                    && SharedSha256(fixture, loose) == Sha256(TaggedPdf("rework Loose")),
                "After the Commit the marker is cleared: " + Json.Serialize(cleared)
            );
        }
    }
}
