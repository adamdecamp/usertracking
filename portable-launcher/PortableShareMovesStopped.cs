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

    // The copy holds the bytes the earlier run wrote, and the file it was copied from is still there with the same bytes.
    private static bool IsCopyOfPresentFile(Dictionary<string, object> orphan, string sharedRoot)
    {
        string relative = MapField(orphan, "destination"),
            sha256 = MapField(orphan, "sha256");
        try
        {
            return new[] { relative, MapField(orphan, "source") }
                .Select(path => SafeRelativePath(sharedRoot, path))
                .All(path => ShareFileExists(sharedRoot, path) && SamePath(ShareHash(path), sha256));
        }
        catch (InvalidDataException)
        {
            // Larger than any Document may be: it changed.
            return false;
        }
        catch (Exception error)
        {
            if (!IsPerFileShareError(error))
                throw;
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
        MarkMovesInJournal(
            workspaceRoot,
            "committed",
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
                return move =>
                    waiting.Contains(ShareMoveMarker(MapField(move, "moveId"), MapField(move, "destination")));
            }
        );
    }

    // In the journal: the Commit that did this move also dealt with its old copy (RetireShareMoves). Written before the map.
    private const string ShareMoveEndedField = "ended";

    private sealed partial class ShareMovePlan
    {
        // The moves in a stopped Commit's journal that newer records take back (TakeBackMovesOfNewerRecords). Their copies
        // are removed after the records file is written: until then the local evidence map can still name them.
        public readonly HashSet<Dictionary<string, object>> TakenBack = new HashSet<Dictionary<string, object>>();

        // The moves that opening the system finished and whose old copy still waits to be removed. The next journal lists
        // them too, so newer records can take them back also after another Commit that stopped.
        public readonly List<Dictionary<string, object>> Finished = new List<Dictionary<string, object>>();
        public bool NamesTakenBack;
    }

    // At Commit, before any move is planned: the records in the system folder that this Commit starts from
    // (plan.Committed) can be newer than the ones that a stopped Commit of this computer wrote, and name a Document again
    // at the old name of a move which that Commit did. Another operator recorded the file there, or a backup was
    // restored. While the old file is still there, that move does not count as done any more, and the copy it made is a
    // leftover (IsRedundantCopy):
    // - a move that waits is decided as any other (RuleOfRecords): when the records still name the old name, and not the
    //   new one, it is cancelled with a line;
    // - one that opening the system finished, and whose old copy waits to be removed, is cancelled here on the same
    //   condition, with the same line (TakeBackFinishedMove).
    // Decided only here, because the records can change again before the Commit: a wrong backup is restored, then the right
    // one. Until then the map and the journal keep the move as it was. The Full Rescan listings ask the same, and write
    // nothing. A record made on this computer alone does not count: it follows the file (FollowMoveOfStoppedCommit).
    // A move that ended (ShareMoveEndedField) and that the map does not list any more stays done: a file at its old name
    // was put there since, and the one at the new name stays, as after a Commit that did not stop.
    // moves: those of that Commit's journal. database: the records about to be written; null when the ones in the system
    // folder are not the starting point, as for a Commit that is sent again: nothing is taken back then.
    private static void TakeBackMovesOfNewerRecords(
        ShareMovePlan plan,
        List<Dictionary<string, object>> moves,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database
    )
    {
        foreach (Dictionary<string, object> move in moves.Where(item => MapFlag(item, "committed")))
        {
            Dictionary<string, object> entry = FinishedEntryOf(records, move);
            if (
                entry == null
                && MapFlag(move, ShareMoveEndedField)
                && !records.Values.Any(item => MapField(item, "shareMoveId") == MapField(move, "moveId"))
            )
                continue;
            // That Commit stopped before it wrote the map. The next journal has the move as one that did not end.
            move.Remove(ShareMoveEndedField);
            HashSet<string> identity =
                database == null ? null : IdentityInNewerRecords(sharedRoot, plan.Committed, records, move, entry);
            if (
                identity != null
                && (entry == null || TakeBackFinishedMove(plan, records, database, move, entry, identity))
            )
            {
                move["committed"] = false;
                plan.TakenBack.Add(move);
            }
            else if (entry != null)
                plan.Finished.Add(move);
        }
    }

    // The entry of a move that opening the system finished (SettleCommittedMoves), while no Commit has tried to remove its
    // old copy. Its file can have another waiting move by now. Null when there is none.
    private static Dictionary<string, object> FinishedEntryOf(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> move
    )
    {
        return records.Values.FirstOrDefault(entry =>
            SamePath(MapField(entry, "retireSource"), MapField(move, "source"))
            && SamePath(MapField(entry, "shareSource") ?? MapField(entry, "destination"), MapField(move, "destination"))
            && MapField(entry, "retireAttempts") == "0"
        );
    }

    // The hashes of the Document of a move when committed names it at the move's old name and not at the new one, and the
    // old name still has the file that the stopped Commit copied; else null. entry: from FinishedEntryOf. A file that
    // another program has open counts as that file only for a record with a hash known for the Document. Nothing is
    // removed for it, and Commit reads it again.
    private static HashSet<string> IdentityInNewerRecords(
        string sharedRoot,
        Dictionary<string, object> committed,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> move,
        Dictionary<string, object> entry
    )
    {
        string source = MapField(move, "source"),
            sha256 = MapField(move, "sha256"),
            path = RecordedPathUnder(sharedRoot, source);
        if (
            committed == null
            || path == null
            || !ArtifactsAt(committed, source).Any()
            || !ShareFileExists(sharedRoot, path)
        )
            return null;
        entry =
            entry
            ?? records.Values.FirstOrDefault(item => MapField(item, "shareMoveId") == MapField(move, "moveId"))
            ?? new Dictionary<string, object>();
        HashSet<string> identity = ShareMoveIdentity(entry, null, null, sha256);
        bool read = false;
        try
        {
            read = SamePath(ShareHash(path), sha256);
            if (!read)
                return null;
            identity.UnionWith(
                ArtifactsAt(committed, source)
                    .Select(artifact => MapField(artifact, "sha256"))
                    .Where(hash => IsSha256(hash) && MatchesExpected(path, sha256, hash))
            );
        }
        catch (InvalidDataException)
        {
            // Larger than any Document may be: another file.
            return null;
        }
        catch (Exception error)
        {
            if (!IsPerFileShareError(error))
                throw;
        }
        return
            (read ? NamesOwnFile(committed, source, identity) : GivesOwnHash(committed, source, identity))
            && !NamesOwnFile(committed, MapField(move, "destination"), identity)
            ? identity
            : null;
    }

    // False, with nothing changed, when the records about to be written do not name the file at its old name any more, or
    // name it at the new one or at that of a move that waits since: the move then stays done. When the restored
    // Document got a move of its own, from the old name, its entry goes on with that move.
    private static bool TakeBackFinishedMove(
        ShareMovePlan plan,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, object> move,
        Dictionary<string, object> entry,
        HashSet<string> identity
    )
    {
        string source = MapField(move, "source"),
            destination = MapField(move, "destination"),
            key = MapField(entry, "destination");
        Dictionary<string, object> next = records.Values.FirstOrDefault(item =>
            SamePath(MapField(item, "shareSource"), source)
        );
        if (
            records.ContainsKey(source)
            || (next == null ? !NamesOwnFile(database, source, identity) : !IsMoveOnlyEntry(next))
            || NamesOwnFile(database, destination, identity)
            || NamesOwnFile(database, key, identity)
        )
            return false;
        if (HasPendingShareMove(entry))
        {
            plan.Audit(
                "move:" + destination,
                "COMMIT FILE MOVE CANCELLED: " + ShareMoveNotNamed + key,
                MapField(entry, "shareMoveId")
            );
            RevertLedgerEntry(records, entry, null, null);
        }
        plan.Names.RemoveAll(name =>
            SamePath(name.From, source) && SamePath(name.To, destination) && name.Identity.Any(identity.Contains)
        );
        foreach (ShareMoveName name in plan.Names)
            if (SamePath(name.To, destination) && name.Identity.Any(identity.Contains))
                name.To = source;
        // A name that led to the old name already would now lead from it to itself.
        plan.Names.RemoveAll(name => SamePath(name.From, name.To) && name.Sha256 == null);
        plan.NamesTakenBack = plan.MapChanged = true;
        ClearRetire(entry);
        entry["shareSource"] = source;
        RevertLedgerEntry(records, entry, null, null);
        ForgetReceiptStamps(entry);
        if (next != null && records.Remove(source))
        {
            foreach (string field in ShareMoveFields.Where(next.ContainsKey))
                entry[field] = next[field];
            entry["destination"] = MapField(next, "destination");
            SetAliases(entry, Aliases(entry).Concat(Aliases(next)));
            records[MapField(next, "destination")] = entry;
        }
        plan.Audit(
            "move:" + source,
            "COMMIT FILE MOVE CANCELLED: " + ShareMoveStillNamed + source,
            MapField(move, "moveId")
        );
        return true;
    }

    // The moves for the journal that is written before the map. The map still has a move that was taken back as done, so
    // this journal does too: when this Commit stops before it writes the map, the next one takes the move back again. The
    // journal after the map lists its copy as a leftover.
    private static object[] JournalBeforeMap(ShareMovePlan plan)
    {
        return ShareMoveJournal(plan, false)
            .Select(item =>
            {
                var move = (Dictionary<string, object>)item;
                if (!plan.TakenBack.Contains(move))
                    return item;
                move = new Dictionary<string, object>(move);
                move["committed"] = true;
                move["orphanCandidate"] = false;
                return move;
            })
            .ToArray();
    }

    // Before the map is written without a move that was taken back: its kept name goes first. Until the map is written
    // too, the next Commit finds the same (JournalBeforeMap).
    private void WriteNamesTakenBack(ShareMovePlan plan)
    {
        if (plan.NamesTakenBack)
            WriteShareMoveNames(plan.LocalRoot, plan.Names);
    }

    // For the Full Rescan (moves: those of the stopped Commit's journal, records: the map, both as read for this call
    // only): what the next Commit decides about them, so the listing has the Document where the records name it.
    // Nothing is written. Nothing changes while the last committed records are not those in the system folder, as after a
    // Commit that stopped (as at Commit), or when either or the working records cannot be read: Commit decides.
    private void TakeBackMovesForListing(
        string systemId,
        List<Dictionary<string, object>> moves,
        Dictionary<string, Dictionary<string, object>> records
    )
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId),
            committedHash;
        var plan = new ShareMovePlan();
        if (
            !moves.Any(move => MapFlag(move, "committed"))
            || !TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out plan.Committed, out committedHash)
        )
            return;
        Dictionary<string, object> working;
        try
        {
            string manifest = SystemFile(Root(systemId), ManifestFilename);
            if (!SamePath(committedHash, ReadManifestChecksumHash(manifest, true)))
                return;
            working = ReadLocalWorkspaceDatabase(workspaceRoot);
        }
        catch (Exception)
        {
            return;
        }
        TakeBackMovesOfNewerRecords(plan, moves, Root(systemId), records, working);
    }

    // Sets field for the chosen moves of this computer's Commit journal; a leftover copy gets none. choose: which ones,
    // null for none. The journal stays as it is when a file cannot be read or written now.
    private void MarkMovesInJournal(
        string workspaceRoot,
        string field,
        Func<Dictionary<string, object>, Func<Dictionary<string, object>, bool>> choose
    )
    {
        string path = LocalWorkspacePublicationPath(workspaceRoot);
        try
        {
            if (!File.Exists(path))
                return;
            Dictionary<string, object> journal = ObjectDictionary(
                json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-publication", JournalLimit))
            );
            Func<Dictionary<string, object>, bool> chosen = journal.ContainsKey("moves") ? choose(journal) : null;
            if (chosen == null)
                return;
            Dictionary<string, object>[] moves = ObjectArray(journal["moves"])
                .Select(ObjectDictionary)
                .Where(move => !MapFlag(move, "orphanCandidate") && chosen(move))
                .ToArray();
            if (moves.All(move => MapFlag(move, field)))
                return;
            foreach (Dictionary<string, object> move in moves)
                move[field] = true;
            WriteProtectedLocalJson(path, "workspace-publication", json.Serialize(journal));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
    }
}
