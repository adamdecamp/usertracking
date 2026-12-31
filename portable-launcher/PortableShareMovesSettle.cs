using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A waiting move that is done already, because a Commit of this computer stopped after it, or another operator made the
// same move. The records in the system folder show it for a recorded file. They never name a file that no record names
// (an archive, organize, rename or rework), so for that one the stopped Commit's own journal shows it:
// - opening the system finishes the entry at its new name (SettleCommittedMoves) when the file there still holds the
//   bytes that Commit put there, leaves the old copy to the next Commit, and keeps the old name for a record made
//   there since, which that Commit points at the new name, unless the file at the old name is not the old copy by
//   then and the record is that file's (RecordsOfFileBackAt);
// - until then the move is not changed or cancelled (RefuseMoveOfStoppedCommit): the new move would no longer cover the
//   copy that Commit made, which would stay on the system folder with nothing listing it. For the same reason no
//   waiting move of such a file is changed or cancelled while the system folder has the file at the new name and no
//   journal of this computer lists it as a copy beside the old file (RefuseChangeOfMoveInPlace in
//   PortableShareMoveSource.cs);
// - a Commit sent before the system is opened finishes it, also when a record now names the old path (PlanShareMoves,
//   FollowMoveOfStoppedCommit).
// Whether the file at an old name is the old copy still is decided from the two files each time it matters (IsOldCopy):
// nothing is kept about it, so a Commit sent again and one sent after the system was opened decide the same.
internal sealed partial class PortableStorage
{
    // A relabel or a restored SAAR belongs to a user's record, so Commit leaves one that no record names for review
    // (it cancels a restore of Archive recovery, IsRestore), unless Apply left the file out of the records on purpose
    // (LeaveRelabelUnrecorded). It archives, organizes or renames a file that no record was known to name, with neither
    // name in the records, and reworks one, which was dropped from the records on purpose.
    private static bool AppliesWithoutRecord(Dictionary<string, object> entry)
    {
        return !MapFlag(entry, "shareMoveRecordsNamedSource")
            && (MapFlag(entry, ShareMoveUnrecordedField) || !NeedsRecord(MapField(entry, "shareMoveAction")));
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

    // hash: what the file at the old name of a move holds now. True when that file is the move's old copy still. Commit
    // copied the old copy to the new name or read it, so it has the bytes of the file at newName, or one of the
    // hashes known for the Document as its own. The PDF inside a ZIP is not compared: another ZIP around the same PDF
    // is another file, which Commit neither copied nor read. unreadable: the answer when the file at newName cannot be
    // read now.
    private static bool IsOldCopy(
        string sharedRoot,
        string hash,
        string newName,
        HashSet<string> known,
        bool unreadable
    )
    {
        if (known.Contains(hash))
            return true;
        try
        {
            string moved = RecordedPathUnder(sharedRoot, newName);
            return moved != null && ShareFileExists(sharedRoot, moved) && SamePath(ShareHash(moved), hash);
        }
        catch (InvalidDataException)
        {
            // Larger than any Document may be: not the bytes of the old copy.
            return false;
        }
        catch (Exception error)
        {
            if (!IsPerFileShareError(error))
                throw;
            return unreadable;
        }
    }

    // After the records file is written: true when a record names relative, the old name of a move to newName, and the
    // old copy is not there any more. The name holds no file, or a file that is not the old copy (IsOldCopy): that file
    // is the record's, so Commit has nothing to remove there and nothing to list. False when a file cannot be read
    // now: the old copy stays listed.
    private static bool IsOldCopyGone(
        string sharedRoot,
        string relative,
        string newName,
        HashSet<string> known,
        HashSet<string> named
    )
    {
        if (!named.Contains(relative))
            return false;
        try
        {
            string path = SafeRelativePath(sharedRoot, relative);
            return !ShareFileExists(sharedRoot, path) || !IsOldCopy(sharedRoot, ShareHash(path), newName, known, true);
        }
        catch (InvalidDataException)
        {
            // Larger than any Document may be: not the old copy.
            return true;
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

    // For the records at from, the old name of a file that no record named when Commit moved it to to
    // (ShareMoveName.Moved): which of this Document's records stay there, with the file that is at from now. Null:
    // none, they follow the moved file. Commit removes the old copy or keeps track of it, so a file at from is the old
    // copy only when tracked says so (TracksOldCopy, or the operator kept it there) and it still has the old copy's
    // bytes (IsOldCopy); then no record stays. Any other file was put there after the move. A record that gives no
    // hash, as the page makes for a file that Sync found, names that file whatever its bytes, and stays. A record that
    // gives a hash stays when the file has it, as its own hash or that of the PDF in it. The file is read unless from
    // is not tracked and no record there gives one of the Document's hashes. A file larger than any Document has none
    // of these hashes. Nothing is kept about a record that stays: once the records are written, Commit finds from the
    // files again that the old copy is gone (IsOldCopyGone).
    private static Func<Dictionary<string, object>, bool> RecordsOfFileBackAt(
        string sharedRoot,
        Dictionary<string, object> database,
        string from,
        string to,
        HashSet<string> identity,
        bool tracked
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
                if (tracked && IsOldCopy(sharedRoot, hash, to, identity, false))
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
        return artifact =>
            String.IsNullOrEmpty(MapField(artifact, "sha256"))
            || given.Contains(MapField(artifact, "sha256"), StringComparer.OrdinalIgnoreCase);
    }

    // A Commit sent before the system is opened has a record at the old name of a move that a stopped Commit did
    // (PlanShareMoves). This Document's records follow the file to its new name. For a file that no record named, a
    // record stays with another file that is at the old name by now (RecordsOfFileBackAt); the old name is this
    // waiting move's own, so a file there with the old copy's bytes is its old copy. True when a record was pointed
    // at the new name.
    private static bool FollowMoveOfStoppedCommit(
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
                ? RecordsOfFileBackAt(sharedRoot, database, item.Source, item.Destination, identity, true)
                : null
        );
    }

    // The moves a stopped Commit's journal lists, for all the waiting moves at once: the journal lists every move, so
    // it is read once. None when it cannot be read now: those moves are not settled and wait for the next Commit.
    private List<Dictionary<string, object>> MovesOfStoppedCommit(string workspaceRoot)
    {
        try
        {
            return PreviousJournalMoves(workspaceRoot);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
        return new List<Dictionary<string, object>>();
    }

    // The same as IsMoveOfStoppedCommit, with the copy that Commit made still at the new name. journal: from
    // MovesOfStoppedCommit.
    private bool IsFinishedByStoppedCommit(
        string systemId,
        Dictionary<string, object> entry,
        List<Dictionary<string, object>> journal
    )
    {
        return AppliesWithoutRecord(entry)
            && IsMoveIn(CommittedMoveMarkers(journal), entry)
            && HasMovedFileAtNewName(systemId, entry, journal, new[] { MapField(entry, "shareMoveSha256") });
    }

    // True when the file at the new name holds what the move puts there, as Commit tests it (ClassifyShareMove): the
    // bytes a stopped Commit's journal lists for this move to that name, or one of hashes, as the file's own hash or
    // that of the PDF in it. Any other file took the name since, and the move is not done. False also when the file
    // cannot be read now, or another program has it open: the move is then not settled and stays as it is, and the
    // system still opens. destination: the new name of a move left for review, which its entry no longer has; no
    // journal lists such a move. followed: the old name of one that follows a record, else null. Its file may have
    // been changed before another operator moved it: with no file at the old name any more, the file at the new name
    // is taken for it, whatever its bytes.
    private bool HasMovedFileAtNewName(
        string systemId,
        Dictionary<string, object> entry,
        List<Dictionary<string, object>> journal,
        IEnumerable<string> hashes,
        string destination = null,
        string followed = null
    )
    {
        try
        {
            destination = destination ?? MapField(entry, "destination");
            string root = Root(systemId),
                path = RecordedPathUnder(root, destination);
            if (path == null || !File.Exists(path))
                return false;
            string hash = ShareHash(path);
            if (followed != null && !ShareFileExists(root, SafeRelativePath(root, followed)))
                return true;
            return journal.Any(move =>
                    MapField(move, "moveId") == MapField(entry, "shareMoveId")
                    && SamePath(MapField(move, "destination"), destination)
                    && SamePath(MapField(move, "sha256"), hash)
                ) || hashes.Any(expected => MatchesExpected(path, hash, expected));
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
    // that the starting point's records already gave this Document, count as done only while the file at the new name
    // holds the Document (HasMovedFileAtNewName). With any other file there the move stays waiting, and the next
    // Commit decides it as it does without the system being opened (ClassifyShareMove).
    // A move left for review is done on the records alone only when it follows a record and they give its new name
    // one of the Document's hashes. A record with no hash may be that of another file that has the name, and a move
    // no record follows is left for review with such a record still at its new name (ApplyShareMoveReviews): for
    // these the file at the new name has to hold the Document as well, or, for a move that follows a record, no file
    // is at the old name any more. Else the review stays, and is looked at again the next time the system is opened.
    // A file that no record named (AppliesWithoutRecord) may be gone from its old name by now, and a record may have
    // been made there since, in the working records or in a Commit request that is sent again. Neither is changed
    // here: the old name is kept (AddShareMoveNames), and the next Commit points that record at the new name, or leaves
    // it with another file that is at the old name by then.
    private void SettleCommittedMoves(string systemId, LocalWorkspaceState state, Dictionary<string, object> shared)
    {
        if (!MovesMaySettle(systemId, state))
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
        TakeBackMovesOfNewerRecords(systemId, records, before, shared);
        var plan = new ShareMovePlan();
        List<ShareMoveName> names = null;
        List<Dictionary<string, object>> stopped = null;
        foreach (Dictionary<string, object> entry in records.Values.ToArray())
        {
            bool waiting = HasPendingShareMove(entry);
            if (!waiting && (!entry.ContainsKey("shareMoveReview") || IsOldCopyReview(entry)))
                continue;
            Dictionary<string, object> review = waiting ? null : ObjectDictionary(entry["shareMoveReview"]);
            string source = MapField(entry, waiting ? "shareSource" : "destination"),
                destination = waiting ? MapField(entry, "destination") : MapField(review, "intended"),
                action = waiting ? MapField(entry, "shareMoveAction") : MapField(review, "action"),
                moveId = MapField(entry, "shareMoveId");
            string done = destination;
            // The old name of a review that follows a record. One without the field is taken for one, as Try Again does.
            string followed =
                !waiting && (!review.ContainsKey("recordsNamedSource") || MapFlag(review, "recordsNamedSource"))
                    ? source
                    : null;
            HashSet<string> identity = IdentityAtOpen(systemId, entry, before, shared, waiting);
            if (NamesOwnFile(shared, source, identity))
                continue;
            bool recorded = NamesOwnFile(shared, destination, identity);
            if (!recorded && !waiting)
                continue;
            // The records alone do not show these moves done: the file at the new name has to hold the Document.
            if (
                waiting
                    ? !recorded
                        || AppliesWithoutRecord(entry)
                        || before == null
                        || NamesOwnFile(before, destination, identity)
                    : followed == null
                        || !ArtifactsAt(shared, destination)
                            .Any(item => identity.Contains(MapField(item, "sha256") ?? ""))
            )
            {
                stopped = stopped ?? MovesOfStoppedCommit(LocalWorkspaceRoot(systemId));
                if (
                    recorded
                        ? !HasMovedFileAtNewName(systemId, entry, stopped, identity, destination, followed)
                        : !IsFinishedByStoppedCommit(systemId, entry, stopped)
                )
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
                // A review does not keep the id of its move, but its line does while it waits.
                moveId = KeptReviewMove(systemId, source);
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
                ShareMoveDoneLine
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
                    ),
                moveId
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
