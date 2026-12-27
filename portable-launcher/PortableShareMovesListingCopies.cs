using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The other half of the Full Rescan listings while file moves wait (PortableShareMovesListing.cs): which copies the
// next Commit removes and are therefore not listed, and what Archive recovery asks of the move ledger.
internal sealed partial class PortableStorage
{
    // An old copy, or a copy left by a stopped Commit, is listed as any other file unless the next Commit removes it.
    private void AddCopiesThatStay(ShareListing view, List<DirectoryScanEntry> rows)
    {
        foreach (KeyValuePair<string, ListedOldCopy> pair in view.OldCopies.Where(pair => pair.Value.File != null))
            AddCopyThatStays(view, pair.Key, pair.Value.File, rows);
        foreach (KeyValuePair<string, DirectoryScanEntry> pair in view.LeftoverFiles)
            AddCopyThatStays(view, pair.Key, pair.Value, rows);
    }

    private void AddCopyThatStays(
        ShareListing view,
        string relative,
        DirectoryScanEntry file,
        List<DirectoryScanEntry> rows
    )
    {
        if (CommitRemovesCopy(view, relative))
            view.CopiesLeftOut++;
        else
            rows.Add(ListedEntry(file, relative, relative));
    }

    // relative: the name of an old copy whose File is set, or that of a copy left by a stopped Commit.
    private bool CommitRemovesCopy(ShareListing view, string relative)
    {
        ReadCopyRecords(view);
        // Without readable working records a record may name the file.
        if (view.Working == null)
            return false;
        ListedOldCopy copy;
        return view.OldCopies.TryGetValue(relative, out copy)
            ? IsCopyToRemove(view, relative, copy, view.Working)
            : IsRedundantCopy(
                view.Leftovers[relative],
                view.Root,
                RecordPaths(view.Working),
                view.Records,
                view.Committed
            );
    }

    private void ReadCopyRecords(ShareListing view)
    {
        if (view.RecordsRead)
            return;
        view.RecordsRead = true;
        string workspace = LocalWorkspaceRoot(view.SystemId),
            committedHash;
        TryReadLocalWorkspaceBaseDatabase(workspace, out view.Committed, out committedHash);
        try
        {
            view.Working = ReadLocalWorkspaceDatabase(workspace);
        }
        catch (Exception)
        {
            // Working stays null.
        }
    }

    // The rule of RetireOldCopy: a name that a record or a waiting local file has stays, and so does a file that is not
    // the old copy, or whose Document is not at its new name. One that cannot be read now is tried again by Commit.
    private bool IsCopyToRemove(
        ShareListing view,
        string relative,
        ListedOldCopy copy,
        Dictionary<string, object> working
    )
    {
        string place = PlaceOnShare(copy.Entry);
        if (
            view.Records.ContainsKey(relative)
            || (ArtifactsAt(working, relative).Any() && !RecordsFollowMove(view, relative, place, working))
        )
            return false;
        DirectoryScanEntry kept = view.Kept[place] ?? ShareEntry(view.Root, place);
        if (kept == null)
            return false;
        if (SameSizeAndTime(kept, copy.File))
            return true;
        string sha256 =
            MapField(copy.Holder, "retireSha256")
            ?? MapField(copy.Entry, "publishedSha256")
            ?? MapField(copy.Entry, "sha256");
        try
        {
            return IsOldCopy(
                    view.Root,
                    ShareHash(copy.File.Path),
                    place,
                    ShareMoveIdentity(copy.Holder, null, null, sha256),
                    true
                ) && MatchesExpected(kept.Path, ShareHash(kept.Path), sha256);
        }
        catch (InvalidDataException)
        {
            // Larger than any Document may be: it changed.
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    // True when Commit points every record at the old name of a file that no record named when it was moved at the new
    // name (FollowShareMoveNames), so none keeps the old copy there.
    private bool RecordsFollowMove(ShareListing view, string relative, string place, Dictionary<string, object> working)
    {
        try
        {
            return ReadShareMoveNames(LocalWorkspaceRoot(view.SystemId))
                .Any(name =>
                    name.Moved
                    && SamePath(name.From, relative)
                    && SamePath(name.To, place)
                    && !NamedByOtherDocument(
                        working,
                        relative,
                        new HashSet<string>(name.Identity, StringComparer.OrdinalIgnoreCase)
                    )
                );
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            // Commit stops on such a file as well.
            return false;
        }
    }

    // Archive recovery: the recorded path names the file of a waiting move, which is still at its old name, so nothing
    // is searched for in the Archive. One existence check, only for such a path with no file at it.
    private bool WaitsAtOldName(ShareListing view, string recordedPath)
    {
        Dictionary<string, object> entry =
            view == null || view.ByName.Count == 0 ? null : WaitingMoveAt(view.SystemId, view.Records, recordedPath);
        string path = entry == null ? null : RecordedPathUnder(view.Root, MapField(entry, "shareSource"));
        return path != null && File.Exists(path);
    }

    // Archive recovery: an archived file it does not take, because the next Commit moves or removes it. An old copy or a
    // copy left by a stopped Commit that is the last file of its Document is taken, as Commit would leave it there.
    private bool StaysInArchive(ShareListing view, string path)
    {
        if (view == null)
            return false;
        string relative = view.RelativeOf(path);
        if (view.HoldsWaiting(relative))
            return true;
        ListedOldCopy copy;
        if (view.OldCopies.TryGetValue(relative, out copy))
        {
            copy.File = ShareEntry(view.Root, relative);
            // Gone, or its path is too long to open: recovery says so itself.
            return copy.File != null && CommitRemovesCopy(view, relative);
        }
        return view.Leftovers.ContainsKey(relative) && CommitRemovesCopy(view, relative);
    }

    // Archive recovery puts no file at the old or new name of a waiting move, or at that of an old copy. A Document left
    // for review has its own name still, and its file is put back there as before.
    private static void RefuseHeldName(ShareListing view, string destination)
    {
        if (view != null && view.Keeps(destination))
            throw new InvalidDataException(
                "A file move that is not finished has this file's name in the active document-type folder. Commit first,"
                    + " then run a Full Rescan again."
            );
    }
}
