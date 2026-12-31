using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The other half of the Full Rescan listings while file moves wait (PortableShareMovesListing.cs): which copies the
// next Commit removes and are therefore not listed, and what Archive recovery asks of the move ledger. Commit uses the
// rule for the records at an earlier name of a waiting move as well (PointRecordsAtMove).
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
            Dictionary<string, object> working = ReadLocalWorkspaceDatabase(workspace);
            HashSet<string> named = RecordPaths(working);
            foreach (ListedMove move in view.ByName.Values)
                PointRecordsAtMove(
                    view.Records,
                    view.Committed,
                    working,
                    move.Entry,
                    named,
                    new Dictionary<string, string>()
                );
            view.Working = working;
        }
        catch (Exception)
        {
            // Working stays null.
        }
    }

    // Before Commit removes any copy: this Document's own records at an earlier name of its waiting move (entry), or at
    // the archive name it gave up, are pointed at its new name, but not those of another Document that has the name by
    // now (RecordsHeldAt), and none while a record names the file at its old or its new name. The earlier names of a
    // restored file have their own rule (SettleRestoredNames). named: the paths in the records (database). True when a
    // record was pointed at the new name.
    private static bool PointRecordsAtMove(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> committed,
        Dictionary<string, object> database,
        Dictionary<string, object> entry,
        HashSet<string> named,
        Dictionary<string, string> renamed
    )
    {
        // A restore is done only for a record at its own new name: one at another name can be of a review still open.
        if (MapField(entry, "shareMoveAction") == "restore")
            return false;
        string source = MapField(entry, "shareSource"),
            destination = MapField(entry, "destination"),
            reserved = MapField(entry, "shareMoveReservedFrom");
        HashSet<string> identity = ShareMoveIdentity(entry, committed, source);
        if (named.Contains(source) || NamesOwnFile(database, destination, identity))
            return false;
        bool pointed = false;
        foreach (
            string name in Aliases(entry)
                .Concat(new[] { reserved })
                .Where(name => name != null && named.Contains(name))
                .Except(RestoredNames(entry), StringComparer.OrdinalIgnoreCase)
                .ToArray()
        )
            pointed |= RetargetRecordPaths(
                database,
                name,
                destination,
                renamed,
                identity,
                RecordsHeldAt(records, committed, name, SamePath(name, reserved))
            );
        return pointed;
    }

    // The rule of RetireOldCopy: a name that a record or a waiting local file has stays, and so does a file that is not
    // the old copy, or whose Document is not where its entry says. When a move of the Document waits, it is looked for
    // at the old name, and at the new one when Commit does the move (StaysAtOldName). One that cannot be read now is
    // tried again by Commit.
    private bool IsCopyToRemove(
        ShareListing view,
        string relative,
        ListedOldCopy copy,
        Dictionary<string, object> working
    )
    {
        if (view.Records.ContainsKey(relative))
            return false;
        string[] places = PlacesOnShare(copy.Entry),
            followed = new string[0];
        if (ArtifactsAt(working, relative).Any())
        {
            followed = places.Where(place => RecordsFollowMove(view, relative, place, working)).ToArray();
            if (followed.Length == 0)
                return false;
        }
        if (HasPendingShareMove(copy.Entry) && StaysAtOldName(view, copy.Entry, followed, working))
            places = new[] { MapField(copy.Entry, "shareSource") };
        return places.Any(place => IsOldCopyOf(view, copy, place));
    }

    // The records check of Commit (IsMoveOfRecords): true when it cancels the waiting move, leaves it waiting or leaves
    // it for review because of what the records name, so its Document stays at the old name. followed: names that a
    // record at the old copy's name gets first. A record at the old name follows a move that a stopped Commit did.
    private static bool StaysAtOldName(
        ShareListing view,
        Dictionary<string, object> entry,
        string[] followed,
        Dictionary<string, object> working
    )
    {
        Func<string, bool> named = field =>
            ArtifactsAt(working, MapField(entry, field)).Any()
            || followed.Contains(MapField(entry, field), StringComparer.OrdinalIgnoreCase);
        bool source = named("shareSource"),
            done = source && IsMoveIn(CommittedMoveMarkers(view.Journal), entry);
        string reason;
        return RuleOfRecords(entry, source && !done, done || named("destination"), () => true, out reason)
            != RecordsRule.Apply;
    }

    // True when copy is the old copy of the Document, and the Document is at place.
    private static bool IsOldCopyOf(ShareListing view, ListedOldCopy copy, string place)
    {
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

    // Archive recovery puts no file at the old or new name of a waiting move, or at that of an old copy. The name of a
    // Document left for review is refused by the queue (QueueRestoreMove).
    private static void RefuseHeldName(ShareListing view, string destination)
    {
        if (view != null && view.Keeps(destination))
            throw new InvalidDataException(
                "A file move that is not finished has this file's name in the active document-type folder. Commit first,"
                    + " then run a Full Rescan again."
            );
    }
}
