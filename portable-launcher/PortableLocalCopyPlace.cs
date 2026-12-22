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
// (ChooseLocalCopyPlace): the new place, unless only the old one may hold changes or has a background Commit to finish.
// The operator is told where the other one is while it may hold changes. Once those in use are committed, the next start
// uses the other one, so the work in both reaches the system folder.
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

        // Everything in it is on the system folder.
        Committed,

        // Changes wait in it, or it could not be read well enough to know.
        MayHoldChanges,

        // A background Commit in it has not finished.
        HoldsCommitJob,
    }

    private sealed class LocalCopyPlace
    {
        public string Folder;

        // The other place, when it exists and may hold changes too; else null.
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
            ? new LocalCopyPlace { Folder = folder, Other = olderUse >= LocalCopyUse.MayHoldChanges ? older : null }
            : new LocalCopyPlace { Folder = older, Other = use >= LocalCopyUse.MayHoldChanges ? folder : null };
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
            bool committed =
                state != null
                && !state.Dirty
                && NothingWaitsInMap(root)
                && !MustStay(root)
                && IsAbsent(LocalWorkspaceChangeMarkerPath(root))
                && IsAbsent(ShareMoveAuditPath(root))
                && !ChangedRecordedEvidencePending(root)
                && PendingCommitFileCount(root) == 0
                && !HoldsLooseFiles(root);
            return committed ? LocalCopyUse.Committed : LocalCopyUse.MayHoldChanges;
        }
        catch (Exception)
        {
            return LocalCopyUse.MayHoldChanges;
        }
    }

    // From the local evidence map itself: the counts in the status record can be unknown, for example in a fresh copy.
    private bool NothingWaitsInMap(string root)
    {
        string path = SystemFilePath(root, LocalWorkspaceEvidenceFilename);
        if (IsAbsent(path))
            return true;
        Dictionary<string, object> map = ObjectDictionary(
            json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-evidence", ManifestLimit))
        );
        Dictionary<string, object>[] items = ObjectArray(map["items"]).Select(ObjectDictionary).ToArray();
        int moves,
            reviews,
            oldCopies;
        CountShareMoves(items, out moves, out reviews, out oldCopies);
        return moves + reviews + oldCopies == 0
            && !items.Any(item => Convert.ToBoolean(item["pending"], CultureInfo.InvariantCulture));
    }

    // True when a file is in an organization's folder outside its Complete folder: a Document or SAAR that is not known
    // to be committed.
    private static bool HoldsLooseFiles(string root)
    {
        string organizations = Path.Combine(root, "Organizations");
        return !IsAbsent(organizations)
            && Directory
                .EnumerateFiles(organizations, "*", SearchOption.AllDirectories)
                .Any(file => !IsFinalCompleteLocalEvidencePath(root, file));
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

    // True while a local copy has a background Commit's job file, a Commit that stopped partway or a file operation to
    // finish, or that is not certain. Such a Commit works out again the names it gave, which depend on the place's length
    // (PortableLongNames.cs), and a job is resumed from the place it was saved in. Each ends in normal use, and a later
    // start then moves the copy.
    private static bool MustStay(string root)
    {
        string transactions = Path.GetDirectoryName(StorageTransactionPendingPath(root));
        return !CommitJobFileIsAbsent(Path.Combine(root, CommitJobFilename))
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

    // The other place of the saved system's local copy when it may hold changes that are not shown, once per start.
    private string TakeOtherLocalCopy(string sharedRoot)
    {
        LocalCopyPlace place = LocalCopyPlaceOf(LocalCopyKey(sharedRoot));
        lock (localCopyPlaces)
        {
            string other = place.Other;
            place.Other = null;
            return other;
        }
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
