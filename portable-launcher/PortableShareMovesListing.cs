using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// What a Full Rescan listing of the system folder says while file moves wait for Commit (local-first PR 9c). A waiting
// move P to Q means the Document is at Q: the local evidence map, the read route and the working records say so
// already, and the system folder shows P until Commit. The scan (ScanWithJournal) and the locations list
// (ListEvidenceLocations) say here what they would say of the folder itself after a Commit that applies every waiting
// move:
// - the file of a waiting move has one row, with the name Q; the file that is read is the one at P, or the copy at Q
//   that a stopped Commit made. It has no row when the listing does not go to Q: an archive, or the folder of another
//   organization in a listing of one organization. One that comes from a folder the listing does not go to is added;
// - another file at Q is a rejected row of the scan with no path, so nothing done to that row can reach the Document of
//   the waiting move, and no two rows have the same path. The locations list leaves it out;
// - an old copy that Commit still has to remove has no row, and neither has the copy that a stopped Commit made for a
//   move that was changed since, which the next Commit removes.
// Archive Preflight in a Full Rescan leaves all those files alone, and Archive recovery those that Commit moves or
// removes; neither gives another file a name they hold. The local evidence map, the journal of a stopped Commit and, for
// a copy to remove, the records in the local copy decide; what is asked of the system folder is said at HeldFiles.
// Nothing is written. A session without Full Access lists the system folder as it is, as it reads it.
internal sealed partial class PortableStorage
{
    private const string ShareNameTakenRejection =
        "Another file has this name on the system folder. The waiting move to this name will be left for review at Commit.";

    private sealed class ListedMove
    {
        public Dictionary<string, object> Entry;
        public string Source;
        public string Name;

        // The listing goes to the folder of Name.
        public bool Listed;
        public DirectoryScanEntry AtSource;
        public DirectoryScanEntry AtName;
    }

    // entry: whose old copy it is. holder: that entry or one of its parked old copies.
    private sealed class ListedOldCopy
    {
        public Dictionary<string, object> Entry;
        public Dictionary<string, object> Holder;
        public DirectoryScanEntry File;
    }

    private sealed class ShareListing
    {
        public PortableStorage Storage;
        public string SystemId;
        public string Root;
        public string Organization;
        public bool Locations;
        public Dictionary<string, Dictionary<string, object>> Records;

        // The moves in the journal of a Commit of this computer that stopped.
        public List<Dictionary<string, object>> Journal;
        public readonly Dictionary<string, ListedMove> BySource = ByPath<ListedMove>();
        public readonly Dictionary<string, ListedMove> ByName = ByPath<ListedMove>();
        public readonly Dictionary<string, ListedOldCopy> OldCopies = ByPath<ListedOldCopy>();

        // Copies that a stopped Commit made for a move that was cancelled or got another name since; then those of them
        // that the walk met.
        public readonly Dictionary<string, Dictionary<string, object>> Leftovers = ByPath<Dictionary<string, object>>();
        public readonly Dictionary<string, DirectoryScanEntry> LeftoverFiles = ByPath<DirectoryScanEntry>();

        // Where the Documents of the old copies can be now; the file there once the walk has met it, else null.
        public readonly Dictionary<string, DirectoryScanEntry> Kept = ByPath<DirectoryScanEntry>();

        // The walk is over and the files it held were given (HeldFiles).
        public bool Finished;
        public int Missing;
        public int NamesTaken;
        public int CopiesLeftOut;

        // For the copies to remove, read at the first of them (ReadCopyRecords): the working records, with those at an
        // earlier name of a waiting move at its new one (PointRecordsAtMove), null when they cannot be read, and the
        // records of the last Commit.
        public bool RecordsRead;
        public Dictionary<string, object> Working;
        public Dictionary<string, object> Committed;

        public bool HoldsNothing
        {
            get { return Finished || (ByName.Count == 0 && OldCopies.Count == 0 && Leftovers.Count == 0); }
        }

        private static Dictionary<string, T> ByPath<T>()
        {
            return new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        }

        public string RelativeOf(string path)
        {
            return Relative(Root, path).Replace(Path.DirectorySeparatorChar, '/');
        }

