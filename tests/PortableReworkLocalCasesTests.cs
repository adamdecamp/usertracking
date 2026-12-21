using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Rework of a committed Document, the cases around the local-only branch (PortableReworkLocal.cs): the PDF is named
// after the Document's current name, a ZIP the records name without an evidence map entry (or while the working
// records cannot be read) stays local, a move left for review is refused, and an old name with a different file on the
// system folder reworks that file. The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunReworkLocalCases(string parent)
    {
        RunReworkLocalRenamed(parent);
        RunReworkLocalWithoutEntry(parent);
        RunReworkLocalLeftForReview(parent);
        RunReworkLocalAlias(parent);
    }

    // The Document is renamed and the rename is applied at Commit; its local copy keeps the old filename. The REWORK
    // PDF is still named after the Document's current name, whether it comes from the local copy, from a read of the
    // system folder, or from a Full Rescan run.
    private static void RunReworkLocalRenamed(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rework-local-renamed");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitInvalidZip(fixture, "Before");
            string source = (string)artifact["path"],
                target = (string)Rename(fixture, source, "Sample After GOV Cyber Cert.pdf.zip")["renamed"],
                expected = "Organizations/GOV/REWORK_Sample After GOV Cyber Cert.pdf",
                workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId);
            PointArtifact(artifact, target);
            Publish(fixture);
            string localCopy = (string)MoveLedgerMap(fixture.Storage, fixture.SystemId)[target]["localPath"];
            Assert(
                File.Exists(SharePath(fixture, target))
                    && !File.Exists(SharePath(fixture, source))
                    && Path.GetFileName(localCopy) == Path.GetFileName(source),
                "The rename is applied at Commit and the local copy keeps the old filename: " + localCopy
            );
            string shareBefore = ShareSnapshot(fixture);
            Dictionary<string, object> fromLocal = ReworkBatch(fixture, target, false);
            File.Delete(Path.Combine(workspace, localCopy.Replace('/', Path.DirectorySeparatorChar)));
            Dictionary<string, object> fromShare = ReworkBatch(fixture, target, false);
            string local = LocalOrganizationFile(fixture, expected);
            Assert(
                (string)fromLocal["reworked"] == expected
                    && (string)fromShare["reworked"] == expected
                    && ShareSnapshot(fixture) == shareBefore
                    && File.ReadAllBytes(local).SequenceEqual(TaggedPdf("rework local Before"))
                    && Directory.GetFiles(Path.GetDirectoryName(local), "REWORK_*").Length == 1,
                "The REWORK PDF has the Document's current name: "
                    + Json.Serialize(new object[] { fromLocal, fromShare })
            );
            Dictionary<string, object> fullRescan = ReworkBatch(fixture, target, true);
            Assert(
                (string)fullRescan["reworked"] == expected && File.Exists(SharePath(fixture, expected)),
                "A Full Rescan run gives the same name: " + Json.Serialize(fullRescan)
            );
        }
    }

    // A ZIP the published records name with no evidence map entry on this computer (another computer committed it),
    // one only the last committed records name, one only the working records name (not yet committed), and, while the
    // working records cannot be read, a ZIP no record names: each is reworked in the local copy only, from one read of
    // the system folder.
    private static void RunReworkLocalWithoutEntry(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rework-local-entryless");
        using (fixture.Storage)
        {
            Dictionary<string, object> named = CommitInvalidZip(fixture, "Named"),
                based = CommitInvalidZip(fixture, "Based");
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            map.Remove((string)named["path"]);
            map.Remove((string)based["path"]);
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            // The page drops one from the working records; the last committed records still name it. Another, on the
            // system folder only, is named by the working records alone.
            fixture.Artifacts.Remove(based);
            string working = ReworkCyber + "Sample Working GOV Cyber Cert.pdf.zip";
            var pointed = new Dictionary<string, object>
            {
                { "kind", "DoD Cyber Cert" },
                { "sha256", Sha256(AddSharedFile(fixture, working, "rework working")) },
            };
            PointArtifact(pointed, working);
            fixture.Artifacts.Add(pointed);
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            fixture.Revision--;
            string stray = ReworkCyber + "Sample Blind GOV Cyber Cert.pdf.zip";
            AddSharedFile(fixture, stray, "rework blind");
            string manifest = Path.Combine(
                fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                "System",
                "information-system-user-tracker.local.json.sha256"
            );
            var outcomes = new List<string>();
            foreach (
                var item in new[]
                {
                    Tuple.Create((string)named["path"], "Named", "rework local Named"),
                    Tuple.Create((string)based["path"], "Based", "rework local Based"),
                    Tuple.Create(working, "Working", "rework working"),
                    Tuple.Create(stray, "Blind", "rework blind"),
                }
            )
            {
                byte[] checksum = null;
                if (item.Item2 == "Blind")
                {
                    checksum = File.ReadAllBytes(manifest);
                    File.Delete(manifest);
                }
                string shareBefore = ShareSnapshot(fixture);
                Dictionary<string, object> reworked = null;
                string[] touches = Touches(() => reworked = ReworkBatch(fixture, item.Item1, false), fixture.Shared);
                if (checksum != null)
                    File.WriteAllBytes(manifest, checksum);
                string relative = "Organizations/GOV/REWORK_Sample " + item.Item2 + " GOV Cyber Cert.pdf";
                outcomes.Add(Json.Serialize(reworked) + " " + String.Join(", ", touches));
                Assert(
                    (string)reworked["reworked"] == relative
                        && ShareWrites(touches).Length == 0
                        && ShareSnapshot(fixture) == shareBefore
                        && !File.Exists(SharePath(fixture, relative))
                        && File.ReadAllBytes(LocalOrganizationFile(fixture, relative))
                            .SequenceEqual(TaggedPdf(item.Item3)),
                    "Rework of " + item.Item2 + " stays in the local copy: " + String.Join(" | ", outcomes)
                );
            }
        }
    }

    // A Commit left the archive of a committed ZIP for review: Rework is refused until the Recovery Center settles it.
    private static void RunReworkLocalLeftForReview(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rework-local-review");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitInvalidZip(fixture, "Review");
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
                        )["archived"];
            PointArtifact(artifact, archived);
            using (Lock(fixture, source))
                Publish(fixture);
            PointArtifact(artifact, source);
            Assert(ReviewOf(fixture, source) != null, "A locked file is left for review.");
            string shareBefore = ShareSnapshot(fixture),
                mapBefore = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)),
                organization = LocalOrganizationFile(fixture, "Organizations/GOV");
            string failure = RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, source)) ?? "";
            Assert(
                failure.EndsWith(
                    "This file has a move left for review. Choose Try Again or Keep Where It Is in the Recovery Center first.",
                    StringComparison.Ordinal
                )
                    && ShareSnapshot(fixture) == shareBefore
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == mapBefore
                    && Directory.GetFiles(organization, "REWORK_*").Length == 0,
                "Rework of a file left for review is refused: " + failure
            );
        }
    }

    // Two renames P to Q to R in one session leave Q as an old name (alias) of the committed entry R. Once another
    // computer puts a different file at Q, Rework of Q reworks that file, not the committed Document.
    private static void RunReworkLocalAlias(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rework-local-alias");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitInvalidZip(fixture, "AliasP");
            string source = (string)artifact["path"],
                middle = (string)Rename(fixture, source, "Sample AliasQ GOV Cyber Cert.pdf.zip")["renamed"],
                target = (string)Rename(fixture, middle, "Sample AliasR GOV Cyber Cert.pdf.zip")["renamed"];
            PointArtifact(artifact, target);
            Publish(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                map.ContainsKey(target)
                    && map[target].ContainsKey("aliases")
                    && Strings(map[target]["aliases"]).Contains(middle),
                "The committed entry keeps Q as an alias: " + Json.Serialize(map)
            );
            AddSharedFile(fixture, middle, "rework alias other");
            Dictionary<string, object> reworked = ReworkBatch(fixture, middle, false);
            string relative = (string)reworked["reworked"];
            Assert(
                relative == "Organizations/GOV/REWORK_Sample AliasQ GOV Cyber Cert.pdf"
                    && File.Exists(SharePath(fixture, relative))
                    && File.ReadAllBytes(SharePath(fixture, relative)).SequenceEqual(TaggedPdf("rework alias other"))
                    && !File.Exists(LocalOrganizationFile(fixture, relative)),
                "Rework through an old name reworks the file the system folder holds there: " + Json.Serialize(reworked)
            );
        }
    }
}
