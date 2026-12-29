using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// The move ledger (local-first PR 8a). Moving a committed Document from P to Q changes only the local evidence map:
// the entry is rekeyed to Q, P stays in shareSource (and in aliases) until a Commit applies the move, and nothing on
// the system folder changes. Read routes see the logical state: Q reads the verified local copy, or the system-folder
// file still at P. Commit applies the moves (PortableShareMovesCommit.cs, PortableShareMovesStage.cs and
// PortableShareMovesRetire.cs). New moves are queued by the Archive route (PortableShareMovesArchive.cs), the relabel
// route (PortableShareMovesRelabel.cs), the organize and normalize routes (PortableShareMovesOrganize.cs), the Rework
// route (PortableShareMovesRework.cs) and Try Again on a move left for review, in a Full Rescan run as well
// (PortableShareMovesRun.cs). A Full Rescan first cancels the moves that the records do not follow
// (PortableSyncRun.cs); its listings show the others as done (PortableShareMovesListing.cs).
internal sealed partial class PortableStorage
{
    private static readonly string[] ShareMoveActions =
    {
        "archive",
        "relabel",
        "organize",
        "rename",
        "restore-saar",
        "rework",
    };
    private static readonly string[] ShareMoveFields =
    {
        "shareSource",
        "shareMoveId",
        "shareMoveAction",
        "shareMoveRequestedUtc",
        "shareMoveBucket",
        "shareMoveSha256",
        "shareMoveRecordsNamedSource",
        "shareMoveReservedFrom",
        ShareMoveUnrecordedField,
        ShareMoveLengthField,
        ShareMoveTicksField,
        ShareMoveHeldField,
    };

    private static string MapField(Dictionary<string, object> item, string key)
    {
        object value;
        return item.TryGetValue(key, out value) && value != null
            ? Convert.ToString(value, CultureInfo.InvariantCulture)
            : null;
    }

    private static bool MapFlag(Dictionary<string, object> item, string key)
    {
        object value;
        return item.TryGetValue(key, out value)
            && value != null
            && Convert.ToBoolean(value, CultureInfo.InvariantCulture);
    }