        // For the walk: true when the row of this file is decided after the walk (HeldFiles).
        public bool Holds(DirectoryScanEntry file)
        {
            if (HoldsNothing)
                return false;
            string relative = RelativeOf(file.Path);
            if (Kept.ContainsKey(relative))
                Kept[relative] = file;
            ListedMove move;
            ListedOldCopy copy;
            if (BySource.TryGetValue(relative, out move))
                move.AtSource = file;
            else if (ByName.TryGetValue(relative, out move))
                move.AtName = file;
            else if (OldCopies.TryGetValue(relative, out copy))
                copy.File = file;
            else if (Leftovers.ContainsKey(relative))
                LeftoverFiles[relative] = file;
            else
                return false;
            return true;
        }

        public DirectoryScanEntry[] HeldFiles(Dictionary<string, Dictionary<string, object>> published)
        {
            return Storage.HeldFiles(this, published);
        }

        // For Archive Preflight, which leaves such a file alone, and the names Archive recovery gives.
        public bool Keeps(string path)
        {
            string relative = RelativeOf(path);
            return HoldsWaiting(relative) || OldCopies.ContainsKey(relative) || Leftovers.ContainsKey(relative);
        }

        // The old or the new name of a waiting move.
        public bool HoldsWaiting(string relative)
        {
            return BySource.ContainsKey(relative) || ByName.ContainsKey(relative);
        }

        // For the names Archive Preflight gives: one that the ledger holds is taken, whether or not a file has it.
        public bool NameHeld(string path)
        {
            return IsLedgerOccupied(Records, RelativeOf(path));
        }
    }

    // Null when the ledger holds nothing and no stopped Commit left a copy, so every listing is then what it always
    // was, and without Full Access. Local reads only.
    private ShareListing ShareListingView(string systemId, string organization, bool locations)
    {
        if (!HoldsAnyLeaseLocally(systemId))
            return null;
        var view = new ShareListing
        {
            Storage = this,
            SystemId = systemId,
            Root = Root(systemId),
            Organization = organization,
            Locations = locations,
            Records = ReadLocalEvidenceMap(systemId),
            Journal = MovesOfStoppedCommit(LocalWorkspaceRoot(systemId)),
        };
        TakeBackMovesForListing(systemId, view.Journal, view.Records);
        var waiting = new HashSet<string>();
        foreach (Dictionary<string, object> entry in view.Records.Values)
        {
            if (HasPendingShareMove(entry))
            {
                var move = new ListedMove
                {
                    Entry = entry,
                    Source = MapField(entry, "shareSource"),
                    Name = MapField(entry, "destination"),
                };
                move.Listed = IsListedName(view, move.Name);
                view.BySource[move.Source] = move;
                view.ByName[move.Name] = move;
                waiting.Add(ShareMoveMarker(MapField(entry, "shareMoveId"), move.Name));
            }
            foreach (Dictionary<string, object> holder in OldCopyHolders(entry))
            {
                string oldCopy = MapField(holder, "retireSource");
                if (String.IsNullOrEmpty(oldCopy))
                    continue;
                view.OldCopies[oldCopy] = new ListedOldCopy { Entry = entry, Holder = holder };
                foreach (string place in PlacesOnShare(entry))
                    view.Kept[place] = null;
            }
        }
        foreach (Dictionary<string, object> move in view.Journal)
            if (
                !MapFlag(move, "committed")
                && !waiting.Contains(ShareMoveMarker(MapField(move, "moveId"), MapField(move, "destination")))
            )
                view.Leftovers[MapField(move, "destination")] = move;
        return view.HoldsNothing && !view.Records.Values.Any(HasShareLedgerFields) ? null : view;
    }

    // Where the file of an entry can be on the system folder now: at the old name of its waiting move, or at the new one
    // when a stopped Commit or another operator put it there; at its one name when no move waits.
    private static string[] PlacesOnShare(Dictionary<string, object> entry)
    {
        return new[] { MapField(entry, "shareSource"), MapField(entry, "destination") }
            .Where(place => place != null)
            .ToArray();
    }

