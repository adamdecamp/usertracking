using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Archive recovery of a Full Rescan (RestoreActiveEvidence): the file of an active user's record is not at its place
// but in an Archive folder (local-first PR 9h). Recovery only reads the system folder. The move back, from the archived
// file P to its place Q in the document-type folder, is queued in the ledger with action "restore", and Commit does it.
//
// Q is made of the organization, the document type and the filename, so it is not always the path that the record
// gives. The page points the run's record at Q, and that is saved when the run's review is applied. Until then the
// records name:
// - Q itself, where the file is missing: the first Commit puts the file back;
// - P: the move is held with the review, and cancelled when the review ends without the record at Q;
// - neither, for a record with another path or none: the same as P. No other kind of move waits or is cancelled with
//   neither name in the records. This one is made for a record, so without one the file stays in the Archive, and there
//   is nothing to review (IsRestore, used by RuleOfRecords and by SettleMovesBeforeFullRescan).
// Every restore has the token of its run (RunHold). A relabel at Apply chains onto it and follows the same rules. What
// becomes of a file that gets another name while it waits is in PortableRestoreActiveNames.cs.
//
// The ledger holds one entry for a Document. When this computer knows the Document at its missing place, or as a file
// whose old copy P is all that is left, that entry is taken to P first (TakeEntryToArchive).
internal sealed partial class PortableStorage
{
    // One request of Archive recovery.
    private sealed class ActiveRestores
    {
        public string SystemId;
        public string Root;

        // The ledger at the start of the request; null when it held nothing.
        public ShareListing View;

        // The new files that wait in the local copy do not change during the request.
        public Dictionary<string, Dictionary<string, object>> Records;

        // The archived files that this run restores already, with the place each one gets.
        public readonly Dictionary<string, string> Queued = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase
        );

