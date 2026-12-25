using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Rework of a ZIP in the local copy only (local-first PR 8f, PortableReworkLocal.cs; ZIPs no record names since PR 9b):
// the PDF is extracted with the REWORK marker into the local organization folder, from the verified local copy or one
// read of the system folder, and nothing on the system folder changes; the next daily Sync lists the PDF, and the
// records drop the artifact as before. PDFs, and files whose move waits, are in PortableShareMovesReworkTests.cs. The
// fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string ReworkCyber = "Organizations/GOV/GOV DoD Cyber Cert/";

    internal static void RunReworkLocal(string parent)
    {
        RunReworkLocalCommitted(parent);
        RunReworkLocalShareRead(parent);
        RunReworkLocalCases(parent);
        RunShareMoveRework(parent);
    }

    // A committed ZIP with a name Sync cannot use (no date): a Document published by a Commit, with its local copy.
    private static Dictionary<string, object> CommitInvalidZip(MoveFixture fixture, string tag)
    {
        string pdf = "Sample " + tag + " GOV Cyber Cert.pdf",
            organization = Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), "Organizations", "GOV");
        File.WriteAllBytes(Path.Combine(organization, pdf), TaggedPdf("rework local " + tag));
        fixture.Storage.OrganizeEvidence(fixture.SystemId, "Organizations/GOV/" + pdf, "DoD Cyber Cert");
        fixture.Storage.CompressEvidence(fixture.SystemId, ReworkCyber + pdf);
        var artifact = new Dictionary<string, object>
        {
            { "kind", "DoD Cyber Cert" },
            {
                "sha256",
                Sha256(
                    File.ReadAllBytes(LocalEvidenceFile(fixture.Storage, fixture.SystemId, ReworkCyber + pdf + ".zip"))
                )
            },
        };
        PointArtifact(artifact, ReworkCyber + pdf + ".zip");
        fixture.Artifacts.Add(artifact);
        Publish(fixture);
        return artifact;
    }

    // Every file under the system folder's Organizations tree with its SHA-256, so a test can show nothing changed.
    private static string ShareSnapshot(MoveFixture fixture)
    {
        string organizations = Path.Combine(fixture.Shared, "Organizations");
        return String.Join(
            "\n",
            Directory
                .GetFiles(organizations, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => path.Substring(fixture.Shared.Length + 1) + " " + Sha256(File.ReadAllBytes(path)))
        );
    }

    private static Dictionary<string, object> ReworkBatch(MoveFixture fixture, string path, bool fullRescanRun)
    {
        var item = new Dictionary<string, object> { { "action", "rework" }, { "path", path } };
        if (fullRescanRun)
            item["fullRescanRun"] = true;
        return BatchOutcome(
            fixture.Storage.EvidenceActionBatch(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(Json.Serialize(new object[] { item })),
                () => true
            )
        );
    }

    private static string LocalOrganizationFile(MoveFixture fixture, string relative)
    {
        return Path.Combine(
            fixture.Storage.LocalWorkspacePath(fixture.SystemId),
            relative.Replace('/', Path.DirectorySeparatorChar)
        );
    }

    // Rework of a committed invalid ZIP (the evidence batch, as Clean Up sends it) makes no system-folder write: the
    // REWORK PDF is a local intake file the next daily Sync lists, the ZIP and its evidence map entry stay, and no move
    // is queued. An archive of another Document waiting in the same Commit is applied as before; the records drop the
    // reworked artifact, and Commit publishes neither the PDF nor anything else for it. A ZIP no record names is
    // extracted into the local copy as well; a Full Rescan run still extracts onto the system folder at once (until PR
    // 9e). An archived Document is refused.
    private static void RunReworkLocalCommitted(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rework-local");
        using (fixture.Storage)
        {
            Dictionary<string, object> invalid = CommitInvalidZip(fixture, "Invalid"),
                other = CommitDocument(fixture, "Kept");
            string source = (string)invalid["path"],
                otherSource = (string)other["path"],
                otherTarget = ArchivePath(fixture, other),
                reworkedName = "REWORK_Sample Invalid GOV Cyber Cert.pdf";
            Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, otherSource, "", false, (string)other["sha256"]));
            string shareBefore = ShareSnapshot(fixture),
                mapBefore = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Dictionary<string, object> reworked = null;
            string[] touches = Touches(() => reworked = ReworkBatch(fixture, source, false), fixture.Shared);
            string relative = (string)reworked["reworked"],
                local = LocalOrganizationFile(fixture, relative);
            bool workPending;
            Assert(
                relative == "Organizations/GOV/" + reworkedName
                    && Equals(reworked["extracted"], true)
                    && Equals(reworked["sourcePreserved"], true)
                    && Equals(reworked["sourceRemoved"], false)
                    && touches.All(touch => ShareReadTouches.Contains(touch.Substring(0, touch.IndexOf(' '))))
                    && !touches.Any(touch => touch.StartsWith("read ", StringComparison.Ordinal))
                    && ShareSnapshot(fixture) == shareBefore
                    && File.ReadAllBytes(local).SequenceEqual(TaggedPdf("rework local Invalid"))
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == mapBefore
                    && WaitingMoveStatus(fixture.Storage, fixture.SystemId, out workPending) == 1
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { source, otherSource }),
                "Rework of a committed ZIP extracts from the local copy and writes nothing on the system folder: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(reworked)
            );
            // Asked again (the page retries after a lost answer): the same PDF, still nothing on the system folder.
            Dictionary<string, object> again = ReworkBatch(fixture, source, false);
            object[] daily = (object[])
                Decode(fixture.Storage.ScanWithJournal(fixture.SystemId, "rework-local-rules", false))["items"];
            Dictionary<string, object> listed = ItemNamed(daily, reworkedName);
            Assert(
                (string)again["reworked"] == relative
                    && ShareSnapshot(fixture) == shareBefore
                    && Convert.ToString(listed["path"]) == relative
                    && Directory.GetFiles(Path.GetDirectoryName(local), "REWORK_*").Length == 1,
                "The next daily Sync lists the REWORK PDF, and a repeat makes no second copy: " + Json.Serialize(listed)
            );
            // The page drops the reworked artifact from the records; Commit applies the waiting archive only.
            fixture.Artifacts.Remove(invalid);
            PointArtifact(other, otherTarget);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { otherTarget })
                    && File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, otherTarget))
                    && !File.Exists(SharePath(fixture, otherSource))
                    && !File.Exists(SharePath(fixture, relative))
                    && File.Exists(local)
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit applies the archive, keeps the ZIP where it was and publishes nothing for the reworked file: "
                    + MoveLines(result)
            );
            // An archived Document is refused, as on the system folder.
            string shareAfter = ShareSnapshot(fixture);
            string archived = RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, otherTarget));
            Assert(
                archived == "InvalidDataException: Only active correction evidence can be marked REWORK."
                    && ShareSnapshot(fixture) == shareAfter,
                "Rework refuses an archived Document: " + archived
            );
            // A ZIP no record names (a loose file on the system folder) is extracted into the local copy, from one read
            // of it, and the next daily Sync lists the PDF. A Full Rescan run still extracts onto the system folder at
            // once until its own moves are queued (PR 9e).
            string stray = ReworkCyber + "Sample Stray GOV Cyber Cert.pdf.zip",
                strayName = "REWORK_Sample Stray GOV Cyber Cert.pdf";
            AddSharedFile(fixture, stray, "rework stray");
            shareAfter = ShareSnapshot(fixture);
            Dictionary<string, object> unrecorded = null;
            touches = Touches(() => unrecorded = ReworkBatch(fixture, stray, false), fixture.Shared);
            daily = (object[])
                Decode(fixture.Storage.ScanWithJournal(fixture.SystemId, "rework-local-rules", false))["items"];
            Assert(
                (string)unrecorded["reworked"] == "Organizations/GOV/" + strayName
                    && Equals(unrecorded["extracted"], true)
                    && Equals(unrecorded["sourcePreserved"], true)
                    && !unrecorded.ContainsKey("queued")
                    && ShareWrites(touches).Length == 0
                    && FullReads(fixture, touches, stray) == 1
                    && ShareSnapshot(fixture) == shareAfter
                    && Convert.ToString(ItemNamed(daily, strayName)["path"]) == "Organizations/GOV/" + strayName
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && File.ReadAllBytes(LocalOrganizationFile(fixture, "Organizations/GOV/" + strayName))
                        .SequenceEqual(TaggedPdf("rework stray")),
                "A ZIP no record names is extracted into the local copy: "
                    + Json.Serialize(unrecorded)
                    + " "
                    + String.Join(", ", touches)
            );
            Dictionary<string, object> fullRescan = ReworkBatch(fixture, source, true);
            Assert(
                (string)fullRescan["reworked"] == relative
                    && File.ReadAllBytes(SharePath(fixture, relative)).SequenceEqual(TaggedPdf("rework local Invalid")),
                "A Full Rescan run extracts onto the system folder: " + Json.Serialize(fullRescan)
            );
        }
    }

    // Without a verified local copy (removed here) the ZIP is read once from the system folder, never written, and
    // the read copy in the local System folder is gone afterwards.
    private static void RunReworkLocalShareRead(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "rework-local-read");
        using (fixture.Storage)
        {
            Dictionary<string, object> invalid = CommitInvalidZip(fixture, "Unread");
            string source = (string)invalid["path"],
                workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId);
            string localCopy = (string)MoveLedgerMap(fixture.Storage, fixture.SystemId)[source]["localPath"];
            File.Delete(Path.Combine(workspace, localCopy.Replace('/', Path.DirectorySeparatorChar)));
            string shareBefore = ShareSnapshot(fixture);
            Dictionary<string, object> reworked = null;
            string[] touches = Touches(() => reworked = ReworkBatch(fixture, source, false), fixture.Shared);
            string relative = (string)reworked["reworked"],
                scratch = Path.Combine(workspace, "System", "Rework Sources");
            Assert(
                relative == "Organizations/GOV/REWORK_Sample Unread GOV Cyber Cert.pdf"
                    && touches.All(touch => ShareReadTouches.Contains(touch.Substring(0, touch.IndexOf(' '))))
                    && touches.Count(touch => touch.StartsWith("read ", StringComparison.Ordinal)) == 1
                    && ShareSnapshot(fixture) == shareBefore
                    && File.ReadAllBytes(LocalOrganizationFile(fixture, relative))
                        .SequenceEqual(TaggedPdf("rework local Unread"))
                    && (!Directory.Exists(scratch) || Directory.GetFileSystemEntries(scratch).Length == 0),
                "Without a local copy Rework reads the ZIP once and writes nothing on the system folder: "
                    + String.Join(", ", touches)
            );
        }
    }
}
