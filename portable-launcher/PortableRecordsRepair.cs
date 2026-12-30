using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// What the two repair tools, Restore Backup and Restore Earlier Records, need when the records in the system folder are
// damaged. Commit and every other save still refuse damaged records and never write over them.
internal sealed partial class PortableStorage
{
    private const int NewestCatalogVersion = 7;
    private const int NewestRecordsVersion = 14;
    private const string EarlierRecordsDamaged =
        "The earlier records cannot be restored because part of them is damaged or missing. Nothing was changed. Restore a verified backup instead. ";

    // The records in the system folder for the backup a restore makes of them first, or null when they are damaged and
    // so cannot be backed up. They count as damaged only when they are read twice, the folder still answers, and
    // nothing in them says that a newer release wrote them. The damaged records file is kept beside the catalogs.
    private Dictionary<string, object> RecordsBeforeRestore(string root, string manifestPath)
    {
        Dictionary<string, object> records = null;
        Exception damage = ConfirmedStartCheckDamage(
            manifestPath,
            () =>
            {
                string catalogHash;
                try
                {
                    records = ReadManifestFullyVerified(root, manifestPath, true, out catalogHash);
                }
                catch (Exception error)
                {
                    // A value of the wrong kind in a records file that has no checksum.
                    if (
                        error is FormatException
                        || error is InvalidCastException
                        || error is OverflowException
                        || error is KeyNotFoundException
                    )
                        throw new InvalidDataException("The records file holds a value that is not valid.", error);
                    throw;
                }
            }
        );
        if (damage == null)
            return records;
        byte[] bytes = ReadAllBytesWithRetry(manifestPath, ManifestLimit);
        RefuseRecordsOfNewerRelease(bytes);
        string kept = Path.Combine(CatalogRecoveryDirectory(root), "damaged-records-" + Sha256Bytes(bytes) + ".json");
        if (!File.Exists(kept))
            AtomicWrite(kept, bytes);
        return null;
    }

    // Records of a newer release are not damaged, only unreadable here, so this release never replaces them. Read from
    // the text as well, because a damaged file may no longer be JSON.
    private void RefuseRecordsOfNewerRelease(byte[] bytes)
    {
        string text = Encoding.UTF8.GetString(bytes);
        bool newer = Regex
            .Matches(text, "\"minimumApplicationVersion\"\\s*:\\s*\"([0-9.]{1,40})\"")
            .Cast<Match>()
            .Select(match => match.Groups[1].Value)
            .Any(version =>
                ValidApplicationVersion(version) && CompareApplicationVersions(version, CurrentApplicationVersion) > 0
            );
        try
        {
            Dictionary<string, object> stored = ObjectDictionary(json.DeserializeObject(text.TrimStart('\uFEFF')));
            object format;
            bool catalog =
                stored.TryGetValue("storageFormat", out format)
                && String.Equals(format as string, ManifestStorageFormat, StringComparison.Ordinal);
            newer |=
                Convert.ToInt32(stored["version"], CultureInfo.InvariantCulture)
                > (catalog ? NewestCatalogVersion : NewestRecordsVersion);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
        }
        if (newer)
            throw new InvalidDataException(
                "The records in the system folder were written by a newer R.A.P.T.O.R. release, so this release does not replace them. Install the current approved release, then try again."
            );
    }

    // Guided recovery keeps the changes on this computer that were not committed: the complete check after the restore
    // combines them with the restored records. When that cannot be done nothing is written.
    private void RequireLocalChangesFitBackup(string systemId, Dictionary<string, object> restored)
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId);
        LocalWorkspaceState state = ReadLocalWorkspaceState(workspaceRoot);
        Dictionary<string, object> baseDatabase;
        string baseSharedHash;
        if (
            state == null
            || !state.Dirty
            || !TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out baseDatabase, out baseSharedHash)
        )
            return;
        try
        {
            MergeLocalWorkspaceDatabase(
                baseDatabase,
                ReadLocalWorkspaceDatabase(workspaceRoot),
                ObjectDictionary(json.DeserializeObject(json.Serialize(restored))),
                (path, sha256, local) => IsMergedFile(systemId, path, sha256, local)
            );
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException(
                "This backup cannot be combined with the changes on this computer that were not committed. Nothing was restored. Select a newer backup. "
                    + error.Message,
                error
            );
        }
    }

    // A save that stopped part-way leaves a journal. One that can be finished is finished first, which alone can repair
    // the records; one that cannot is removed once the restored records are written (RemoveRecordsJournals).
    private void FinishJournalsBeforeRestore(string root)
    {
        try
        {
            RecoverTransactions(root);
        }
        catch (InvalidDataException) { }
    }

    // The restored records replaced whatever an interrupted save of the records left, so its journal, which would
    // otherwise stop every later save, has nothing more to say. Journals of other files stay.
    private void RemoveRecordsJournals(string root)
    {
        foreach (
            string path in Directory
                .EnumerateFiles(
                    SupportDirectory(root, "Storage Transactions"),
                    "transaction-*.json",
                    SearchOption.TopDirectoryOnly
                )
                .ToArray()
        )
        {
            object operation;
            try
            {
                Dictionary<string, object> item = ObjectDictionary(json.DeserializeObject(ReadText(path, 1024 * 1024)));
                if (!item.TryGetValue("operation", out operation))
                    continue;
            }
            catch (Exception)
            {
                continue;
            }
            if (String.Equals(operation as string, "manifest-write", StringComparison.Ordinal))
                CompleteTransaction(path);
        }
    }

    private Dictionary<string, object> ReadEarlierRecords(string root, byte[] bytes, out string storedMinimum)
    {
        try
        {
            return ReadDatabaseManifest(root, Encoding.UTF8.GetString(bytes), out storedMinimum);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException(EarlierRecordsDamaged + error.Message, error);
        }
    }
}

internal sealed partial class TrackerContext
{
    private string RestoreRecords(string systemId, string target)
    {
        return storage.Restore(
            systemId,
            QueryValue(target, "logical"),
            QueryValue(target, "file"),
            OptionalQueryValue(target, "keep") == "local"
        );
    }
}
