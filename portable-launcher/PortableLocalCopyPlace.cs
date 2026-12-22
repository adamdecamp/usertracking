using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// Where the local copy of a system is on this computer, and the one-time move of a local copy made by an older release.
//
// The place is <parent>\W\<16 characters>. Earlier releases used <parent>\Local Workspaces\<24 characters> (the same
// key, 23 characters longer) unless that was over 120 characters. The path of every Document in the local copy
// starts with it, so the shorter place leaves more room for names.
//
// The local copy can hold the only copy of work that was not committed. So it is moved by one folder rename, which
// Windows does completely or not at all, and never file by file; nothing here deletes, overwrites or merges a local
// copy. A stop before the rename leaves the copy at the old place and a stop after it leaves it at the new one; the next
// start finds it at either.
//
// MoveOlderLocalCopies runs once per launcher start, before the first request, the background Commit and the watcher of
// the local copy. The caller says whether this launcher is the only one (PortableCommitJobSession.cs). When Windows
// refuses the rename (an open file, a folder open in File Explorer, no rights), or the copy must stay as it is
// (MustStay), the old place is used for this run and the next start tries again.
//
// An operator can start an older release after the move. It does not know the new place: it makes a fresh local copy at
// the old place from the system folder and does not show the work that waits here. That work stays where it is. When
// this release runs again both places exist, neither is moved, and the one with more to lose is used
// (ChooseLocalCopyPlace; LocalCopyUse gives the order), the new place when they are equal. The operator is told where
// the other one is while it may hold changes or holds files that can wait or were set aside. What makes a copy
// MayHoldChanges is work the operator can finish in the app (or a file the app cannot read), so once that is done in
// the copy in use, the next start uses the other one if such work waits in it, and the work in both reaches the system
// folder. Files that can stay for weeks, such as a REWORK file that waits for a correction and the ZIP it came from,
// rank below that (HoldsFilesThatCanWait), so they do not keep the other copy from opening.
internal sealed partial class PortableStorage
{
    private const string LocalCopyDirectoryName = "W";
    private const string OlderLocalCopyDirectoryName = "Local Workspaces";
    private const int LocalCopyKeyLength = 16;
    private const int OlderLocalCopyKeyLength = 24;
    private const int OlderLocalCopyPathLimit = 120;

    // How much longer the old place is than the new one.
    private const int OlderLocalCopyExtraLength = 23;

    private enum LocalCopyUse
    {
        // No folder, or no files but the receipts of requests.
        Unused,

        // Nothing waits in it, and it has none of the files below.
        Committed,

        // Nothing waits in it for Sync, review or Commit, but it holds files that may be nowhere else and that no
        // Commit copies (HoldsSetAsideFiles), or an old copy on the system folder that its next Commit removes.
        HoldsSetAsideFiles,

        // Nothing waits in it but PDFs or ZIPs that the local evidence map does not have and that can stay as they are:
        // files marked REWORK, which wait for a correction, the ZIPs they came from (AreKeptReworkZips), and files that
        // only the Legacy Import mode of Sync lists. Below MayHoldChanges, so that they never keep the changes in the
        // other copy from opening.
        HoldsFilesThatCanWait,

        // Changes wait in it, or it could not be read well enough to know.
        MayHoldChanges,

        // A background Commit in it has not finished.
        HoldsCommitJob,
    }

    private sealed class LocalCopyPlace
    {
        public string Folder;

        // The other place, when it exists and holds changes or files that are not shown; else null.
        public string Other;
    }

    // The place of each local copy asked for, by its 24-character key, so the answer stays the same until the launcher
    // closes.
    private readonly Dictionary<string, LocalCopyPlace> localCopyPlaces = new Dictionary<string, LocalCopyPlace>(
        StringComparer.OrdinalIgnoreCase
    );