    private static bool SamePath(string left, string right)
    {
        return String.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    // A move-only entry stands for a committed Document this computer has no local copy of. Its localPath is a
    // sentinel under '<Org> Complete/.moves/' that is never a file, so it is left out of every localPath lookup.
    private static bool IsMoveOnlyEntry(Dictionary<string, object> item)
    {
        return MapFlag(item, "shareMoveOnly");
    }

    private static bool HasPendingShareMove(Dictionary<string, object> item)
    {
        return !String.IsNullOrEmpty(MapField(item, "shareSource"));
    }

    private static bool HasShareLedgerFields(Dictionary<string, object> item)
    {
        return HasPendingShareMove(item)
            || !String.IsNullOrEmpty(MapField(item, "retireSource"))
            || item.ContainsKey("shareMoveReview")
            || item.ContainsKey("oldCopies");
    }

    // Version 2 while any ledger field is present, so an older launcher refuses the map instead of publishing records
    // that name Q without moving the file; version 3 while a rework waits or is left for review, which a launcher from
    // before PR 9b does not know; version 4 while a move has a hold (PortableSyncRun.cs), which one from before PR 9d
    // would cancel; version 1 otherwise.
    private static int LocalEvidenceMapVersion(Dictionary<string, Dictionary<string, object>> records)
    {
        if (records.Values.Any(item => item.ContainsKey(ShareMoveHeldField)))
            return 4;
        if (records.Values.Any(IsRework))
            return 3;
        return records.Values.Any(HasShareLedgerFields) ? 2 : 1;
    }

    private static bool IsRework(Dictionary<string, object> item)
    {
        return MapField(item, "shareMoveAction") == "rework"
            || (
                item.ContainsKey("shareMoveReview")
                && MapField(ObjectDictionary(item["shareMoveReview"]), "action") == "rework"
            );
    }

    private static void CountShareMoves(
        IEnumerable<Dictionary<string, object>> items,
        out int pending,
        out int review,
        out int retire
    )
    {
        pending = review = retire = 0;
        foreach (Dictionary<string, object> item in items)
        {
            if (HasPendingShareMove(item))
                pending++;
            // The entry's own old copy or review, and each one parked in oldCopies (PortableShareMovesRecords.cs).
            foreach (Dictionary<string, object> holder in OldCopyHolders(item))
            {
                if (holder.ContainsKey("shareMoveReview"))
                    review++;
                if (!String.IsNullOrEmpty(MapField(holder, "retireSource")))
                    retire++;
            }
        }
    }

    private static LocalWorkspaceState WithShareMoveCounts(
        LocalWorkspaceState state,
        IEnumerable<Dictionary<string, object>> items
    )
    {
        int pending,
            review,
            retire;
        CountShareMoves(items, out pending, out review, out retire);
        state.PendingMoveCount = pending;
        state.MoveReviewCount = review;
        state.RetirePendingCount = retire;
        return state;
    }

    // A count from the protected status record: -1 (not known) when absent, unreadable or out of range. A record
    // without the count can come from an older release saving records next to a version-2 map, so absent is never 0.
    private static int StateCount(Dictionary<string, object> value, string key)
    {
        if (!value.ContainsKey(key))
            return -1;
        try
        {
            int count = Convert.ToInt32(value[key], CultureInfo.InvariantCulture);
            return count < -1 || count > 100000 ? -1 : count;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static bool HasAlias(Dictionary<string, object> item, string relative)
    {
        return item.ContainsKey("aliases")
            && ObjectArray(item["aliases"])
                .Any(value => SamePath(Convert.ToString(value, CultureInfo.InvariantCulture), relative));
    }

    // The entry whose move waits for Commit and that a request for relative means (WaitingMoveAt). Null while the local
    // copy has a new file with that name (HasNewLocalFile): that file was asked for, such as the corrected copy of a file
    // that was marked REWORK.
    private Dictionary<string, object> FindShareMoveEntry(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string relative
    )
    {
        Dictionary<string, object> entry = WaitingMoveAt(systemId, records, relative);
        return entry != null && HasNewLocalFile(systemId, records, relative) ? null : entry;
    }

    // The entry whose move waits for Commit and that relative names: its key Q, its shareSource P or an alias that no
    // other file has by now (IsNameOfAnotherFile). The local copy may have a new file with that name as well.
    private Dictionary<string, object> WaitingMoveAt(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string relative
    )
    {
        string wanted = (relative ?? "").Replace('\\', '/');
        Dictionary<string, object> entry;
        // An entry keyed at relative owns that name: another entry's old name never shadows it.
        if (records.TryGetValue(wanted, out entry))
            return HasPendingShareMove(entry) ? entry : null;
        return records.Values.FirstOrDefault(item => SamePath(MapField(item, "shareSource"), wanted))
            ?? records.Values.FirstOrDefault(item =>
                HasPendingShareMove(item) && HasAlias(item, wanted) && !IsNameOfAnotherFile(systemId, item, wanted)
            );
    }

    // Every move route calls this first. It uses the local evidence map (for an alias also the records and the file with
    // that name, and for any name a waiting move has the local copy's new files), never ResolveEvidencePath, so a moved
    // file cannot take the local-intake branch for its '<Org> Complete' copy.
    private Dictionary<string, object> TryLedgerEntry(string systemId, string relative)
    {
        return FindShareMoveEntry(systemId, ReadLocalEvidenceMap(systemId), relative);
    }

    // The one helper for every ledger change: queue, idempotent hit, chain (rekey) and cancel (move back to P). Local
    // only: it reads and writes the local evidence map and never opens the system folder, except to look for the file
    // at the new name of a waiting move of a file no record names before that move is chained or cancelled
    // (RefuseChangeOfMoveInPlace), for another file at an alias it is asked for by (IsNameOfAnotherFile), and to compare
    // the file with a local one that waits under its name (RefuseMoveOfWaitingLocalZip). Returns the file's logical path
    // after the move. destination may be null only for an idempotent hit. sha256 is the expected hash H when the entry has
    // no publishedSha256. recordsNamedSource: a move that waits already keeps what it was queued with, except that false
    // says of an archive that the caller drops the file from the records (SetArchiveOfDroppedFile).
    private string QueueShareMove(
        string systemId,
        string source,
        string destination,
        string action,
        string bucket,
        string sha256,
        bool recordsNamedSource
    )
    {
        return QueueHashedShareMove(systemId, source, destination, action, bucket, sha256, recordsNamedSource, null);
    }

    // stamp: P's size and time when sha256 was read from P itself (HashShareMoveSource), else null. earlier: names that
    // the records may give the file, of the move left for review that Try Again queues. held: the token of the Full
    // Rescan run that holds the move (RunHold), else null. unrecorded: LeaveRelabelUnrecorded.
    private string QueueHashedShareMove(
        string systemId,
        string source,
        string destination,
        string action,
        string bucket,
        string sha256,
        bool recordsNamedSource,
        ShareMoveStamp stamp,
        IEnumerable<string> earlier = null,
        string held = null,
        bool unrecorded = false
    )
    {
        if (!ShareMoveActions.Contains(action ?? "", StringComparer.Ordinal))
            throw new InvalidDataException("The file move action is invalid.");
        lock (RootLock(systemId))
        {
            string workspace = LocalWorkspaceRoot(systemId);
            source = LedgerPath(workspace, source);
            if (destination != null)
                destination = LedgerPath(workspace, destination);
            var records = ReadLocalEvidenceMap(systemId);
            Dictionary<string, object> entry = WaitingMoveAt(systemId, records, source);
            if (entry != null)
            {
                string key = MapField(entry, "destination"),
                    shareSource = MapField(entry, "shareSource");
                bool sameAction = String.Equals(MapField(entry, "shareMoveAction"), action, StringComparison.Ordinal),
                    dropped = action == "archive" && !recordsNamedSource;
                if ((sameAction && !SamePath(source, key)) || destination == null || SamePath(destination, key))
                {
                    if (destination == null && !sameAction)
                        throw new InvalidDataException("The file move has no destination.");
                    if (dropped && sameAction && MapFlag(entry, "shareMoveRecordsNamedSource"))
                    {
                        entry["shareMoveRecordsNamedSource"] = false;
                        WriteLocalEvidenceMap(systemId, records);
                    }
                    return key;
                }
                if (action == "rework")
                    SetReworkAction(entry);
                if (dropped)
                    SetArchiveOfDroppedFile(entry);
                RefuseMoveOfStoppedCommit(workspace, entry);
                RefuseChangeOfMoveInPlace(systemId, entry);
                records.Remove(key);
                if (SamePath(destination, shareSource))
                {
                    DropLinesOfCancelledMove(workspace, MapField(entry, "shareMoveId"));
                    foreach (string field in ShareMoveFields)
                        entry.Remove(field);
                    // A cancelled move-only entry goes, unless it still tracks an old copy.
                    if (!IsMoveOnlyEntry(entry) || HasShareLedgerFields(entry))
                    {
                        SetAliases(entry, Aliases(entry).Where(alias => !SamePath(alias, shareSource)));
                        entry["destination"] = shareSource;
                        RequireFreeLedgerKey(records, shareSource);
                        records[shareSource] = entry;
                    }
                    WriteLocalEvidenceMap(systemId, records);
                    return shareSource;
                }
                RequireNewDocumentPathFits(systemId, destination, CommitMoveNameLength);
                RequireFreeLedgerKey(records, destination);
                SetAliases(entry, Aliases(entry).Concat(new[] { key }).Where(alias => !SamePath(alias, destination)));
                // Apply named the file for the name it had (LeaveRelabelUnrecorded). An organize or a rename, which Commit
                // makes with no record, keeps that; a relabel to another name or any other move does not.
                if (action != "organize" && action != "rename")
                    entry.Remove(ShareMoveUnrecordedField);
                SetShareMoveAction(entry, action, bucket);
                entry["destination"] = destination;
                records[destination] = entry;
                WriteLocalEvidenceMap(systemId, records);
                return destination;
            }
            if (destination == null || SamePath(source, destination))
                throw new InvalidDataException("The file move has no destination.");
            RequireNewDocumentPathFits(systemId, destination, CommitMoveNameLength);
            string moveId = Guid.NewGuid().ToString("D");
            Dictionary<string, object> committed;
            if (records.TryGetValue(source, out committed))
            {
                if (Convert.ToBoolean(committed["pending"], CultureInfo.InvariantCulture))
                    throw new InvalidDataException("A file waiting in the local copy moves locally, not at Commit.");
                records.Remove(source);
            }
            else
            {
                string organization = source.Split('/')[1];
                committed = new Dictionary<string, object>
                {
                    { "destination", source },
                    {
                        "localPath",
                        "Organizations/"
                            + organization
                            + "/"
                            + SafePart(organization, 80)
                            + " Complete/.moves/"
                            + moveId
                    },
                    { "pending", false },
                    { "shareMoveOnly", true },
                };
                LedgerPath(workspace, Convert.ToString(committed["localPath"], CultureInfo.InvariantCulture));
            }
            string expected = MapField(committed, "publishedSha256");
            if (!IsSha256(expected))
                expected = sha256;
            if (!IsSha256(expected))
                throw new InvalidDataException("A file move needs the file's expected SHA-256.");
            RefuseMoveOfWaitingLocalZip(systemId, records, source, expected);
            RequireFreeLedgerKey(records, destination);
            if (IsMoveOnlyEntry(committed))
                committed["sha256"] = expected.ToLowerInvariant();
            committed["shareSource"] = source;
            committed["shareMoveId"] = moveId;
            committed["shareMoveSha256"] = expected.ToLowerInvariant();
            committed["shareMoveRecordsNamedSource"] = recordsNamedSource;
            if (held != null)
                committed[ShareMoveHeldField] = held;
            if (unrecorded)
                committed[ShareMoveUnrecordedField] = true;
            SetShareMoveStamp(committed, stamp, expected);
            SetShareMoveAction(committed, action, bucket);
            SetAliases(
                committed,
                Aliases(committed)
                    .Concat(earlier ?? new string[0])
                    .Concat(new[] { source })
                    .Where(alias => !SamePath(alias, destination))
            );
            committed["destination"] = destination;
            records[destination] = committed;
            WriteLocalEvidenceMap(systemId, records);
            return destination;
        }
    }

    private static void SetShareMoveAction(Dictionary<string, object> entry, string action, string bucket)
    {
        // An organize or rename chained onto a waiting relabel or restore-saar keeps that action: the file still changes
        // organization or leaves the archive, Commit makes a relabel's organization folders, and the audit names it.
        // One chained onto a rework keeps that action: the file was dropped from the records on purpose.
        string waiting = MapField(entry, "shareMoveAction");
        if (
            (action == "organize" || action == "rename")
            && (waiting == "relabel" || waiting == "restore-saar" || waiting == "rework")
        )
            action = waiting;
        entry["shareMoveAction"] = action;
        entry["shareMoveRequestedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        if (action == "archive" && !String.IsNullOrWhiteSpace(bucket))
            entry["shareMoveBucket"] = bucket;
        else
            entry.Remove("shareMoveBucket");
    }

    private static IEnumerable<string> Aliases(Dictionary<string, object> entry)
    {
        return entry.ContainsKey("aliases")
            ? ObjectArray(entry["aliases"]).Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))
            : new string[0];
    }

    private static void SetAliases(Dictionary<string, object> entry, IEnumerable<string> aliases)
    {
        object[] values = aliases
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(alias => alias, StringComparer.OrdinalIgnoreCase)
            .Cast<object>()
            .ToArray();
        if (values.Length == 0)
            entry.Remove("aliases");
        else
            entry["aliases"] = values;
    }

    private static void RequireFreeLedgerKey(Dictionary<string, Dictionary<string, object>> records, string key)
    {
        if (records.ContainsKey(key) || IsLedgerOccupied(records, key))
            throw new InvalidDataException("Another file already has the name this move needs.");
    }

    // True when the ledger holds this name: the key of an entry with ledger fields (a waiting move's Q, a review entry),
    // a waiting move's source P, or an old copy not yet removed.
    private static bool IsLedgerOccupied(Dictionary<string, Dictionary<string, object>> records, string relative)
    {
        return records.Values.Any(item =>
            (HasShareLedgerFields(item) && SamePath(MapField(item, "destination"), relative))
            || (HasPendingShareMove(item) && SamePath(MapField(item, "shareSource"), relative))
            || OldCopySources(item).Any(source => SamePath(source, relative))
        );
    }

    // The waiting-move and review counts from the map itself, for a status record that does not know them (an older
    // release wrote it). They stay as they are when the map cannot be read.
    private void ResolveShareMoveCounts(string systemId, ref int pending, ref int review)
    {
        int waiting,
            reviews,
            retire;
        try
        {
            CountShareMoves(ReadLocalEvidenceMap(systemId).Values, out waiting, out reviews, out retire);
        }
        catch (Exception)
        {
            return;
        }
        pending = waiting;
        review = reviews;
    }
}
