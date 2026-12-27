using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The Full Rescan listings of the file move sweep (PortableShareMovesSweepTests.cs, local-first PR 9c). Before each
// Commit of a case, the first one and each one that finishes it after a stop, the scan and the locations list of the
// system folder must say what they say after that Commit: each waiting move done, each old copy gone. Only the names of
// a move that the Commit did not make, and those of files it stored from the local copy, may differ.
internal static partial class PortableStorageTests
{
    private sealed class SweepListing
    {
        // Each row by its path. A row with no path is not listed here: another file has the name of a waiting move. The
        // cases of the shipped part have no scan here (SweepListsScan).
        public Dictionary<string, string> Scan;
        public Dictionary<string, string> Locations;

        // The new name of each waiting move by its old one.
        public Dictionary<string, string> Waiting;
        public HashSet<string> Files;

        // The names that a file of the local copy has or waits for. The locations list says what that one is.
        public HashSet<string> Local;
    }

    private static object[] FullScanItems(PortableStorage storage, string systemId, string organization)
    {
        return (object[])Decode(storage.ScanWithJournal(systemId, "listing-rules", true, organization, false))["items"];
    }

    private static object[] FullLocationItems(PortableStorage storage, string systemId, string organization)
    {
        return (object[])Decode(storage.ListEvidenceLocations(systemId, organization, true))["items"];
    }

    // externalSharedAddition is left out: Commit gives a file its first receipt at the new name (decision P11).
    private static Dictionary<string, string> ListedRows(object[] items)
    {
        var rows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Dictionary<string, object> item in items.Cast<Dictionary<string, object>>())
        {
            string path = (string)item["path"];
            if (path == "")
                continue;
            if (rows.ContainsKey(path))
                throw new Exception("Two rows are listed at " + path + ".");
            rows[path] = Json.Serialize(
                item.Where(field => field.Key != "externalSharedAddition")
                    .OrderBy(field => field.Key, StringComparer.Ordinal)
                    .ToDictionary(field => field.Key, field => field.Value)
            );
        }
        return rows;
    }

    // The shipped part compares the scan at each Commit that does not stop, and the quicker locations list at every one;
    // the other parts compare both each time.
    private static bool SweepListsScan = true;

    // Null when no move and no old copy waits: the listings are then those of the folder itself.
    private static SweepListing SweepList(SweepRun run)
    {
        MoveFixture fixture = run.Fixture;
        var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
        if (!map.Values.Any(entry => entry.ContainsKey("shareSource") || entry.ContainsKey("retireSource")))
            return null;
        return SweepListNow(run, map);
    }

    private static SweepListing SweepListNow(SweepRun run, Dictionary<string, Dictionary<string, object>> map)
    {
        MoveFixture fixture = run.Fixture;
        var local = SweepAllFiles(fixture.Storage.LocalWorkspacePath(fixture.SystemId));
        local.UnionWith(map.Where(item => Equals(item.Value["pending"], true)).Select(item => item.Key));
        return new SweepListing
        {
            Scan = SweepListsScan ? ListedRows(FullScanItems(fixture.Storage, fixture.SystemId, null)) : null,
            Locations = ListedRows(FullLocationItems(fixture.Storage, fixture.SystemId, null)),
            Waiting = map
                .Values.Where(entry => entry.ContainsKey("shareSource"))
                .ToDictionary(entry => (string)entry["shareSource"], entry => (string)entry["destination"]),
            Files = SweepAllFiles(fixture.Shared),
            Local = local,
        };
    }

    private static HashSet<string> SweepAllFiles(string root)
    {
        return new HashSet<string>(
            Directory
                .GetFiles(Path.Combine(root, "Organizations"), "*", SearchOption.AllDirectories)
                .Select(path => path.Substring(root.Length + 1).Replace('\\', '/')),
            StringComparer.OrdinalIgnoreCase
        );
    }

    // Each kind of move of a recorded file and of one no record names, once with a Commit that does not stop, when the
    // shipped part does not have it.
    private static void SweepListOtherKinds(SweepBase start)
    {
        KeyValuePair<SweepScenario, string>[] shipped = SweepShippedPairs().ToArray();
        foreach (KeyValuePair<SweepScenario, string> pair in SweepPairs())
            if (
                (pair.Key.Name == "plain" || pair.Key.Name == "released")
                && !shipped.Any(item => item.Key.Main == pair.Key.Main && item.Value == pair.Value)
            )
                SweepStops(start, pair.Key, pair.Value);
    }

    private static void SweepCheckListing(SweepRun run, SweepListing before)
    {
        if (before == null)
            return;
        SweepListing after = SweepListNow(run, MoveLedgerMap(run.Fixture.Storage, run.Fixture.SystemId));
        Func<string, HashSet<string>> listed = kind => new HashSet<string>(
            ReviewItems(run.Fixture).Where(item => (string)item["kind"] == kind).Select(item => (string)item["path"]),
            StringComparer.OrdinalIgnoreCase
        );
        HashSet<string> pending = listed("retire-pending"),
            reviewed = listed("move");
        var differ = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A cancelled move still has its file at the old name, and one left for review may have none. A file that was at
        // neither name has no row, also when the Commit after a stopped one finds its bytes in the local copy.
        foreach (KeyValuePair<string, string> move in before.Waiting)
            if (
                reviewed.Contains(move.Key)
                || (after.Files.Contains(move.Key) && !pending.Contains(move.Key))
                || (!before.Files.Contains(move.Key) && !before.Files.Contains(move.Value))
            )
                differ.UnionWith(new[] { move.Key, move.Value });
        differ.UnionWith(
            after.Files.Where(path => !before.Files.Contains(path) && !before.Waiting.ContainsValue(path))
        );
        if (before.Scan != null)
            SweepCompareListing(run, "scan", before.Scan, after.Scan, differ);
        differ.UnionWith(before.Local);
        SweepCompareListing(run, "locations list", before.Locations, after.Locations, differ);
    }

    private static void SweepCompareListing(
        SweepRun run,
        string listing,
        Dictionary<string, string> before,
        Dictionary<string, string> after,
        HashSet<string> differ
    )
    {
        foreach (string path in before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase).Except(differ))
        {
            string earlier,
                later;
            before.TryGetValue(path, out earlier);
            after.TryGetValue(path, out later);
            if (earlier != later)
                throw run.Broken(
                    "listing",
                    "the "
                        + listing
                        + " before the Commit says "
                        + (earlier ?? "nothing")
                        + " of "
                        + path
                        + " and after it "
                        + (later ?? "nothing")
                );
        }
    }
}