    private LocalCopyPlace LocalCopyPlaceOf(string key)
    {
        lock (localCopyPlaces)
        {
            LocalCopyPlace place;
            if (!localCopyPlaces.TryGetValue(key, out place))
                localCopyPlaces[key] = place = ChooseLocalCopyPlace(LocalWorkspaceParentDirectory(), key);
            return place;
        }
    }

    private LocalCopyPlace ChooseLocalCopyPlace(string parent, string key)
    {
        string folder = Path.Combine(parent, LocalCopyDirectoryName, key.Substring(0, LocalCopyKeyLength)),
            older = Path.Combine(parent, OlderLocalCopyDirectoryName, key);
        if (older.Length > OlderLocalCopyPathLimit || IsAbsent(older))
            return new LocalCopyPlace { Folder = folder };
        if (IsAbsent(folder))
            return new LocalCopyPlace { Folder = older };
        LocalCopyUse use = UseOfLocalCopy(folder),
            olderUse = UseOfLocalCopy(older);
        return use >= olderUse
            ? new LocalCopyPlace { Folder = folder, Other = olderUse >= LocalCopyUse.HoldsSetAsideFiles ? older : null }
            : new LocalCopyPlace { Folder = older, Other = use >= LocalCopyUse.HoldsSetAsideFiles ? folder : null };
    }

