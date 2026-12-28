using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Full Rescan listings while file moves wait for Commit (PortableShareMovesListing.cs, local-first PR 9c): each state of
// a waiting move or an old copy, and what the listings ask of the system folder. That a listing before Commit says what
// it says after it is checked for every kind of move and every stop of a Commit by the file move sweep
// (PortableShareMovesSweepListingTests.cs); Archive Preflight and Archive recovery beside waiting moves are in
// PortableShareMovesListingCasesTests.cs. The fixture is in PortableShareMovesCommitTests.cs; all names and files
// are synthetic.
internal static partial class PortableStorageTests
{
    private const string ListingTakenError =
        "Another file has this name on the system folder. The waiting move to this name will be left for review at Commit.";

    internal static void RunShareMoveListing(string parent)
    {
        RunListingRows(parent);
        RunListingNames(parent);
        RunListingTakenName(parent);
        RunListingOrganizations(parent);
        RunListingArchive(parent);
        RunListingOldCopies(parent);
        RunListingOldCopyOfMove(parent);
        RunListingStoppedCopy(parent);
        RunListingStoppedReceipts(parent);
        RunListingStoppedWithoutSource(parent);
        RunListingPreflight(parent);
        RunListingRecovery(parent);
        RunListingRecoveryCopies(parent);
    }

    // The rows of a scan by path, and those with no path under "". The system folder is not changed.
    private static Dictionary<string, List<Dictionary<string, object>>> ScanRows(
        MoveFixture fixture,
        string organization = null
    )
    {
        return RowsOf(fixture, () => FullScanItems(fixture.Storage, fixture.SystemId, organization));
    }

    private static Dictionary<string, List<Dictionary<string, object>>> LocationRows(
        MoveFixture fixture,
        string organization = null
    )
    {
        return RowsOf(fixture, () => FullLocationItems(fixture.Storage, fixture.SystemId, organization));
    }

