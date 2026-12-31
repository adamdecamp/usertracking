using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// What a stopped Commit left between two writes that belong together.
internal sealed partial class PortableStorage
{
    // True when the section of the copy's organization holds the receipt that the earlier run kept for this very copy.
    // Its key has the move's own identifier, and a later receipt for the name would have replaced it, so nobody else has
    // one: also when that run stopped before the list had the section's hash, or before the list had its checksum.
    private bool HasOwnReceipt(string sharedRoot, Dictionary<string, object> orphan)
    {
        string relative = MapField(orphan, "destination"),
            organization;
        try
        {
            object[] same = UnprovenReceipts(
                    sharedRoot,
                    ReceiptSectionFile(PublicationOrganization(relative)),
                    out organization
                )
                .Where(item => item is Dictionary<string, object>)
                .Where(item => SamePath(MapField((Dictionary<string, object>)item, "path"), relative))
                .ToArray();
            return same.Length == 1
                && MapField((Dictionary<string, object>)same[0], "operationKey") == MapField(orphan, "operationKey");
        }
        catch (IOException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            // Not a name in an organization's folder: no file there has a receipt.
            return false;
        }
    }

    // When the system is opened (ReviewShareMovesAfterRebase): true for a waiting move that stays as it is although the
    // records do not name its old name any more. The next Commit decides it:
    // - a restore, also one that a relabel gave another name, by the records alone;
    // - a move that no record follows and that a stopped Commit of this computer did. Its file at the new name could not
    //   be checked now, or it is another file by now (SettleCommittedMoves). A review would leave the copy at the new
    //   name with nothing that lists it.
    // done: the moves of that Commit's journal, read once.
    private bool IsLeftToNextCommit(string workspaceRoot, Dictionary<string, object> entry, ref HashSet<string> done)
    {
        if (IsRestore(entry))
            return true;
        if (!AppliesWithoutRecord(entry))
            return false;
        done = done ?? CommittedMoveMarkers(MovesOfStoppedCommit(workspaceRoot));
        return IsMoveIn(done, entry);
    }

    // When the system is opened and the records in the system folder (shared) are not the starting point any more: when
    // they are the ones a stopped Commit of this computer was to write, it wrote them, and stopped before its journal
    // said so. The journal then gets what it lacks: its moves are done (as PublishWorkspace finds with
    // manifestAlreadyCommitted). No file is touched. Only a move that still waits for the same new name and that no
    // record follows is marked. The copy of one that was changed or cancelled since is a leftover, which the next Commit
    // removes. The records themselves show whether a move that follows one is done, a restore too.
    private void MarkMovesOfWrittenRecords(string systemId, string workspaceRoot, Dictionary<string, object> shared)
    {
        string path = LocalWorkspacePublicationPath(workspaceRoot);
        try
        {
            if (!File.Exists(path))
                return;
            Dictionary<string, object> journal = ObjectDictionary(
                json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-publication", JournalLimit))
            );
            if (
                !journal.ContainsKey("moves")
                || MapField(journal, "phase") != "prepared"
                || !SamePath(MapField(journal, "targetStateHash"), StateHash(shared))
            )
                return;
            var waiting = new HashSet<string>(
                ReadLocalEvidenceMap(systemId)
                    .Values.Where(entry => HasPendingShareMove(entry) && AppliesWithoutRecord(entry))
                    .Select(entry => ShareMoveMarker(MapField(entry, "shareMoveId"), MapField(entry, "destination")))
            );
            foreach (
                Dictionary<string, object> move in ObjectArray(journal["moves"])
                    .Select(ObjectDictionary)
                    .Where(move =>
                        !MapFlag(move, "orphanCandidate")
                        && waiting.Contains(ShareMoveMarker(MapField(move, "moveId"), MapField(move, "destination")))
                    )
            )
                move["committed"] = true;
            WriteProtectedLocalJson(path, "workspace-publication", json.Serialize(journal));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
    }
}
