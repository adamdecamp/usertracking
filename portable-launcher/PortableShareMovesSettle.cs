using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A waiting move that is done already, because a Commit of this computer stopped after it, or another operator made the
// same move. The records in the system folder show it for a recorded file. They never name a file that no record names
// (an archive, organize or rename), so for that one the stopped Commit's own journal shows it:
// - opening the system finishes the entry at its new name (SettleCommittedMoves), and leaves the old copy to the next
//   Commit;
// - until then the move is not changed or cancelled (RefuseMoveOfStoppedCommit): the new move would no longer cover the
//   copy that Commit made, which would stay on the system folder with nothing listing it.
internal sealed partial class PortableStorage
{
    // A relabel or a restored SAAR belongs to a user's record, so Commit leaves one that no record names for review. It
    // archives, organizes or renames a file that no record was known to name, with neither name in the records.
    private static bool AppliesWithoutRecord(Dictionary<string, object> entry)
    {
        string action = MapField(entry, "shareMoveAction");
        return !MapFlag(entry, "shareMoveRecordsNamedSource") && action != "relabel" && action != "restore-saar";
    }

    // True when a Commit that stopped had written its records with entry's move done: it made the copy at the new name and
    // may have removed the old one. Before that point the old file is always there, so a move that is changed or cancelled
    // only leaves a copy that the next Commit removes (IsRedundantCopy).
    private bool IsMoveOfStoppedCommit(string workspaceRoot, Dictionary<string, object> entry)
    {
        return AppliesWithoutRecord(entry)
            && PreviousJournalMoves(workspaceRoot)
                .Any(move =>
                    MapFlag(move, "committed")
                    && MapField(move, "moveId") == MapField(entry, "shareMoveId")
                    && SamePath(MapField(move, "destination"), MapField(entry, "destination"))
                );
    }

    // The same, with the file at the new name on the system folder. A move whose file or journal cannot be read now is
    // not settled; it waits for the next Commit.
    private bool IsFinishedByStoppedCommit(string systemId, Dictionary<string, object> entry)
    {
        try
        {
            if (!IsMoveOfStoppedCommit(LocalWorkspaceRoot(systemId), entry))
                return false;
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
    // computer had written its records (IsFinishedByStoppedCommit).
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
            if (!recorded && !(waiting && IsFinishedByStoppedCommit(systemId, entry)))
                continue;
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
                    shared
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