    // Asked only when both places exist. Reads only.
    private LocalCopyUse UseOfLocalCopy(string root)
    {
        try
        {
            CommitJobLoadResult job = LoadCommitJobAt(root, null);
            if (job.Status == CommitJobLoadStatus.Loaded && !CommitJobRunner.IsTerminal(job.Job.Phase))
                return LocalCopyUse.HoldsCommitJob;
            string system = Path.Combine(root, SystemDirectoryName);
            string[] receipts =
            {
                Path.Combine(system, "Operation Receipts") + "\\",
                Path.Combine(system, "Recovery") + "\\",
            };
            if (
                !Directory
                    .EnumerateFiles(root, "*", SearchOption.AllDirectories)
                    .Any(file => !receipts.Any(folder => file.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
            )
                return LocalCopyUse.Unused;
            if (IsAbsent(Path.Combine(system, LocalWorkspaceStateFilename)))
                return LocalCopyUse.MayHoldChanges;
            LocalWorkspaceState state = ReadLocalWorkspaceState(root);
            Dictionary<string, object>[] items = LocalMapItems(root);
            int moves,
                reviews,
                oldCopies;
            CountShareMoves(items, out moves, out reviews, out oldCopies);
            if (
                state == null
                || state.Dirty
                || moves + reviews > 0
                || items.Any(item => Convert.ToBoolean(item["pending"], CultureInfo.InvariantCulture))
                || MustStay(root)
                || !IsAbsent(LocalWorkspaceChangeMarkerPath(root))
                || !IsAbsent(ShareMoveAuditPath(root))
                || ChangedRecordedEvidencePending(root)
                || PendingCommitFileCount(root) > 0
                || AnyFile(LocalUnarchiveDirectory(root, true), "*" + UnarchiveSidecarSuffix)
            )
                return LocalCopyUse.MayHoldChanges;
            string[] loose = LooseFiles(root);
            // Sync passes over a file the map has as committed.
            var committed = new HashSet<string>(
                items.Select(item => (MapField(item, "localPath") ?? "").Replace('\\', '/')),
                StringComparer.OrdinalIgnoreCase
            );
            string[] waiting = loose
                .Where(file => !committed.Contains(file) && WaitsInOrganizationFolder(root, file))
                .ToArray();
            if (waiting.Length > 0 && !AreKeptReworkZips(root, waiting, loose))
                return LocalCopyUse.MayHoldChanges;
            if (loose.Any(file => !committed.Contains(file) && LegacyImportLists(file)))
                return LocalCopyUse.HoldsFilesThatCanWait;
            return oldCopies > 0 || loose.Length > 0 || HoldsSetAsideFiles(root)
                ? LocalCopyUse.HoldsSetAsideFiles
                : LocalCopyUse.Committed;
        }
        catch (Exception)
        {
            return LocalCopyUse.MayHoldChanges;
        }
    }

    // The local evidence map itself: the counts in the status record can be unknown, for example in a fresh copy.
    private Dictionary<string, object>[] LocalMapItems(string root)
    {
        string path = SystemFilePath(root, LocalWorkspaceEvidenceFilename);
        if (IsAbsent(path))
            return new Dictionary<string, object>[0];
        Dictionary<string, object> map = ObjectDictionary(
            json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-evidence", ManifestLimit))
        );
        return ObjectArray(map["items"]).Select(ObjectDictionary).ToArray();
    }

    // The files outside a Complete folder, as paths below the root with "/": all in the organizations' folders but
    // Windows' own, and elsewhere only the PDFs and ZIPs Legacy Import lists.
    private static string[] LooseFiles(string root)
    {
        string[] windowsFiles = { "desktop.ini", "Thumbs.db" };
        return Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(file =>
                !IsFinalCompleteLocalEvidencePath(root, file)
                && !windowsFiles.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
            )
            .Select(file => Relative(root, file).Replace('\\', '/'))
            .Where(file => IsBelowOrganizations(file) || LegacyImportLists(file))
            .ToArray();
    }

    private static bool IsBelowOrganizations(string relative)
    {
        return relative.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase);
    }

    // True for a loose PDF or ZIP that waits in a New SAARs folder or for Daily Sync: one it lists (ScanWithJournal), or
    // one in an Incoming folder, which it first moves to where it lists it (MigrateLegacyRetainedEvidence). In a
    // local copy from before the evidence map, Commit reads the other folders too. Elsewhere a file marked REWORK does
    // not count, although Daily Sync lists it: it can wait for weeks for its correction. When a Document that was not
    // committed is marked REWORK, its records are still saved as not committed (Dirty), which counts until the Commit.
    // One kind of file that counts can stay as well: a loose copy of a committed Document whose name is too long here
    // (StaysAsRecorded). That is rare, and the file is not told apart from a new one here.
    private static bool WaitsInOrganizationFolder(string root, string relative)
    {
        string[] parts = relative.Split('/'),
            folders = parts.Take(parts.Length - 1).ToArray();
        if (!IsPdfOrZip(relative) || !IsBelowOrganizations(relative))
            return false;
        bool incoming =
            folders.Length > 2
            && String.Equals(folders[2], SafePart(folders[1], 80) + " Incoming", StringComparison.OrdinalIgnoreCase);
        return folders.Any(IsNewSaarsDirectory)
            || !IsReworkMarkedEvidencePath(relative) && (incoming || IsOrganizationIntakeEvidencePath(relative))
            || IsAbsent(SystemFilePath(root, LocalWorkspaceEvidenceRecoveryMarkerFilename))
                && !folders.Any(IsReworkStorageDirectory);
    }

    // True when each of the waiting files is a ZIP in an organization's folder whose PDF is also there as a file marked
    // REWORK. Marking a ZIP REWORK extracts that PDF and keeps the ZIP (MoveEvidenceToRework), which Daily Sync then
    // lists again for as long as it is there. The PDFs are compared by content, so a new ZIP counts as work. A ZIP that
    // is not one readable PDF counts as well, and so does everything when a REWORK PDF cannot be read, as this throws.
    private static bool AreKeptReworkZips(string root, string[] waiting, string[] loose)
    {
        Func<string, string> folderAndPdf = file =>
            file.Substring(0, file.LastIndexOf('/') + 1) + EvidencePdfSha256(Path.Combine(root, file));
        string error;
        if (
            IsAbsent(SystemFilePath(root, LocalWorkspaceEvidenceRecoveryMarkerFilename))
            || !waiting.All(file =>
                file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && IsOrganizationIntakeEvidencePath(file)
                && TryValidateEvidenceFile(Path.Combine(root, file), out error)
            )
        )
            return false;
        var marked = new HashSet<string>(
            loose
                .Where(file =>
                    file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && IsReworkMarkedEvidencePath(file)
                )
                .Select(folderAndPdf),
            StringComparer.OrdinalIgnoreCase
        );
        return waiting.All(file => marked.Contains(folderAndPdf(file)));
    }

    // True for a loose PDF or ZIP Legacy Import lists in the local copy (ScanWithJournal), for example one put in a
    // Document folder that the map does not have, or outside the organizations' folders. No Sync of the local copy looks
    // in a Rework, Archive or Complete folder, so a file there is only set aside, and none looks in R.A.P.T.O.R.'s own
    // folders.
    private static bool LegacyImportLists(string relative)
    {
        string[] parts = relative.Split('/');
        return IsPdfOrZip(relative)
            && !parts
                .Take(parts.Length - 1)
                .Any(folder => IsManagedStorageDirectory(folder) || IsCompleteStorageDirectory(folder));
    }

    private static bool IsPdfOrZip(string path)
    {
        return path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    // True when the System folder holds files no Commit copies: returned SAARs that were handled and can be put back,
    // SAAR copies no record names, and SAAR copies, reports, error reports and unarchived PDFs that were set aside.
    private static bool HoldsSetAsideFiles(string root)
    {
        string system = Path.Combine(root, SystemDirectoryName),
            copies = LocalSaarCopiesRoot(root);
        return HoldsHandledSaars(Path.Combine(system, NewSaarsHandledDirectoryName))
            || AnyFile(Path.Combine(system, SaarQuarantineDirectoryName), "*")
            || AnyFile(LocalUnarchiveDirectory(root, true), "*")
            || AnyFile(Path.Combine(LocalReportsDirectory(root), "Rejected"), "*")
            || AnyFile(LocalErrorFallbackDirectory(root), "*")
            || !IsAbsent(copies)
                && Directory
                    .EnumerateFiles(copies, "*" + SaarHeldSuffix, SearchOption.AllDirectories)
                    .Select(mark => mark.Substring(0, mark.Length - SaarHeldSuffix.Length))
                    .Any(copy => !IsAbsent(copy) && IsAbsent(copy + SaarPublishedSuffix));
    }

    // R.A.P.T.O.R.'s own files there are not SAARs: the count of Commits (.last-commit), which stays after the last SAAR
    // is purged, an unfinished write (.isut-), and a note whose SAAR is gone.
    private static bool HoldsHandledSaars(string handled)
    {
        return !IsAbsent(handled)
            && Directory
                .EnumerateFiles(handled, "*", SearchOption.AllDirectories)
                .Any(file =>
                    !Path.GetFileName(file).StartsWith(".", StringComparison.Ordinal)
                    && !(
                        file.EndsWith(NewSaarNoteSuffix, StringComparison.OrdinalIgnoreCase)
                        && IsAbsent(file.Substring(0, file.Length - NewSaarNoteSuffix.Length))
                    )
                );
    }

    private static bool AnyFile(string folder, string pattern)
    {
        return !IsAbsent(folder) && Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories).Any();
    }

    // Moves every local copy at the old place to the new one. onlyLauncher: this process is the only launcher of this
    // Windows user on this computer, and stays so until it ends. Does nothing once a local copy's place was given out, so
    // no other thread uses one. Never throws; a copy that is not moved is not an error.
    internal void MoveOlderLocalCopies(bool onlyLauncher)
    {
        lock (localCopyPlaces)
        {
            if (!onlyLauncher || localCopyPlaces.Count > 0)
                return;
            string[] copies;
            string parent = LocalWorkspaceParentDirectory(),
                older = Path.Combine(parent, OlderLocalCopyDirectoryName),
                newer = Path.Combine(parent, LocalCopyDirectoryName);
            try
            {
                if (IsAbsent(older) || IsLink(older) || !IsAbsent(newer) && IsLink(newer))
                    return;
                copies = Directory.GetDirectories(older);
            }
            catch (Exception)
            {
                return;
            }
            foreach (string copy in copies)
                try
                {
                    string key = Path.GetFileName(copy);
                    if (!Regex.IsMatch(key, @"\A[0-9a-f]{24}\z") || copy.Length > OlderLocalCopyPathLimit)
                        continue;
                    string folder = Path.Combine(newer, key.Substring(0, LocalCopyKeyLength));
                    if (!IsAbsent(folder) || IsLink(copy) || MustStay(copy))
                        continue;
                    Directory.CreateDirectory(newer);
                    Directory.Move(copy, folder);
                    MoveLocalCopyCache(copy, folder);
                }
                catch (Exception) { }
        }
    }

    // True while a local copy has a background Commit, a Commit that stopped partway or a file operation to finish, or
    // that is not certain. Such a Commit works out again the names it gave, which depend on the place's length
    // (PortableLongNames.cs), and a job is resumed from the place it was saved in. A later start moves the copy once
    // they are finished. A job file that cannot be read may hold a waiting Commit, so it keeps the copy where it is
    // until it can be read or is gone. A job that ended (failed, stopped or needs reconciliation) never runs again and
    // moves with the copy: it can have ended because a path at the old place was too long.
    private bool MustStay(string root)
    {
        string transactions = Path.GetDirectoryName(StorageTransactionPendingPath(root));
        CommitJobLoadResult job = LoadCommitJobAt(root, null);
        return job.Status == CommitJobLoadStatus.Unreadable
            || job.Status == CommitJobLoadStatus.Loaded && !CommitJobRunner.IsTerminal(job.Job.Phase)
            || !IsAbsent(Path.Combine(root, SystemDirectoryName, LocalWorkspacePublicationFilename))
            || !IsAbsent(StorageTransactionPendingPath(root))
            || !IsAbsent(transactions) && Directory.EnumerateFiles(transactions, "transaction-*.json").Any();
    }

    // The local copy's Sync journals and index cache are in a folder beside it named from the copy's path. They go with
    // it so that a stopped Sync goes on. Without them it starts over, so a failure here does not matter.
    private void MoveLocalCopyCache(string copy, string folder)
    {
        string cache = PerformanceCachePath(copy),
            moved = PerformanceCachePath(folder);
        if (!IsAbsent(cache) && !IsLink(cache) && IsAbsent(moved))
            Directory.Move(cache, moved);
    }

    // True only on proof: a file or folder that cannot be looked at counts as there.
    private static bool IsAbsent(string path)
    {
        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsLink(string path)
    {
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    // The other place of a system folder's local copy when it may hold changes or files that are not shown; else null.
    // The same until the launcher closes, so an answer that was lost loses nothing. The page tells it once.
    private string OtherLocalCopy(string sharedRoot)
    {
        return LocalCopyPlaceOf(LocalCopyKey(sharedRoot)).Other;
    }

    // The answer of select-confirm, once the chosen folder is mapped.
    internal string ConfirmedFolder(string systemId)
    {
        string manifest = ReadManifest(systemId),
            other = OtherLocalCopy(LocalWorkspaceKeyRoot(systemId));
        return "{\"folderName\":"
            + json.Serialize(FolderName(systemId))
            + (other == null ? "" : ",\"otherLocalCopy\":" + json.Serialize(other))
            + ",\"manifest\":"
            + (manifest ?? "null")
            + "}";
    }

    // A path as long as the local copy's was at the old place, for names an earlier release shortened to fit it
    // (IsGivenUpName). workspaceRoot itself when it had no old place.
    private static string AsLongAsOlderPlace(string workspaceRoot)
    {
        return
            Path.GetFileName(workspaceRoot).Length != LocalCopyKeyLength
            || workspaceRoot.Length + OlderLocalCopyExtraLength > OlderLocalCopyPathLimit
            ? workspaceRoot
            : workspaceRoot + new string('0', OlderLocalCopyExtraLength);
    }
}