    // True when the listing goes to the folder of relative: the folder rules of the two walks (ScanWithJournal in a
    // Full Rescan, CollectEvidenceLocations), and the organization when only one is listed.
    private static bool IsListedName(ShareListing view, string relative)
    {
        if (!PathInOrganizationScope(relative, view.Organization))
            return false;
        string[] parts = relative.Split('/');
        // A listing of one organization starts in that organization's folder.
        for (int index = view.Organization == null ? 0 : 2; index < parts.Length - 1; index++)
        {
            string name = parts[index];
            if (
                view.Locations
                    ? IsCompleteStorageDirectory(name) || IsManagedStorageDirectory(name)
                    : IsReworkStorageDirectory(name)
                        || IsPermanentSaarArchiveDirectory(name)
                        || (
                            IsManagedStorageDirectory(name)
                            && !IsIncomingStorageDirectory(name)
                            && !IsArtifactStorageDirectory(name)
                        )
            )
                return false;
        }
        return true;
    }

    // A folder's entries without the files whose rows are decided after the walk.
    private static DirectoryScanEntry[] EntriesToList(string root, string directory, ShareListing view)
    {
        DirectoryScanEntry[] entries = EnumerateDirectoryEntries(root, directory);
        return view == null || view.HoldsNothing
            ? entries
            : entries.Where(entry => entry.IsDirectory || !view.Holds(entry)).ToArray();
    }

    // The files the walk held, as entries that say what the listing calls them. published: the receipts the scan
    // compares with, else null. The system folder is asked for the size and time of a file in a folder that the listing
    // does not go to: P of a move, or the Document of an old copy. These are read, each only when it is there:
    // - a file at Q that has not the size and time of the one at P: a stopped Commit's copy is told apart by its bytes,
    //   as Commit does. The scan reads every file it lists as well; the locations list asks only when P is gone;
    // - an old copy, and the file that replaced it, when their sizes or times differ;
    // - a copy that a stopped Commit left, its source, and the receipts (IsRedundantCopy);
    // - the receipts of the organization a file comes from, in a scan of another one.
    private DirectoryScanEntry[] HeldFiles(ShareListing view, Dictionary<string, Dictionary<string, object>> published)
    {
        var rows = new List<DirectoryScanEntry>();
        HashSet<string> done = CommittedMoveMarkers(view.Journal);
        foreach (ListedMove move in view.ByName.Values.Where(item => item.Listed))
        {
            // The walk has been in the folder of a listed name, so a file it did not meet there is gone. After a stopped
            // Commit the next one may still put it back from the local copy; until then there is no file to list.
            DirectoryScanEntry source =
                move.AtSource ?? (IsListedName(view, move.Source) ? null : ShareEntry(view.Root, move.Source));
            if (move.AtName != null && !(view.Locations && source != null))
            {
                // With its old file gone, a move that a stopped Commit did is finished with the file that has the name
                // by now (IsDoneWithAnotherFile), so that one is listed as any other file.
                if (HoldsFileOfMove(view, move, source) || (source == null && IsMoveIn(done, move.Entry)))
                {
                    bool receipt =
                        published != null
                        && PublishedEvidenceMatches(
                            published,
                            move.Name,
                            move.AtName.Size,
                            move.AtName.LastModifiedUnixMs
                        );
                    if (!receipt)
                        AddSourceReceipt(view, move, published);
                    rows.Add(ListedEntry(move.AtName, move.Name, receipt ? move.Name : move.Source));
                    continue;
                }
                view.NamesTaken++;
                if (!view.Locations)
                    rows.Add(ListedEntry(move.AtName, move.Name, null));
            }
            if (source == null)
            {
                view.Missing++;
                continue;
            }
            AddSourceReceipt(view, move, published);
            rows.Add(ListedEntry(source, move.Name, move.Source));
        }
        if (view.OldCopies.Values.Any(copy => copy.File != null) || view.LeftoverFiles.Count > 0)
            AddCopiesThatStay(view, rows);
        view.Finished = true;
        return rows.ToArray();
    }

