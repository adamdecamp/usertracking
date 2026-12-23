using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A waiting move that is done already, because a Commit of this computer stopped after it, or another operator made the
// same move. The records in the system folder show it for a recorded file. They never name a file that no record names
// (an archive, organize or rename), so for that one the stopped Commit's own journal shows it:
// - opening the system finishes the entry at its new name (SettleCommittedMoves), leaves the old copy to the next
//   Commit, and keeps the old name for a record made there since, which that Commit points at the new name, unless
//   another file is at the old name by then and the record is that file's (RecordsOfFileBackAt);
// - until then the move is not changed or cancelled (RefuseMoveOfStoppedCommit): the new move would no longer cover the
//   copy that Commit made, which would stay on the system folder with nothing listing it;
// - a Commit sent before the system is opened finishes it, also when a record now names the old path (PlanShareMoves,
//   FollowMoveOfStoppedCommit).
internal sealed partial class PortableStorage
{
    // A relabel or a restored SAAR belongs to a user's record, so Commit leaves one that no record names for review. It
    // archives, organizes or renames a file that no record was known to name, with neither name in the records.
    private static bool AppliesWithoutRecord(Dictionary<string, object> entry)
    {
        string action = MapField(entry, "shareMoveAction");
        return !MapFlag(entry, "shareMoveRecordsNamedSource") && action != "relabel" && action != "restore-saar";
    }

    // One move to one new name: a move that is chained keeps its id and gets another name.
    private static string ShareMoveMarker(string moveId, string destination)
    {
        return moveId + "\n" + (destination ?? "").ToUpperInvariant();
    }

    // The moves of a stopped Commit's journal whose records it had written.
    private static HashSet<string> CommittedMoveMarkers(IEnumerable<Dictionary<string, object>> journalMoves)
    {
        return new HashSet<string>(
            journalMoves
                .Where(move => MapFlag(move, "committed"))
                .Select(move => ShareMoveMarker(MapField(move, "moveId"), MapField(move, "destination")))
        );
    }

    private static bool IsMoveIn(HashSet<string> markers, Dictionary<string, object> entry)
    {
        return markers.Contains(ShareMoveMarker(MapField(entry, "shareMoveId"), MapField(entry, "destination")));
    }

    // True when a Commit that stopped had written its records with entry's move done: it made the copy at the new name and
    // may have removed the old one. Before that point the old file is always there, so a move that is changed or cancelled
    // only leaves a copy that the next Commit removes (IsRedundantCopy).
    private bool IsMoveOfStoppedCommit(string workspaceRoot, Dictionary<string, object> entry)
    {
        return AppliesWithoutRecord(entry)
            && IsMoveIn(CommittedMoveMarkers(PreviousJournalMoves(workspaceRoot)), entry);
    }

    // For the records at from, the old name of a file that no record named when Commit moved it (ShareMoveName.Moved):
    // which of this Document's records stay there, with the file that is at from now. Null: none, they follow the
    // moved file. Commit removes the old copy or keeps track of it, so a file at from is the old copy only when tracked
    // says so (TracksOldCopy, or the operator kept it there) and it still has one of the Document's hashes; then no
    // record stays. Any other file was put there after the move. A record that gives no hash, as the page makes for a
    // file that Sync found, names that file whatever its bytes, and stays. A record that gives a hash stays when the
    // file has it, as its own hash or that of the PDF in it. The file is read unless from is not tracked and no record
    // there gives one of the Document's hashes. A file larger than any Document has none of these hashes.
    // replaced: gets from, with each of the Document's hashes, when it is tracked and a record stays. This Document's
    // old copy is gone then, and the file that is there is that record's, so Commit has nothing of this Document to
    // remove there and nothing to list (IsReplaced).
    private static Func<Dictionary<string, object>, bool> RecordsOfFileBackAt(
        string sharedRoot,
        Dictionary<string, object> database,
        string from,
        HashSet<string> identity,
        bool tracked,
        HashSet<string> replaced
    )
    {
        string path = RecordedPathUnder(sharedRoot, from);
        if (path == null || !ShareFileExists(sharedRoot, path))
            return null;
        string[] given = ArtifactsAt(database, from)
            .Select(artifact => MapField(artifact, "sha256") ?? "")
            .Where(identity.Contains)
            .ToArray();
        if (tracked || given.Length > 0)
            try
            {
                string hash = ShareHash(path);
                if (tracked && identity.Any(expected => MatchesExpected(path, hash, expected)))
                    return null;
                given = given.Where(expected => MatchesExpected(path, hash, expected)).ToArray();
            }
            catch (InvalidDataException)
            {
                given = new string[0];
            }
            catch (Exception error)
            {
                // A tracked file that is locked or denied is taken for the old copy still, which Commit could not remove.
                if (!tracked || !IsPerFileShareError(error))
                    throw;
                return null;
            }
        Func<Dictionary<string, object>, bool> stays = artifact =>
            String.IsNullOrEmpty(MapField(artifact, "sha256"))
            || given.Contains(MapField(artifact, "sha256"), StringComparer.OrdinalIgnoreCase);
        if (tracked && ArtifactsAt(database, from).Any(artifact => OwnArtifact(artifact, identity) && stays(artifact)))
            replaced.UnionWith(identity.Select(hash => from + "|" + hash));
        return stays;
    }