    private static Dictionary<string, List<Dictionary<string, object>>> RowsOf(MoveFixture fixture, Func<object[]> list)
    {
        string before = ShareState(fixture);
        var rows = list()
            .Cast<Dictionary<string, object>>()
            .GroupBy(item => (string)item["path"], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        Assert(ShareState(fixture) == before, "A listing writes nothing to the system folder.");
        Assert(
            rows.All(row => row.Key == "" || row.Value.Count == 1)
                && rows.Values.SelectMany(items => items).All(item => !item.ContainsKey("sha256")),
            "No two rows have one path, and none gives a hash: " + Json.Serialize(rows)
        );
        return rows;
    }

    // Every file and folder of the system folder, with each file's size and time.
    private static string ShareState(MoveFixture fixture)
    {
        return String.Join(
            "\n",
            new DirectoryInfo(fixture.Shared)
                .GetFileSystemInfos("*", SearchOption.AllDirectories)
                .OrderBy(item => item.FullName, StringComparer.OrdinalIgnoreCase)
                .Select(item =>
                    item is FileInfo
                        ? item.FullName + "|" + ((FileInfo)item).Length + "|" + item.LastWriteTimeUtc.Ticks
                        : item.FullName
                )
        );
    }

    // True when the one row at path is the accepted file at place.
    private static bool ListsFile(
        MoveFixture fixture,
        Dictionary<string, List<Dictionary<string, object>>> rows,
        string path,
        string place
    )
    {
        if (!rows.ContainsKey(path))
            return false;
        Dictionary<string, object> row = rows[path].Single();
        var file = new FileInfo(SharePath(fixture, place));
        return (string)row["path"] == path
            && (string)row["name"] == Path.GetFileName(path)
            && Convert.ToInt64(row["size"]) == file.Length
            && Convert.ToInt64(row["lastModifiedUnixMs"])
                == new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds()
            && (!row.ContainsKey("accepted") || Equals(row["accepted"], true));
    }

    private static bool IsExternal(Dictionary<string, List<Dictionary<string, object>>> rows, string path)
    {
        return Equals(rows[path].Single()["externalSharedAddition"], true);
    }

    private static Dictionary<string, object> ScanDiagnostics(MoveFixture fixture)
    {
        return (Dictionary<string, object>)
            Decode(fixture.Storage.ScanWithJournal(fixture.SystemId, "listing-rules", true))["diagnostics"];
    }

    // Folders listed and other operations on the system folder, in order.
    private static string[] ListingCalls(MoveFixture fixture, Action list)
    {
        var folders = new List<string>();
        string[] touches;
        PortableStorage.DirectoryEnumerationForTests = folders.Add;
        try
        {
            touches = Touches(list, fixture.Shared);
        }
        finally
        {
            PortableStorage.DirectoryEnumerationForTests = null;
        }
        return folders.Concat(touches).ToArray();
    }

    // The files a scan, or the locations list, reads to compare their bytes.
    private static string[] ComparedFiles(MoveFixture fixture, bool locations)
    {
        return ListingCalls(
                fixture,
                () =>
                {
                    if (locations)
                        FullLocationItems(fixture.Storage, fixture.SystemId, null);
                    else
                        FullScanItems(fixture.Storage, fixture.SystemId, null);
                }
            )
            .Where(call => call.StartsWith("hash ", StringComparison.Ordinal))
            .Select(call => Path.GetFileName(call.Substring("hash ".Length)))
            .ToArray();
    }

    // A recorded file and one that no record names, renamed: each has one row, at its new name, that reads the file at
    // its old one, asks no more of the system folder than before, and says what its receipt at the old name says.
    private static void RunListingRows(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-rows");
        using (fixture.Storage)
        {
            string recorded = (string)CommitDocument(fixture, "Kept")["path"],
                loose = DocumentPath("Loose");
            AddSharedFile(fixture, loose, "listing loose");
            var bare = ScanRows(fixture);
            Action scan = () => FullScanItems(fixture.Storage, fixture.SystemId, null),
                locations = () => FullLocationItems(fixture.Storage, fixture.SystemId, null);
            string[] scanCalls = ListingCalls(fixture, scan),
                locationCalls = ListingCalls(fixture, locations);
            Assert(
                InvokePrivate(fixture.Storage, "ShareListingView", fixture.SystemId, null, false) == null
                    && !ScanDiagnostics(fixture).ContainsKey("waitingMoves")
                    && ListsFile(fixture, bare, recorded, recorded)
                    && !IsExternal(bare, recorded)
                    && IsExternal(bare, loose),
                "With no waiting move the listing is that of the folder itself."
            );
            string recordedName = OrganizeCyber + "Renamed_" + Path.GetFileName(recorded),
                looseName = OrganizeCyber + "Renamed_" + Path.GetFileName(loose);
            Rename(fixture, recorded, Path.GetFileName(recordedName));
            Rename(fixture, loose, Path.GetFileName(looseName));
            var rows = ScanRows(fixture);
            var places = LocationRows(fixture);
            Assert(
                rows.Count == bare.Count
                    && ListsFile(fixture, rows, recordedName, recorded)
                    && ListsFile(fixture, rows, looseName, loose)
                    && !IsExternal(rows, recordedName)
                    && IsExternal(rows, looseName)
                    && places.Count == rows.Count
                    && ListsFile(fixture, places, recordedName, recorded)
                    && ListsFile(fixture, places, looseName, loose),
                "Each waiting file has one row, at its new name: " + Json.Serialize(rows)
            );
            Assert(
                ListingCalls(fixture, scan).SequenceEqual(scanCalls)
                    && ListingCalls(fixture, locations).SequenceEqual(locationCalls),
                "Waiting moves in listed folders cost no further call on the system folder."
            );
            // The scan staged the file under the name it reports, so a read by that name is served from there.
            var file = new FileInfo(SharePath(fixture, loose));
            string staged = (string)InvokePrivate(
                fixture.Storage,
                "StagedEvidencePath",
                fixture.Shared,
                looseName,
                file.Length,
                new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                ".zip"
            );
            byte[] marked = File.ReadAllBytes(staged);
            Assert(marked.SequenceEqual(File.ReadAllBytes(file.FullName)), "The scan staged the waiting file.");
            marked[marked.Length - 1] ^= 1;
            File.WriteAllBytes(staged, marked);
            Assert(
                fixture.Storage.ReadRelativeFile(fixture.SystemId, looseName).SequenceEqual(marked),
                "A read by the new name uses the copy the scan staged."
            );
            // Gone from the system folder: no row, and the scan counts it.
            File.Delete(file.FullName);
            rows = ScanRows(fixture);
            Dictionary<string, object> counts = ScanDiagnostics(fixture);
            Assert(
                rows.Count == bare.Count - 1
                    && !rows.ContainsKey(looseName)
                    && !LocationRows(fixture).ContainsKey(looseName)
                    && Equals(counts["waitingMoves"], 2)
                    && Equals(counts["waitingMovesMissing"], 1),
                "A waiting move whose file is gone has no row: " + Json.Serialize(counts)
            );
            // Read-Only reads the system folder, so it lists it as well.
            fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
            fixture.Storage.MapReadOnly(fixture.SystemId, fixture.Shared);
            rows = ScanRows(fixture);
            Assert(
                ListsFile(fixture, rows, recorded, recorded)
                    && !rows.ContainsKey(recordedName)
                    && ListsFile(fixture, LocationRows(fixture), recorded, recorded),
                "Without Full Access the listing is that of the folder itself."
            );
        }
    }

    // A name in between is another file's row when another file has it, and a read by it follows that; and the longest
    // name a file can have.
    private static void RunListingNames(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-names");
        using (fixture.Storage)
        {
            string source = (string)CommitDocument(fixture, "Chained")["path"],
                between = OrganizeTraining + Path.GetFileName(source),
                name = OrganizeTraining + "Renamed_" + Path.GetFileName(source);
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            Organize(fixture, source, "DTA Training");
            Rename(fixture, between, Path.GetFileName(name));
            var rows = ScanRows(fixture);
            Assert(
                ListsFile(fixture, rows, name, source)
                    && !rows.ContainsKey(source)
                    && !rows.ContainsKey(between)
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, between).SequenceEqual(bytes),
                "A chained move has one row, at its last name."
            );
            byte[] other = AddSharedFile(fixture, between, "listing other in between");
            rows = ScanRows(fixture);
            Assert(
                ListsFile(fixture, rows, name, source)
                    && ListsFile(fixture, rows, between, between)
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, between).SequenceEqual(other)
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, name).SequenceEqual(bytes),
                "Another file at a name in between has its own row and is read by that name."
            );
            string loose = DocumentPath("Long"),
                longest = OrganizeCyber + PathLengthName(fixture.Shared.Length, OrganizeCyber, 259, "DoD_Cyber_Cert");
            AddSharedFile(fixture, loose, "listing long");
            // The local copy's folder can be longer than the system folder, and the name has to fit there as well.
            int over = fixture.Storage.LocalWorkspacePath(fixture.SystemId).Length - fixture.Shared.Length;
            if (over > 0)
                longest =
                    OrganizeCyber + PathLengthName(fixture.Shared.Length, OrganizeCyber, 259 - over, "DoD_Cyber_Cert");
            Assert(
                Equals(Rename(fixture, loose, Path.GetFileName(longest))["queued"], true)
                    && ListsFile(fixture, ScanRows(fixture), longest, loose)
                    && ListsFile(fixture, LocationRows(fixture), longest, loose)
                    && fixture
                        .Storage.ReadRelativeFile(fixture.SystemId, longest)
                        .SequenceEqual(File.ReadAllBytes(SharePath(fixture, loose))),
                "The longest name is listed."
            );
        }
    }

    // Another file at the new name: the scan rejects it with the reason and no path, and the Document keeps its row.
    private static void RunListingTakenName(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-taken");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Wanted");
            string source = (string)artifact["path"],
                name = OrganizeTraining + Path.GetFileName(source);
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            Organize(fixture, source, "DTA Training");
            AddSharedFile(fixture, name, "listing foreign file");
            var rows = ScanRows(fixture);
            var places = LocationRows(fixture);
            Dictionary<string, object> taken = rows.ContainsKey("") ? rows[""].Single() : null;
            Assert(
                taken != null
                    && (string)taken["name"] == Path.GetFileName(name)
                    && Equals(taken["accepted"], false)
                    && (string)taken["error"] == ListingTakenError
                    && !taken.ContainsKey("externalSharedAddition")
                    && ListsFile(fixture, rows, name, source)
                    && !IsExternal(rows, name)
                    && !rows.ContainsKey(source)
                    && ListsFile(fixture, places, name, source)
                    && !places.ContainsKey("")
                    && !places.ContainsKey(source)
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, name).SequenceEqual(bytes)
                    && Equals(ScanDiagnostics(fixture)["waitingMoveNamesTaken"], 1),
                "Another file at the new name is rejected with no path: " + Json.Serialize(rows)
            );
            Assert(
                ComparedFiles(fixture, false).SequenceEqual(new[] { Path.GetFileName(name) })
                    && ComparedFiles(fixture, true).Length == 0,
                "The scan reads the other file once, and the locations list does not."
            );
            // As the text says: Commit leaves the move for review, and both files are then listed where they are.
            PointArtifact(artifact, name);
            Publish(fixture);
            rows = ScanRows(fixture);
            Assert(
                ReviewOf(fixture, source) != null
                    && !rows.ContainsKey("")
                    && ListsFile(fixture, rows, name, name)
                    && ListsFile(fixture, rows, source, source),
                "A move left for review waits no more."
            );
            // The same file at the new name, with a time of its own, is the file the move puts there.
            string second = DocumentPath("Twice"),
                secondName = OrganizeTraining + Path.GetFileName(second);
            AddSharedFile(fixture, second, "listing duplicate");
            Organize(fixture, second, "DTA Training");
            File.Copy(SharePath(fixture, second), SharePath(fixture, secondName));
            File.SetLastWriteTimeUtc(
                SharePath(fixture, secondName),
                new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc)
            );
            rows = ScanRows(fixture);
            Assert(
                !rows.ContainsKey("")
                    && !rows.ContainsKey(second)
                    && ListsFile(fixture, rows, secondName, secondName)
                    && LocationRows(fixture).ContainsKey(secondName)
                    && !LocationRows(fixture).ContainsKey(second),
                "The same file at the new name is its one row."
            );
            File.Delete(SharePath(fixture, second));
            Assert(
                ListsFile(fixture, ScanRows(fixture), secondName, secondName)
                    && ListsFile(fixture, LocationRows(fixture), secondName, secondName),
                "The same move made by another operator is listed at the new name."
            );
        }
    }

    // A relabel into another organization: a listing of one organization has the file only where it goes to.
    private static void RunListingOrganizations(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-scope");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Moved");
            string source = (string)artifact["path"];
            Directory.CreateDirectory(SharePath(fixture, "Organizations/EXT"));
            string name = (string)
                Relabel(fixture, source, "EXT", Path.GetFileName(source), (string)artifact["sha256"])["path"];
            var from = ScanRows(fixture, "GOV");
            var to = ScanRows(fixture, "EXT");
            var all = ScanRows(fixture);
            Assert(
                name.StartsWith("Organizations/EXT/", StringComparison.Ordinal)
                    && !from.ContainsKey(source)
                    && !from.ContainsKey(name)
                    && to.Count == 1
                    && ListsFile(fixture, to, name, source)
                    && !IsExternal(to, name)
                    && ListsFile(fixture, all, name, source)
                    && !IsExternal(all, name)
                    && !LocationRows(fixture, "GOV").ContainsKey(name)
                    && !LocationRows(fixture, "GOV").ContainsKey(source)
                    && ListsFile(fixture, LocationRows(fixture, "EXT"), name, source),
                "A listing of one organization shows a file where its move takes it: " + Json.Serialize(to)
            );
            PointArtifact(artifact, name);
            // The copy of a stopped Commit: its receipt is still the one in the organization it comes from.
            StopCommit(fixture, "move-copy");
            to = ScanRows(fixture, "EXT");
            all = ScanRows(fixture);
            Assert(
                ListsFile(fixture, to, name, name)
                    && !IsExternal(to, name)
                    && !IsExternal(all, name)
                    && !ScanRows(fixture, "GOV").ContainsKey(source),
                "A listing of one organization knows the published copy of a stopped Commit: " + Json.Serialize(to)
            );
            Publish(fixture);
            to = ScanRows(fixture, "EXT");
            Assert(
                !ScanRows(fixture, "GOV").ContainsKey(source)
                    && ListsFile(fixture, to, name, name)
                    && !IsExternal(to, name),
                "The same rows after Commit."
            );
        }
    }

    // A file on its way into an Archive folder has no row; one on its way out of one is added, with one look at it.
    private static void RunListingArchive(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-archive");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Shelved");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            Queue(fixture, source, archived, "archive", (string)artifact["sha256"]);
            Assert(
                !ScanRows(fixture).ContainsKey(source)
                    && !ScanRows(fixture).ContainsKey(archived)
                    && !LocationRows(fixture).ContainsKey(source)
                    && !LocationRows(fixture).ContainsKey(archived),
                "A file that waits to be archived has no row."
            );
            PointArtifact(artifact, archived);
            Publish(fixture);
            string restored = OrganizeCyber + "Restored_" + Path.GetFileName(source);
            Queue(fixture, archived, restored, "restore-saar", (string)artifact["sha256"]);
            var rows = ScanRows(fixture);
            Assert(
                ListsFile(fixture, rows, restored, archived)
                    && !rows.ContainsKey(archived)
                    && !IsExternal(rows, restored)
                    && ListsFile(fixture, LocationRows(fixture), restored, archived)
                    && ComparedFiles(fixture, false).Length == 0,
                "A file that waits to leave an Archive folder has a row at its new name."
            );
            File.Delete(SharePath(fixture, archived));
            Assert(
                !ScanRows(fixture).ContainsKey(restored) && !LocationRows(fixture).ContainsKey(restored),
                "It has none when the file is gone."
            );
        }
    }
}