    // receipt: the name whose publication receipt describes the file; null for another file that has the name of a
    // waiting move (IsNameTakenRow).
    private static DirectoryScanEntry ListedEntry(DirectoryScanEntry file, string name, string receipt)
    {
        return new DirectoryScanEntry
        {
            Path = file.Path,
            HasAttributes = file.HasAttributes,
            HasMetadata = file.HasMetadata,
            Size = file.Size,
            LastModifiedUnixMs = file.LastModifiedUnixMs,
            ListedAs = name,
            ReceiptOf = receipt,
        };
    }

    private static bool IsNameTakenRow(DirectoryScanEntry file)
    {
        return file.ListedAs != null && file.ReceiptOf == null;
    }

    // It has the name and no path: the path means the Document whose move waits, to every action and read.
    private static Dictionary<string, object> NameTakenRow(DirectoryScanEntry file)
    {
        return new Dictionary<string, object>
        {
            { "name", CleanLine(Path.GetFileName(file.ListedAs), 500) },
            { "path", "" },
            { "size", file.Size },
            { "lastModifiedUnixMs", file.LastModifiedUnixMs },
            { "accepted", false },
            { "error", ShareNameTakenRejection },
            { "unchanged", false },
        };
    }

    // The counts a scan adds to its diagnostics, only when moves or copies waited.
    private static void AddListingCounts(ShareListing view, Dictionary<string, object> diagnostics)
    {
        if (view == null || view.ByName.Count + view.CopiesLeftOut == 0)
            return;
        diagnostics["waitingMoves"] = view.ByName.Count;
        diagnostics["waitingMovesMissing"] = view.Missing;
        diagnostics["waitingMoveNamesTaken"] = view.NamesTaken;
        diagnostics["oldCopiesLeftOut"] = view.CopiesLeftOut;
    }

    // One size-and-time read. Null when the file is not there or its path is too long to open; one whose size cannot be
    // read is given without it, and is listed with the reason.
    private static DirectoryScanEntry ShareEntry(string root, string relative)
    {
        string path = RecordedPathUnder(root, relative);
        if (path == null)
            return null;
        var info = new FileInfo(path);
        if (info.Exists)
            return new DirectoryScanEntry
            {
                Path = path,
                HasMetadata = true,
                Size = info.Length,
                LastModifiedUnixMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
            };
        try
        {
            if (!ShareFileExists(root, path))
                return null;
        }
        catch (IOException) { }
        return new DirectoryScanEntry { Path = path };
    }

    private static bool SameSizeAndTime(DirectoryScanEntry left, DirectoryScanEntry right)
    {
        return left != null
            && right != null
            && left.HasMetadata
            && right.HasMetadata
            && left.Size == right.Size
            && left.LastModifiedUnixMs == right.LastModifiedUnixMs;
    }

    // True when the file at Q is the one the move puts there: the copy a stopped Commit made, which keeps the size and
    // time of P, the same move by another operator, or a duplicate. Else Commit's rule (ClassifyShareMove): the bytes
    // that the journal lists or that the move expects. A file that cannot be read now is another one, as at Commit.
    private static bool HoldsFileOfMove(ShareListing view, ListedMove move, DirectoryScanEntry source)
    {
        if (SameSizeAndTime(source, move.AtName))
            return true;
        try
        {
            string hash = ShareHash(move.AtName.Path);
            return view.Journal.Any(copy =>
                    MapField(copy, "moveId") == MapField(move.Entry, "shareMoveId")
                    && SamePath(MapField(copy, "destination"), move.Name)
                    && SamePath(MapField(copy, "sha256"), hash)
                ) || MatchesExpected(move.AtName.Path, hash, MapField(move.Entry, "shareMoveSha256"));
        }
        catch (InvalidDataException)
        {
            // Larger than any Document may be.
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The receipt at the old name of a file that comes from another organization than the one that is listed.
    private void AddSourceReceipt(
        ShareListing view,
        ListedMove move,
        Dictionary<string, Dictionary<string, object>> published
    )
    {
        Dictionary<string, object> receipt;
        if (
            published != null
            && !PathInOrganizationScope(move.Source, view.Organization)
            && LoadPublishedEvidence(view.Root, PublicationOrganization(move.Source), new List<string>())
                .TryGetValue(move.Source, out receipt)
        )
            published[move.Source] = receipt;
    }
}