        // What was read of an archived file, once in the request.
        public readonly Dictionary<string, ShareMoveStamp> Stamps = new Dictionary<string, ShareMoveStamp>(
            StringComparer.OrdinalIgnoreCase
        );
        public readonly Dictionary<string, string> Hashes = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase
        );

        // This computer's working records and the paths in them, read for the first file that is queued.
        public Dictionary<string, object> Working;
        public HashSet<string> Named;
    }

    private ActiveRestores OpenActiveRestores(string systemId, string root)
    {
        var restores = new ActiveRestores
        {
            SystemId = systemId,
            Root = root,
            View = ShareListingView(systemId, null, false),
            Records = ReadLocalEvidenceMap(systemId),
        };
        string run = ReadSyncRunToken(SyncRunPath(LocalWorkspaceRoot(systemId)));
        foreach (Dictionary<string, object> entry in restores.Records.Values)
            if (
                run != null
                && MapField(entry, "shareMoveAction") == "restore"
                && SamePath(MapField(entry, ShareMoveHeldField), run)
            )
                restores.Queued[MapField(entry, "shareSource")] = MapField(entry, "destination");
        return restores;
    }

    // True when the file that the record names needs no recovery: it is a new file that waits in the local copy, or its
    // move waits with the file still at its old name. A restore of this run is answered again.
    private bool WaitsForCommit(ActiveRestores restores, string recordedPath)
    {
        return IsNewLocalFileAt(restores.SystemId, restores.Records, recordedPath.Replace('\\', '/'))
            || (
                WaitsAtOldName(restores.View, recordedPath)
                && !restores.Queued.ContainsKey(
                    MapField(WaitingMoveAt(restores.SystemId, restores.View.Records, recordedPath), "shareSource")
                )
            );
    }

    private bool IsNewLocalFileAt(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string relative
    )
    {
        Dictionary<string, object> entry;
        return (records.TryGetValue(relative, out entry) && MapFlag(entry, "pending"))
            || HasNewLocalFile(systemId, records, relative);
    }

    private bool IsArchivedForRecovery(ActiveRestores restores, string path)
    {
        return restores.Queued.ContainsKey(RetentionName(restores.Root, path)) || !StaysInArchive(restores.View, path);
    }

    // The hash of the archived file at path, read once in the request, with its size and time for the queue.
    private string ArchivedSha256(ActiveRestores restores, string path)
    {
        string source = RetentionName(restores.Root, path),
            sha256;
        if (restores.Hashes.TryGetValue(source, out sha256))
            return sha256;
        ShareMoveStamp stamp;
        sha256 = HashShareMoveSource(restores.SystemId, source, null, false, out stamp);
        restores.Hashes[source] = sha256;
        restores.Stamps[source] = stamp;
        return sha256;
    }

    // path: the archived file, the only one that matches the record. Nothing on the system folder changes.
    private Dictionary<string, object> QueueActiveRestore(
        ActiveRestores restores,
        string userId,
        string kind,
        string filename,
        string path,
        string destinationPath
    )
    {
        string systemId = restores.SystemId,
            source = RetentionName(restores.Root, path),
            destination = RetentionName(restores.Root, destinationPath),
            queued;
        if (!restores.Queued.TryGetValue(source, out queued))
        {
            RefuseHeldName(restores.View, destinationPath);
            RequireNewDocumentPathFits(systemId, destination, CommitMoveNameLength);
            string sha256 = ArchivedSha256(restores, path);
            if (File.Exists(destinationPath))
            {
                if (!SamePath(sha256, Sha256Bytes(File.ReadAllBytes(destinationPath))))
                    throw new InvalidDataException(
                        "The active document-type folder already contains a different file with this associated filename."
                    );
                return ActiveRecoveryResult(userId, kind, filename, source, destination, true);
            }
            QueueRestoreMove(restores, source, destination, sha256);
            restores.Queued[source] = queued = destination;
        }
        else if (!SamePath(queued, destination))
            throw new InvalidDataException(
                "The archived file is already queued to move back to " + queued + " for another record."
            );
        Dictionary<string, object> answer = ActiveRecoveryResult(userId, kind, filename, source, queued, false);
        answer["queued"] = true;
        return answer;
    }

    private void QueueRestoreMove(ActiveRestores restores, string source, string destination, string sha256)
    {
        string systemId = restores.SystemId;
        if (restores.Working == null)
        {
            Dictionary<string, object> working = ReadLocalWorkspaceDatabase(LocalWorkspaceRoot(systemId));
            restores.Named = RecordPaths(working);
            restores.Working = working;
        }
        using (HeldEvidenceMap.Open(this))
        {
            var records = ReadLocalEvidenceMap(systemId);
            foreach (string name in new[] { source, destination })
            {
                Dictionary<string, object> entry;
                RefuseMoveLeftForReview(records.TryGetValue(name, out entry) ? entry : null);
            }
            if (IsNewLocalFileAt(systemId, records, destination))
                throw new InvalidDataException(RetentionNewLocalFileRefusal);
            var identity = new HashSet<string>(new[] { sha256 }, StringComparer.OrdinalIgnoreCase);
            if (NamedByOtherDocument(restores.Working, destination, identity))
                throw new InvalidDataException("The record of another file has the name this file goes back to.");
            if (TakeEntryToArchive(restores.Root, records, source, destination, sha256))
                WriteLocalEvidenceMap(systemId, records);
            QueueHashedShareMove(
                systemId,
                source,
                destination,
                "restore",
                null,
                sha256,
                restores.Named.Contains(source),
                restores.Stamps[source],
                null,
                RunHold(systemId, true, true)
            );
        }
    }

    // The Document is at source, in the Archive. An entry that has it at destination, or that still counts source as its
    // old copy, is keyed at source, where the file is; the queue then moves that entry. An entry that is at source
    // already stays, and the one at destination, whose file is gone, goes. True when an entry changed.
    // - source can be the old copy of a Document whose own file is still at its place, when the same file has a second
    //   record. That entry stays with its file, and the restore is refused: both would track source.
    // - the entry at destination can have another hash, as when the file was replaced on the system folder and then put
    //   into the Archive. Nothing else has that name: the file is gone, and no record of another file gives it. The
    //   entry gets the hash of the archived file.
    private static bool TakeEntryToArchive(
        string root,
        Dictionary<string, Dictionary<string, object>> records,
        string source,
        string destination,
        string sha256
    )
    {
        Dictionary<string, object> entry,
            holding = records.Values.FirstOrDefault(item =>
                OldCopyHolders(item).Any(holder => IsOldCopyAt(holder, source))
            );
        if (
            holding != null
            && !SamePath(MapField(holding, "destination"), destination)
            && !HasPendingShareMove(holding)
            && HasFileAt(root, MapField(holding, "destination"))
        )
            throw new InvalidDataException(
                "This archived file is the old copy of a document that is at another place. In the Recovery Center, choose"
                    + " Dismiss for it. If it has no Dismiss button there, Commit first and look again. Then run a Full"
                    + " Rescan again."
            );
        bool atPlace = records.TryGetValue(destination, out entry);
        entry = entry ?? holding;
        if (
            entry == null
            || MapFlag(entry, "pending")
            || HasPendingShareMove(entry)
            || SamePath(MapField(entry, "destination"), source)
        )
            return false;
        if (!SamePath(MapField(entry, "publishedSha256") ?? MapField(entry, "sha256"), sha256))
        {
            if (
                !atPlace
                || HasShareLedgerFields(entry)
                || !SetHashesOfChangedFile(entry, SafeRelativePath(root, source), sha256, sha256)
            )
                return false;
            // No move waits yet; the queue sets it.
            entry.Remove("shareMoveSha256");
        }
        RefuseMoveLeftForReview(entry);
        string key = MapField(entry, "destination");
        // The archived file is the Document now, not an old copy to remove or to list.
        if (IsOldCopyAt(entry, source))
        {
            ClearRetire(entry);
            if (IsOldCopyReview(entry))
                entry.Remove("shareMoveReview");
        }
        SetOldCopies(entry, OldCopyHolders(entry).Skip(1).Where(holder => !IsOldCopyAt(holder, source)));
        // One that still tracks another old copy stays beside the entry at source.
        if (records.ContainsKey(source) && HasShareLedgerFields(entry))
            return true;
        records.Remove(key);
        if (records.ContainsKey(source) || (IsMoveOnlyEntry(entry) && !HasShareLedgerFields(entry)))
            return true;
        SetAliases(entry, Aliases(entry).Concat(new[] { key }).Where(alias => !SamePath(alias, source)));
        entry["destination"] = source;
        ForgetReceiptStamps(entry);
        records[source] = entry;
        return true;
    }

    private static bool IsOldCopyAt(Dictionary<string, object> holder, string path)
    {
        return SamePath(MapField(holder, "retireSource"), path)
            || (IsOldCopyReview(holder) && SamePath(ReviewedPath(holder, null), path));
    }

    // Moves made for a record: Commit does not do one that no record names (AppliesWithoutRecord), and Try Again keeps
    // the hash that the move had.
    private static bool NeedsRecord(string action)
    {
        return action == "relabel" || action == "restore-saar" || action == "restore";
    }

    // A restore, or a relabel chained onto one.
    private static bool IsRestore(Dictionary<string, object> entry)
    {
        string action = MapField(entry, "shareMoveAction");
        return action == "restore"
            || (action == "relabel" && entry.ContainsKey(ShareMoveRestoredField) && !AppliesWithoutRecord(entry));
    }

    // For the settle step before a Full Rescan: what the line of a cancelled move says of the records, or null when
    // they follow the move or when Commit decides it (SettleMovesBeforeFullRescan).
    private static string SettledReason(HashSet<string> named, Dictionary<string, object> entry)
    {
        string source = MapField(entry, "shareSource"),
            destination = MapField(entry, "destination");
        return named.Contains(destination) ? null
            : named.Contains(source) ? ShareMoveStillNamed + source
            : IsRestore(entry) ? ShareMoveNotNamed + destination
            : null;
    }
}