    // True when the old copy of entry's Document at path is gone and a record stays there with another file
    // (RecordsOfFileBackAt). The old copy of another Document that had the same name is not meant: it is removed.
    private static bool IsReplaced(ShareMovePlan plan, string path, Dictionary<string, object> entry)
    {
        return ShareMoveIdentity(entry, null, null).Any(hash => plan.Replaced.Contains(path + "|" + hash));
    }

    // A Commit sent before the system is opened has a record at the old name of a move that a stopped Commit did
    // (PlanShareMoves). This Document's records follow the file to its new name. For a file that no record named, a
    // record stays with another file that is at the old name by now (RecordsOfFileBackAt); the old name is this
    // waiting move's own, so a file there with one of the Document's hashes is its old copy. True when a record was
    // pointed at the new name.
    private static bool FollowMoveOfStoppedCommit(
        ShareMovePlan plan,
        string sharedRoot,
        Dictionary<string, object> database,
        ShareMoveItem item,
        Dictionary<string, string> renamed,
        HashSet<string> identity
    )
    {
        return RetargetRecordPaths(
            database,
            item.Source,
            item.Destination,
            renamed,
            identity,
            AppliesWithoutRecord(item.Entry)
                ? RecordsOfFileBackAt(sharedRoot, database, item.Source, identity, true, plan.Replaced)
                : null
        );
    }

