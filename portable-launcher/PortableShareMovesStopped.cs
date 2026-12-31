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
        SetCommittedInJournal(
            workspaceRoot,
            true,
            journal =>
            {
                if (
                    MapField(journal, "phase") != "prepared"
                    || !SamePath(MapField(journal, "targetStateHash"), StateHash(shared))
                )
                    return null;
                var waiting = new HashSet<string>(
                    ReadLocalEvidenceMap(systemId)
                        .Values.Where(entry => HasPendingShareMove(entry) && AppliesWithoutRecord(entry))
                        .Select(entry =>
                            ShareMoveMarker(MapField(entry, "shareMoveId"), MapField(entry, "destination"))
                        )
                );
                return move => waiting.Contains(MarkerInJournal(move));
            }
        );
    }

    // When the system is opened, or records are restored (SettleCommittedMoves): shared, the records in the system
    // folder, can be newer than the ones the stopped Commit of this computer wrote, and name a Document again at the old
    // name of a move which that Commit did. Another operator recorded the file there, or a backup was restored. While
    // the old file is still there, that move is not taken for done any more, and the copy it made is a leftover that the
    // next Commit removes (IsRedundantCopy):
    // - a move that waits stays so, and the next Commit decides it as any other (RuleOfRecords): when the records still
    //   name the old name then, it is cancelled with a line;
    // - one that opening the system finished before, and whose old copy waits to be removed, is cancelled here, with
    //   the same line. The file is at its old name again, so no record follows it to the new one.
    // A record made on this computer is not looked at: it follows the file (FollowMoveOfStoppedCommit). The journal is
    // written first: until the map is written too, the next opening finds the same.
    private void TakeBackMovesOfNewerRecords(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> before,
        Dictionary<string, object> shared
    )
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId);
        var waiting = new HashSet<string>();
        var finished = new Dictionary<string, Dictionary<string, object>>();
        foreach (Dictionary<string, object> entry in records.Values)
        {
            bool waits = HasPendingShareMove(entry);
            string source = MapField(entry, waits ? "shareSource" : "retireSource"),
                destination = MapField(entry, "destination");
            if (source == null || (waits ? !AppliesWithoutRecord(entry) : records.ContainsKey(source)))
                continue;
            HashSet<string> identity = ShareMoveIdentity(entry, before, source, MapField(entry, "retireSha256"));
            if (!NamesOwnFile(shared, source, identity) || NamesOwnFile(shared, destination, identity))
                continue;
            if (waits)
                waiting.Add(ShareMoveMarker(MapField(entry, "shareMoveId"), destination));
            else
                finished[NamesInJournal(source, destination)] = entry;
        }
        if (waiting.Count + finished.Count == 0)
            return;
        string root = Root(systemId);
        Dictionary<string, object>[] taken = SetCommittedInJournal(
            workspaceRoot,
            false,
            journal =>
                move =>
                    (
                        waiting.Contains(MarkerInJournal(move))
                        || finished.ContainsKey(NamesInJournal(MapField(move, "source"), MapField(move, "destination")))
                    ) && IsOldFileThere(root, move)
        );
        var plan = new ShareMovePlan();
        List<ShareMoveName> names = null;
        foreach (Dictionary<string, object> move in taken)
        {
            Dictionary<string, object> entry;
            string source = MapField(move, "source"),
                destination = MapField(move, "destination");
            if (!finished.TryGetValue(NamesInJournal(source, destination), out entry))
                continue;
            HashSet<string> identity = ShareMoveIdentity(entry, null, null, MapField(entry, "retireSha256"));
            names = names ?? ReadShareMoveNames(workspaceRoot);
            names.RemoveAll(name =>
                SamePath(name.From, source) && SamePath(name.To, destination) && name.Identity.Any(identity.Contains)
            );
            foreach (ShareMoveName name in names)
                if (SamePath(name.To, destination) && name.Identity.Any(identity.Contains))
                    name.To = source;
            ClearRetire(entry);
            entry["shareSource"] = source;
            RevertLedgerEntry(records, entry, null, null);
            ForgetReceiptStamps(entry);
            plan.Audit(
                "move:" + source,
                "COMMIT FILE MOVE CANCELLED: " + ShareMoveStillNamed + source,
                MapField(move, "moveId")
            );
        }
        if (names == null)
            return;
        RecordShareMoveAudit(workspaceRoot, plan);
        WriteShareMoveNames(workspaceRoot, names);
        WriteLocalEvidenceMap(systemId, records);
    }

    // True when the old name of a move in the journal still has the file that Commit copied. A file that another program
    // has open counts as that file: nothing is removed for it, and Commit reads it again.
    private static bool IsOldFileThere(string sharedRoot, Dictionary<string, object> move)
    {
        string path = RecordedPathUnder(sharedRoot, MapField(move, "source"));
        if (path == null || !ShareFileExists(sharedRoot, path))
            return false;
        try
        {
            return SamePath(ShareHash(path), MapField(move, "sha256"));
        }
        catch (InvalidDataException)
        {
            // Larger than any Document may be: another file.
            return false;
        }
        catch (Exception error)
        {
            if (!IsPerFileShareError(error))
                throw;
            return true;
        }
    }

    private static string MarkerInJournal(Dictionary<string, object> move)
    {
        return ShareMoveMarker(MapField(move, "moveId"), MapField(move, "destination"));
    }

    private static string NamesInJournal(string source, string destination)
    {
        return (source + "\n" + destination).ToUpperInvariant();
    }

    // Marks the chosen moves of a stopped Commit's journal as done (committed) or not, and returns them. choose: which
    // ones, null for none. None, and the journal stays as it is, when a file cannot be read or written now.
    private Dictionary<string, object>[] SetCommittedInJournal(
        string workspaceRoot,
        bool committed,
        Func<Dictionary<string, object>, Func<Dictionary<string, object>, bool>> choose
    )
    {
        string path = LocalWorkspacePublicationPath(workspaceRoot);
        var none = new Dictionary<string, object>[0];
        try
        {
            if (!File.Exists(path))
                return none;
            Dictionary<string, object> journal = ObjectDictionary(
                json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-publication", JournalLimit))
            );
            Func<Dictionary<string, object>, bool> chosen = journal.ContainsKey("moves") ? choose(journal) : null;
            if (chosen == null)
                return none;
            Dictionary<string, object>[] moves = ObjectArray(journal["moves"])
                .Select(ObjectDictionary)
                .Where(move => !MapFlag(move, "orphanCandidate") && chosen(move))
                .ToArray();
            if (moves.All(move => MapFlag(move, "committed") == committed))
                return moves;
            foreach (Dictionary<string, object> move in moves)
                move["committed"] = committed;
            WriteProtectedLocalJson(path, "workspace-publication", json.Serialize(journal));
            return moves;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
        return none;
    }
}
