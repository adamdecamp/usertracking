using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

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
            null,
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
        string kept = Path.Combine(
            CatalogRecoveryDirectory(root),
            "damaged-" + Sha256Bytes(bytes).Substring(0, 32) + ".json"
        );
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
    // combines them with the restored records. When that cannot be done nothing is written, and the page offers a
    // restore that sets them aside (app/application/guided-restore.ts knows this message by its first sentence).
    private void RequireLocalChangesFitBackup(string systemId, Dictionary<string, object> restored)
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId);
        LocalWorkspaceState state;
        if (!LocalCopyMayHoldChanges(workspaceRoot, out state))
            return;
        string reason;
        try
        {
            Dictionary<string, object> local = ReadLocalWorkspaceDatabase(workspaceRoot),
                baseDatabase;
            string baseSharedHash;
            if (
                state != null
                && TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out baseDatabase, out baseSharedHash)
                && String.Equals(baseSharedHash, state.BaseSharedSha256, StringComparison.OrdinalIgnoreCase)
            )
            {
                MergeLocalWorkspaceDatabase(
                    baseDatabase,
                    local,
                    CopyOfRecords(restored),
                    (path, sha256, isLocal) => IsMergedFile(systemId, path, sha256, isLocal)
                );
                return;
            }
            reason = "What is needed to combine them is missing or cannot be read on this computer.";
        }
        catch (InvalidDataException error)
        {
            reason = error.Message;
        }
        catch (FileNotFoundException error)
        {
            reason = error.Message;
        }
        throw new InvalidDataException(
            "This backup cannot be combined with the changes on this computer that were not committed. Nothing was restored. "
                + reason
        );
    }

    // Whether this computer may hold uncommitted changes. A state file that is there but cannot be read, also after
    // waiting a moment for another program that holds it, counts as one that says so; state is null then.
    private bool LocalCopyMayHoldChanges(string workspaceRoot, out LocalWorkspaceState state)
    {
        for (int attempt = 1; ; attempt++)
        {
            state = ReadLocalWorkspaceState(workspaceRoot);
            if (state != null)
                return state.Dirty;
            if (!File.Exists(LocalWorkspaceStatePath(workspaceRoot)))
                return false;
            if (attempt == 4)
                return true;
            Thread.Sleep(150 * attempt);
        }
    }

    private Dictionary<string, object> CopyOfRecords(Dictionary<string, object> records)
    {
        return ObjectDictionary(json.DeserializeObject(json.Serialize(records)));
    }

    // A restore outside guided recovery replaces the uncommitted changes of this computer as well. They are copied to
    // the local Recovery Archives first: a review ZIP when they can be read, else the protected files as they are.
    private void SetLocalChangesAside(string systemId)
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId);
        LocalWorkspaceState state;
        if (!LocalCopyMayHoldChanges(workspaceRoot, out state))
            return;
        Dictionary<string, object> local = null;
        try
        {
            local = ReadLocalWorkspaceDatabase(workspaceRoot);
        }
        catch (InvalidDataException) { }
        catch (FileNotFoundException) { }
        string kept;
        if (local != null)
            kept = Convert.ToString(
                CreateLegacyWorkspaceReviewPackage(
                    systemId,
                    systemId,
                    new LegacyWorkspaceRecoveryState
                    {
                        WorkspaceRoot = workspaceRoot,
                        WorkspaceState = state ?? new LocalWorkspaceState { BaseSharedSha256 = "", SavedAtUtc = "" },
                        LocalDatabase = local,
                    },
                    "before-restore-"
                )["filename"],
                CultureInfo.InvariantCulture
            );
        else
        {
            string archive = UniqueRecoveryPath(
                RecoveryArchiveRoot(workspaceRoot),
                "before-restore-" + RecoveryTimestamp()
            );
            Directory.CreateDirectory(archive);
            HardenLocalWorkspaceAcl(archive);
            string records = LocalWorkspaceManifestPath(workspaceRoot),
                start = LocalWorkspaceBasePath(workspaceRoot);
            foreach (
                string file in new[]
                {
                    records,
                    records + ".sha256",
                    start,
                    start + ".sha256",
                    LocalWorkspaceStatePath(workspaceRoot),
                }
            )
                if (File.Exists(file))
                    File.Copy(file, Path.Combine(archive, Path.GetFileName(file)));
            kept = Path.GetFileName(archive);
        }
        AppendStartedWithWaitingAudit(
            systemId,
            workspaceRoot,
            "a restore started",
            others =>
                "RESTORE STARTED: the uncommitted changes to records on this computer were copied to "
                + kept
                + " in its Recovery Archives folder before the records are replaced"
        );
    }

    // The restored records are the local copy's records and its starting point, as the page shows them. Without this
    // the next Commit is refused, and an edit to a record that the restore changed can no longer be combined. New
    // Documents and file moves that wait stay waiting. A move a stopped Commit already made is settled first, as the
    // complete check does; one that the restored records overtook goes to review. While the start-up checks have not
    // passed neither is decided here: the next complete check or Commit does it.
    private void StartLocalCopyAtRestoredRecords(
        string systemId,
        Dictionary<string, object> written,
        string sharedSha256
    )
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId);
        LocalWorkspaceState state;
        bool changed = LocalCopyMayHoldChanges(workspaceRoot, out state);
        if (state == null && !changed)
            return;
        Dictionary<string, object> local = CopyOfRecords(written),
            before;
        string beforeHash;
        if (MovesMaySettle(systemId, state))
        {
            SettleCommittedMoves(systemId, state, written);
            if (TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out before, out beforeHash))
                try
                {
                    ReviewShareMovesAfterRebase(systemId, before, written, local);
                }
                // A damaged map of local files stops the next Commit, which says so.
                catch (InvalidDataException) { }
        }
        WriteLocalWorkspaceDatabase(workspaceRoot, local, sharedSha256, changed);
        WriteLocalWorkspaceBaseDatabase(workspaceRoot, CopyOfRecords(written), sharedSha256);
    }

    // The last step of a restore: the system folder already holds the restored records, so a failure here is said as
    // that (app/application/guided-restore.ts knows the first sentence) and recorded.
    private void RestartLocalCopy(string systemId, Dictionary<string, object> written, string sharedSha256, string what)
    {
        try
        {
            StartLocalCopyAtRestoredRecords(systemId, written, sharedSha256);
        }
        catch (Exception error)
        {
            try
            {
                AppendAudit(
                    systemId,
                    what + "; restored in the system folder, but the local copy on this computer could not be updated"
                );
            }
            catch { }
            throw new InvalidDataException(
                "The records in the system folder were restored, but the local copy on this computer could not be updated. Close R.A.P.T.O.R. and start it again in Full Access. "
                    + CleanLine(error.Message, 200),
                error
            );
        }
    }

    // Made last: without it the backup that was restored still holds these records.
    private void BackUpRestoredRecords(string directory, Dictionary<string, object> restored)
    {
        try
        {
            CreateSnapshot(directory, restored, true);
        }
        catch (Exception error)
        {
            throw new InvalidDataException(
                "The records in the system folder were restored, but a new backup of them could not be made. Close R.A.P.T.O.R. and start it again in Full Access. "
                    + CleanLine(error.Message, 200),
                error
            );
        }
    }

    // The journals in the system folder, each with what it holds, or null when it is no journal that can be read. A
    // file error is thrown: an unread journal may be the one that shows the records are whole.
    private IEnumerable<KeyValuePair<string, Dictionary<string, object>>> StorageJournals(string root)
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
            string text = Encoding.UTF8.GetString(ReadAllBytesWithRetry(path, 1024 * 1024));
            Dictionary<string, object> item = null;
            try
            {
                item = json.DeserializeObject(text) as Dictionary<string, object>;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            yield return new KeyValuePair<string, Dictionary<string, object>>(path, item);
        }
    }

    // The hash of the records file that a write is about to replace, for its journal; "" when the folder lists none. A
    // journal without it could not tell later that nothing was written, so a file that cannot be read now stops the write.
    private static string RecordsHashBeforeWrite(string manifestPath)
    {
        FailAfter("records-before-hash");
        string hash = TryFileHash(manifestPath);
        if (!IsSha256(hash) && !FileIsAbsent(manifestPath))
            throw new IOException(
                "The records file in the system folder cannot be read right now, so the records were not changed. Try again."
            );
        return hash;
    }

    // After a write of the records failed: its journal goes only when nothing was written, which is so when the records
    // file was read and is the one of before, or when there was none and the folder still lists none. In every other
    // case, a file that cannot be read now included, the journal stays: the next save, Commit, restore or complete check
    // with Full Access needs it to finish the write.
    private static void DropUnneededRecordsJournal(string transaction, string manifestPath, string sourceHash)
    {
        if (
            IsSha256(sourceHash)
                ? String.Equals(TryFileHash(manifestPath), sourceHash, StringComparison.OrdinalIgnoreCase)
                : FileIsAbsent(manifestPath)
        )
            CompleteTransaction(transaction);
    }

    private static bool IsRecordsJournal(Dictionary<string, object> journal)
    {
        object operation;
        return journal != null
            && journal.TryGetValue("operation", out operation)
            && String.Equals(operation as string, "manifest-write", StringComparison.Ordinal);
    }

    // For the journals of stopped writes of the records. When one of them wrote the records file that is in place, the
    // file is whole: it gets its checksum, and every records journal goes, that one last, because an earlier one says
    // nothing about this file. Else those go whose write changed nothing, without a new checksum (RecoverTransactions
    // says why): after the next write they would fit no file and stop every later save. True when the file is whole.
    private bool FinishRecordsJournals(string root, string manifestPath)
    {
        var journals = StorageJournals(root).Where(item => IsRecordsJournal(item.Value)).ToArray();
        if (journals.Length == 0)
            return false;
        string live = File.Exists(manifestPath) ? Sha256Bytes(ReadAllBytesWithRetry(manifestPath, ManifestLimit)) : "";
        if (live.Length == 0 && !FileIsAbsent(manifestPath))
            return false;
        Func<KeyValuePair<string, Dictionary<string, object>>, bool> wroteIt = journal =>
            live.Length > 0 && SamePath(MapField(journal.Value, "destinationHash"), live);
        bool whole = journals.Any(wroteIt);
        if (whole)
        {
            WriteManifestChecksum(manifestPath, live);
            EnsureCatalogRecoveryHeads(root, manifestPath);
        }
        foreach (var journal in journals.OrderBy(wroteIt))
            if (whole || live.Length == 0 || SamePath(MapField(journal.Value, "sourceHash"), live))
                CompleteTransaction(journal.Key);
        return whole;
    }

    // A stopped write of the records is finished before the complete check reads them, or the check would call whole
    // records damaged. Only with Full Access, as this writes the system folder.
    private void FinishRecordsBeforeCheck(string systemId, string manifestPath)
    {
        string root = Root(systemId),
            directory = SupportDirectory(root, "Storage Transactions");
        if (
            StartChecksMayRun(systemId, root)
            && WithSharedDirectory(directory, () => Directory.EnumerateFiles(directory, "transaction-*.json").Any())
        )
            lock (RootLock(systemId))
                FinishRecordsJournals(root, manifestPath);
    }

    // The restored records replaced whatever an interrupted save of the records left, so its journal, which would
    // otherwise stop every later save, has nothing more to say. A journal that is itself damaged is renamed and kept,
    // as nothing could ever finish it. Journals of other files stay.
    private void RemoveRecordsJournals(string root)
    {
        foreach (var journal in StorageJournals(root).ToArray())
            if (IsRecordsJournal(journal.Value))
                CompleteTransaction(journal.Key);
            else if (journal.Value == null)
            {
                string directory = Path.GetDirectoryName(journal.Key);
                File.Move(
                    journal.Key,
                    Path.Combine(directory, Path.GetFileName(journal.Key).Replace("transaction-", "unreadable-"))
                );
                RefreshTransactionPendingMarker(directory);
            }
    }
}

internal sealed partial class TrackerContext
{
    private string RestoreEarlierRecords(string systemId, string target)
    {
        return storage.RestorePreviousCatalog(systemId, OptionalQueryValue(target, "expected"));
    }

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