    // The moves of the stopped Commit's journal whose records it had written, for all the waiting moves at once: the
    // journal lists every move, so it is read once. None when it cannot be read now: those moves are not settled and
    // wait for the next Commit.
    private HashSet<string> MovesOfStoppedCommit(string workspaceRoot)
    {
        try
        {
            return CommittedMoveMarkers(PreviousJournalMoves(workspaceRoot));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
        return new HashSet<string>();
    }

    // The same as IsMoveOfStoppedCommit, with the file at the new name on the system folder. done: from
    // MovesOfStoppedCommit.
    private bool IsFinishedByStoppedCommit(string systemId, Dictionary<string, object> entry, HashSet<string> done)
    {
        return AppliesWithoutRecord(entry) && IsMoveIn(done, entry) && HasFileAtNewName(systemId, entry);
    }

    // False also when the path cannot be read now: the move is then not settled and waits for the next Commit.
    private bool HasFileAtNewName(string systemId, Dictionary<string, object> entry)
    {
        try
        {
            string path = RecordedPathUnder(Root(systemId), MapField(entry, "destination"));
            return path != null && File.Exists(path);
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
            return false;
        }
    }

    // Before a waiting move is chained or cancelled. Local only.
    private void RefuseMoveOfStoppedCommit(string workspaceRoot, Dictionary<string, object> entry)
    {
        if (IsMoveOfStoppedCommit(workspaceRoot, entry))
            throw new InvalidDataException(
                "The last Commit stopped while it moved this file. Commit again, then change the file."
            );
    }

    // When the system is opened, before the local copy's starting point is replaced by shared (the records in the system
    // folder): a move, waiting or left for review, whose new name those records already give this Document is done. A
    // Commit of this computer that stopped after the records file did it, or another operator. Its records stay at the
    // new name and so does its entry; a waiting move's old copy is left for the next Commit, which removes it only when
    // the file at the new name holds the same Document. A move no record follows is done when a stopped Commit of this
    // computer had written its records (IsFinishedByStoppedCommit). A move may also bring a file back to the name of a
    // missing one, which the records give before the move is done. So a move no record follows, and a move to a name
    // that the starting point's records already gave this Document, count as done only with the file at the new name.
    // A file that no record named (AppliesWithoutRecord) may be gone from its old name by now, and a record may have
    // been made there since, in the working records or in a Commit request that is sent again. Neither is changed
    // here: the old name is kept (AddShareMoveNames), and the next Commit points that record at the new name, or leaves
    // it with another file that is at the old name by then.
    private void SettleCommittedMoves(string systemId, LocalWorkspaceState state, Dictionary<string, object> shared)
    {
        if (state == null || (state.PendingMoveCount == 0 && state.MoveReviewCount == 0))
            return;
        Dictionary<string, Dictionary<string, object>> records;
        try
        {
            records = ReadLocalEvidenceMap(systemId);
        }
        catch (InvalidDataException)
        {
            // A damaged map stops the Commit, which says so; it does not stop opening the system.
            return;
        }
        Dictionary<string, object> before;
        string beforeHash;
        TryReadLocalWorkspaceBaseDatabase(LocalWorkspaceRoot(systemId), out before, out beforeHash);
        var plan = new ShareMovePlan();
        List<ShareMoveName> names = null;
        HashSet<string> stopped = null;
        foreach (Dictionary<string, object> entry in records.Values.ToArray())
        {
            bool waiting = HasPendingShareMove(entry);
            if (!waiting && (!entry.ContainsKey("shareMoveReview") || IsOldCopyReview(entry)))
                continue;
            Dictionary<string, object> review = waiting ? null : ObjectDictionary(entry["shareMoveReview"]);
            string source = MapField(entry, waiting ? "shareSource" : "destination"),
                destination = waiting ? MapField(entry, "destination") : MapField(review, "intended"),
                action = waiting ? MapField(entry, "shareMoveAction") : MapField(review, "action");
            string done = destination;
            HashSet<string> identity = ShareMoveIdentity(entry, before, source);
            if (NamesOwnFile(shared, source, identity))
                continue;
            bool recorded = NamesOwnFile(shared, destination, identity);
            if (
                recorded
                && waiting
                && (AppliesWithoutRecord(entry) || before == null || NamesOwnFile(before, destination, identity))
                && !HasFileAtNewName(systemId, entry)
            )
                continue;
            if (!recorded)
            {
                if (!waiting)
                    continue;
                stopped = stopped ?? MovesOfStoppedCommit(LocalWorkspaceRoot(systemId));
                if (!IsFinishedByStoppedCommit(systemId, entry, stopped))
                    continue;
            }
            if (waiting)
            {
                string expected = MapField(entry, "shareMoveSha256"),
                    local = entry.ContainsKey("publishedSha256") ? MapField(entry, "sha256") : null;
                // That Commit uploaded the local copy when the records give its hash instead of the expected one.
                if (
                    SamePath(local, expected)
                    || !ArtifactsAt(shared, destination).Any(item => SamePath(MapField(item, "sha256"), local))
                )
                    local = null;
                names = names ?? ReadShareMoveNames(LocalWorkspaceRoot(systemId));
                AddShareMoveNames(
                    names,
                    entry,
                    source,
                    destination,
                    identity,
                    local,
                    MapField(entry, "pdfSha256"),
                    shared,
                    AppliesWithoutRecord(entry) ? source : null
                );
                // A Commit that stopped between its lines and the map kept a line for it already.
                plan.Settled.Add(ShareMoveAppliedKey + MapField(entry, "shareMoveId"));
                foreach (string field in ShareMoveFields)
                    entry.Remove(field);
                SetAliases(entry, Aliases(entry).Where(alias => !SamePath(alias, source)));
                ParkOldCopy(entry, true, false);
                entry["retireSource"] = source;
                entry["retireAttempts"] = 0;
                entry["retireSha256"] = expected;
            }
            else
            {
                entry.Remove("shareMoveReview");
                records.Remove(source);
                // Another entry may have the new name by now; this one then stays at the old name, which no record gives.
                if (records.ContainsKey(destination) || IsLedgerOccupied(records, destination))
                    destination = source;
                entry["destination"] = destination;
                if (!IsMoveOnlyEntry(entry) || HasShareLedgerFields(entry))
                    records[destination] = entry;
            }
            // The receipt described the old name. The new name may hold the local ZIP (ApplyShareMoveReviews).
            ForgetReceiptStamps(entry);
            if (
                entry.ContainsKey("publishedSha256")
                && ArtifactsAt(shared, destination)
                    .Any(artifact => SamePath(MapField(artifact, "sha256"), MapField(entry, "sha256")))
            )
                entry["publishedSha256"] = entry["sha256"];
            plan.Audit(
                "move:" + source,
                "COMMIT FILE MOVE ALREADY DONE: "
                    + source
                    + " → "
                    + done
                    + " ("
                    + action
                    + "): "
                    + (
                        recorded
                            ? "the records in the system folder name the new path"
                            : "a Commit that stopped had moved the file there"
                    )
            );
        }
        if (plan.AuditLines.Count == 0)
            return;
        RecordShareMoveAudit(LocalWorkspaceRoot(systemId), plan);
        if (names != null)
            WriteShareMoveNames(LocalWorkspaceRoot(systemId), names);
        WriteLocalEvidenceMap(systemId, records);
    }
}
