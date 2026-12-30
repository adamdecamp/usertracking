using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed partial class PortableStorage
{
    // The folder that holds every local copy, beside the folder mappings cache.
    private string LocalWorkspaceParentDirectory()
    {
        string parent = Path.GetDirectoryName(mappingCachePath);
        return String.IsNullOrWhiteSpace(parent)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InformationSystemUserTracker"
            )
            : parent;
    }

    // The local copy's folder for a system folder path, named from the path as it was mapped, so a mapped drive and
    // its UNC path name different folders. The same until the launcher closes (PortableLocalCopyPlace.cs). Creates
    // nothing.
    internal string LocalWorkspaceFolder(string sharedRoot)
    {
        return LocalCopyPlaceOf(LocalCopyKey(sharedRoot)).Folder;
    }

    // The 24 characters a folder on this computer is named with for a root's path.
    private static string LocalCopyKey(string sharedRoot)
    {
        return Sha256(
                Path.GetFullPath(sharedRoot)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .ToUpperInvariant()
            )
            .Substring(0, OlderLocalCopyKeyLength);
    }

    private string LocalWorkspaceRoot(string systemId)
    {
        string workspace = LocalWorkspaceFolder(LocalWorkspaceKeyRoot(systemId));
        Directory.CreateDirectory(workspace);
        bool harden;
        lock (localWorkspaceAclGate)
            harden = hardenedLocalWorkspaces.Add(workspace);
        if (harden)
            try
            {
                HardenLocalWorkspaceAcl(workspace);
            }
            catch
            {
                lock (localWorkspaceAclGate)
                    hardenedLocalWorkspaces.Remove(workspace);
                throw;
            }
        return workspace;
    }

    private static string LocalWorkspaceSystemPath(string workspaceRoot, string filename)
    {
        string system = Path.Combine(workspaceRoot, SystemDirectoryName);
        Directory.CreateDirectory(system);
        return Path.Combine(system, filename);
    }

    private static string LocalWorkspaceManifestPath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, LocalWorkspaceManifestFilename);
    }

    private static string LocalWorkspaceBasePath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, LocalWorkspaceBaseFilename);
    }

    private static string LocalWorkspaceStatePath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, LocalWorkspaceStateFilename);
    }

    private static string LocalWorkspacePublicationPath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, LocalWorkspacePublicationFilename);
    }

    private static string LocalWorkspacePublicationProgressPath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, LocalWorkspacePublicationProgressFilename);
    }

    private void WriteLocalWorkspaceBaseDatabase(
        string workspaceRoot,
        Dictionary<string, object> database,
        string sharedSha256
    )
    {
        ValidateDatabaseObject(database);
        if (!IsSha256(sharedSha256))
            throw new InvalidDataException("The saved starting point for the local copy has an invalid records file hash.");
        string path = LocalWorkspaceBasePath(workspaceRoot),
            clear = json.Serialize(
                new Dictionary<string, object>
                {
                    { "sharedSha256", sharedSha256.ToLowerInvariant() },
                    { "database", database },
                }
            );
        if (System.Text.Encoding.UTF8.GetByteCount(clear) > ManifestLimit * 2)
            throw new InvalidDataException("The saved starting point for reconciling the local copy exceeds the safety limit.");
        WriteProtectedLocalJson(path, "workspace-base-database", clear);
        byte[] protectedBytes = File.ReadAllBytes(path);
        AtomicWrite(
            path + ".sha256",
            System.Text.Encoding.ASCII.GetBytes(Sha256Bytes(protectedBytes) + Environment.NewLine)
        );
    }

    // A background Commit ended at a failed start-up check after an earlier run of it wrote its records (called by
    // CommitRecordsCheckEndsJob, while the job still holds the lease). The records it wrote become the starting point
    // of the local copy, as the next complete check would make them. Without this, an edit that another computer
    // commits to the same records before that check would be reported as changed on both sides.
    //
    // Only when the records in the system folder passed their check in this launcher run and the local copy holds the
    // same records: damaged records may be put back as they were before this Commit, and the old starting point then
    // keeps this Commit's work. Not while a file move waits or is under review: the next complete check needs the old
    // starting point to settle it. The local copy stays marked as changed, so the next Commit finishes the work. A
    // failure here changes nothing. Reads and writes this computer only.
    private void StartLocalCopyAtWrittenRecords(string systemId)
    {
        try
        {
            StartChecksRun run = StartChecksRunFor(LocalWorkspaceKeyRoot(systemId));
            lock (startChecksGate)
                if (run.Stages[StartCheckRecords] != StartCheckState.Passed)
                    return;
            lock (RootLock(systemId))
            {
                string workspaceRoot = LocalWorkspaceRoot(systemId);
                LocalWorkspaceState state = ReadLocalWorkspaceState(workspaceRoot);
                ManifestCacheRecord last = ReadLocalManifestCacheRecord(Root(systemId));
                if (state == null || last == null || state.PendingMoveCount != 0 || state.MoveReviewCount != 0)
                    return;
                Dictionary<string, object> written = ValidateDatabase(last.Manifest);
                string localHash = StateHash(ReadLocalWorkspaceDatabase(workspaceRoot)),
                    before = state.BaseSharedSha256;
                if (!String.Equals(StateHash(written), localHash, StringComparison.OrdinalIgnoreCase))
                    return;
                // The state first: stopped between the two, the next complete check finds the starting point current.
                state.BaseSharedSha256 = last.SharedSha256.ToLowerInvariant();
                WriteLocalWorkspaceState(workspaceRoot, state);
                try
                {
                    WriteLocalWorkspaceBaseDatabase(workspaceRoot, written, last.SharedSha256);
                }
                catch
                {
                    state.BaseSharedSha256 = before;
                    WriteLocalWorkspaceState(workspaceRoot, state);
                }
            }
        }
        catch { }
    }

    private bool TryReadLocalWorkspaceBaseDatabase(
        string workspaceRoot,
        out Dictionary<string, object> database,
        out string sharedSha256
    )
    {
        database = null;
        sharedSha256 = null;
        string path = LocalWorkspaceBasePath(workspaceRoot),
            checksumPath = path + ".sha256";
        try
        {
            if (!File.Exists(path) || !File.Exists(checksumPath))
                return false;
            byte[] bytes = File.ReadAllBytes(path);
            string expected = ReadText(checksumPath, 1024).Trim();
            if (!IsSha256(expected) || !String.Equals(expected, Sha256Bytes(bytes), StringComparison.OrdinalIgnoreCase))
                return false;
            Dictionary<string, object> envelope = ObjectDictionary(
                json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-base-database", ManifestLimit * 2))
            );
            sharedSha256 = Convert.ToString(envelope["sharedSha256"], CultureInfo.InvariantCulture);
            if (!IsSha256(sharedSha256))
                return false;
            database = ObjectDictionary(envelope["database"]);
            ValidateDatabaseObject(database);
            return true;
        }
        catch
        {
            database = null;
            sharedSha256 = null;
            return false;
        }
    }

    private Dictionary<string, object> MergeLocalWorkspaceDatabase(
        Dictionary<string, object> baseDatabase,
        Dictionary<string, object> localDatabase,
        Dictionary<string, object> sharedDatabase,
        Func<string, string, bool, bool> isFileOf
    )
    {
        ValidateDatabaseObject(baseDatabase);
        ValidateDatabaseObject(localDatabase);
        ValidateDatabaseObject(sharedDatabase);
        var conflicts = new List<string>();
        object[] mergedSystems = MergeRecordArray(
                "system",
                ObjectArray(baseDatabase["systems"]),
                ObjectArray(localDatabase["systems"]),
                ObjectArray(sharedDatabase["systems"]),
                conflicts,
                isFileOf
            ),
            mergedUsers = MergeRecordArray(
                "user",
                ObjectArray(baseDatabase["users"]),
                ObjectArray(localDatabase["users"]),
                ObjectArray(sharedDatabase["users"]),
                conflicts,
                isFileOf
            );
        if (conflicts.Count > 0)
            throw new InvalidDataException(
                "The records file in the system folder and the local copy on this computer changed the same "
                    + conflicts.Count.ToString(CultureInfo.InvariantCulture)
                    + " record(s): "
                    + String.Join(", ", conflicts.Take(20).ToArray())
                    + ". Exclusive Full Access prevented a stale overwrite; reconcile these records before the next Commit."
            );
        Dictionary<string, object> merged = ObjectDictionary(json.DeserializeObject(json.Serialize(sharedDatabase)));
        merged["systems"] = mergedSystems;
        merged["users"] = mergedUsers;
        merged["updated"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        merged["lastWriterVersion"] = CurrentApplicationVersion;
        // Keep the stricter minimum: local users merged in (an In Progress user, for example) may need a newer release.
        string localMinimum = Convert.ToString(localDatabase["minimumApplicationVersion"], CultureInfo.InvariantCulture),
            sharedMinimum = Convert.ToString(merged["minimumApplicationVersion"], CultureInfo.InvariantCulture);
        if (CompareApplicationVersions(localMinimum, sharedMinimum) > 0)
            merged["minimumApplicationVersion"] = localMinimum;
        ValidateDatabaseObject(merged);
        return merged;
    }

    private object[] MergeRecordArray(
        string label,
        object[] baseItems,
        object[] localItems,
        object[] sharedItems,
        List<string> conflicts,
        Func<string, string, bool, bool> isFileOf
    )
    {
        Dictionary<string, Dictionary<string, object>> baseline = RecordsById(baseItems, label),
            local = RecordsById(localItems, label),
            shared = RecordsById(sharedItems, label);
        var ids = new SortedSet<string>(baseline.Keys, StringComparer.Ordinal);
        ids.UnionWith(local.Keys);
        ids.UnionWith(shared.Keys);
        var merged = new List<object>();
        foreach (string id in ids)
        {
            Dictionary<string, object> baseItem,
                localItem,
                sharedItem;
            baseline.TryGetValue(id, out baseItem);
            local.TryGetValue(id, out localItem);
            shared.TryGetValue(id, out sharedItem);
            Dictionary<string, object> selected;
            if (!TryMergeRecord(baseItem, localItem, sharedItem, out selected))
            {
                // A hash that one side added to a Document that had none is no edit (PortableMergedRecordHashes.cs).
                ShareAddedHashes(ref baseItem, ref localItem, ref sharedItem, isFileOf);
                if (!TryMergeRecord(baseItem, localItem, sharedItem, out selected))
                {
                    conflicts.Add(label + " " + id);
                    continue;
                }
            }
            if (selected == null)
                continue;
            Dictionary<string, object> copy = ObjectDictionary(json.DeserializeObject(json.Serialize(selected)));
            object[] combinedLog =
                localItem != null && sharedItem != null ? CombinedComplianceLog(localItem, sharedItem) : null;
            if (combinedLog != null)
                copy["complianceLog"] = combinedLog;
            merged.Add(copy);
        }
        return merged.ToArray();
    }

    // The record of the side that changed it, or of both when they made the same change; false when they differ. Compliance
    // history is recorded automatically on both computers, so it never counts as a conflicting edit: records are compared
    // without it, and the two histories are combined afterward.
    private bool TryMergeRecord(
        Dictionary<string, object> baseItem,
        Dictionary<string, object> localItem,
        Dictionary<string, object> sharedItem,
        out Dictionary<string, object> selected
    )
    {
        Dictionary<string, object> baseCore = WithoutComplianceLog(baseItem),
            localCore = WithoutComplianceLog(localItem),
            sharedCore = WithoutComplianceLog(sharedItem);
        bool localUnchanged = RecordsEqual(localCore, baseCore);
        selected = localUnchanged ? sharedItem : localItem;
        return localUnchanged || RecordsEqual(sharedCore, baseCore) || RecordsEqual(localCore, sharedCore);
    }

    private static Dictionary<string, object> WithoutComplianceLog(Dictionary<string, object> record)
    {
        if (record == null || !record.ContainsKey("complianceLog"))
            return record;
        var copy = new Dictionary<string, object>(record);
        copy.Remove("complianceLog");
        return copy;
    }

    // Every recorded day from both histories, oldest first. Where both recorded the same day, the shared master wins.
    private static object[] CombinedComplianceLog(
        Dictionary<string, object> localItem,
        Dictionary<string, object> sharedItem
    )
    {
        if (!localItem.ContainsKey("complianceLog") && !sharedItem.ContainsKey("complianceLog"))
            return null;
        var byDay = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (Dictionary<string, object> source in new[] { localItem, sharedItem })
        {
            object[] log = source.ContainsKey("complianceLog") ? source["complianceLog"] as object[] : null;
            if (log == null)
                continue;
            foreach (object raw in log)
            {
                Dictionary<string, object> entry = raw as Dictionary<string, object>;
                if (entry != null && entry.ContainsKey("on") && entry["on"] is string)
                    byDay[(string)entry["on"]] = new Dictionary<string, object>
                    {
                        { "on", entry["on"] },
                        {
                            "compliant",
                            entry.ContainsKey("compliant") && entry["compliant"] is bool && (bool)entry["compliant"]
                        },
                    };
            }
        }
        return byDay.Values.Skip(Math.Max(0, byDay.Count - ComplianceLogLimit)).ToArray();
    }

    private static Dictionary<string, Dictionary<string, object>> RecordsById(object[] items, string label)
    {
        var result = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (object value in items)
        {
            Dictionary<string, object> record = ObjectDictionary(value);
            string id = Convert.ToString(record["id"], CultureInfo.InvariantCulture);
            if (String.IsNullOrWhiteSpace(id) || result.ContainsKey(id))
                throw new InvalidDataException(
                    "The " + label + " record set contains a missing or duplicate identity."
                );
            result[id] = record;
        }
        return result;
    }

    // The order of the fields does not count: records read from disk can have another one than the page's.
    private bool RecordsEqual(Dictionary<string, object> left, Dictionary<string, object> right)
    {
        if (left == null || right == null)
            return left == null && right == null;
        return String.Equals(
            Sha256(json.Serialize(Canonical(left))),
            Sha256(json.Serialize(Canonical(right))),
            StringComparison.OrdinalIgnoreCase
        );
    }
}
