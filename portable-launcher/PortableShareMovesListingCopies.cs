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
        string workspace = LocalWorkspaceRoot(view.SystemId),
            committedHash;
        HashSet<string> named = null;
        Dictionary<string, object> committed;
        TryReadLocalWorkspaceBaseDatabase(workspace, out committed, out committedHash);
        try
        {
            named = RecordPaths(ReadLocalWorkspaceDatabase(workspace));
        }
        catch (Exception)
        {
            // Without readable working records a record may name the file, so it is listed.
        }
        foreach (KeyValuePair<string, ListedOldCopy> pair in view.OldCopies.Where(pair => pair.Value.File != null))
            if (named != null && IsCopyToRemove(view, pair.Key, pair.Value, named))
                view.CopiesLeftOut++;
            else
                rows.Add(ListedEntry(pair.Value.File, pair.Key, pair.Key));
        foreach (KeyValuePair<string, DirectoryScanEntry> pair in view.LeftoverFiles)
            if (named != null && IsRedundantCopy(view.Leftovers[pair.Key], view.Root, named, view.Records, committed))
                view.CopiesLeftOut++;
            else
                rows.Add(ListedEntry(pair.Value, pair.Key, pair.Key));
    }

    // The rule of RetireOldCopy: a name that a record or a waiting local file has stays, and so does a file that is not
    // the old copy, or whose Document is not at its new name. One that cannot be read now is tried again by Commit.
    private static bool IsCopyToRemove(ShareListing view, string relative, ListedOldCopy copy, HashSet<string> named)
    {
        if (named.Contains(relative) || view.Records.ContainsKey(relative))
            return false;
        string place = PlaceOnShare(copy.Entry);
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

    // Archive recovery: the recorded path names the file of a waiting move, which is still at its old name, so nothing
    // is searched for in the Archive. One existence check, only for such a path with no file at it.
    private bool WaitsAtOldName(ShareListing view, string recordedPath)
    {
        Dictionary<string, object> entry =
            view == null || view.ByName.Count == 0 ? null : WaitingMoveAt(view.SystemId, view.Records, recordedPath);
        string path = entry == null ? null : RecordedPathUnder(view.Root, MapField(entry, "shareSource"));
        return path != null && File.Exists(path);
    }

    // Archive recovery puts no file at a name the ledger holds. A file left for review has its own name still and is
    // found there as before.
    private static void RefuseHeldName(ShareListing view, string destination)
    {
        if (view != null && view.NameHeld(destination) && (view.Keeps(destination) || !File.Exists(destination)))
            throw new InvalidDataException(
                "A file move that is not finished has this file's name in the active document-type folder. Commit first,"
                    + " then run a Full Rescan again."
            );
    }
}
