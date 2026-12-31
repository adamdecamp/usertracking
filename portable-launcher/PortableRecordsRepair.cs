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
        KeepDamagedRecords(root, bytes);
        return null;
    }

    // The name of the copy.
    private static string KeepDamagedRecords(string root, byte[] bytes)
    {
        string kept = Path.Combine(
            CatalogRecoveryDirectory(root),
            "damaged-" + Sha256Bytes(bytes).Substring(0, 32) + ".json"
        );
        if (!File.Exists(kept))
            AtomicWrite(kept, bytes);
        return Path.GetFileName(kept);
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
