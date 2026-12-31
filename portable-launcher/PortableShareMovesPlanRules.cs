using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// What the records say about a waiting move at Commit (step 3a of PlanShareMoves in PortableShareMovesCommit.cs), and
// what a move that Commit leaves waiting is to the rest of that Commit (local-first PR 9d). The records about to be
// published are the truth: the ledger never moves a file that they name at its old name P.
//
// Records name            Result
// Q (and not P)           applied
// P and Q                 left for review
// P and not Q             left waiting while its hold is live (PortableSyncRun.cs), or when it has a hold, live or not,
//                         and the Commit runs again after its records file was written; else cancelled, with a line
// P and Q, a restore      left waiting as above while its hold is live, as Apply points both records at Q; else review
// neither, a restore      as P and not Q (IsRestore, PortableRestoreActiveQueue.cs)
// neither, P was named    left for review
// neither, P never was    applied; a relabel or a restored SAAR is left for review (AppliesWithoutRecord)
//
// A move left waiting is one of a Full Rescan run whose review is still open. Nothing has happened to it, so it gets no
// line, and the rest of the Commit takes its Document to be at P, as if no move waited:
// - the reference step has its receipt at P (WithoutLeftMoves), so the record there keeps P and is filled as usual. It
//   has none for a file that Archive recovery brings back: the record can name the place the file is missing from, or a
//   third one, and stays as it is;
// - an old copy of that Document is compared with the file at P (PlaceAfterCommit), and a copy that a stopped Commit
//   made at Q is removed;
// - a PDF unarchived from its ZIP waits as well (PublishUnarchivedPdfs).
// The next Commit decides the move again. When a Commit is sent again, a hold may have ended since the one that
// stopped. The records it published name P, and a cancel would be a line that Commit did not have, so the move waits.
// A move with no hold was cancelled in the map before that Commit wrote its records, so it is not met there.
//
// The records also decide about a file that was changed on the system folder. Its move was queued with the hash it had,
// and Sync may have recorded the changed file at Q since. The move is then done with the file as it is now
// (FollowsChangedFile). When it is left for review, that record goes back to P like the others (WithHashesOfChangedFile);
// at Q it would give a path with no file, or with another one.
internal sealed partial class PortableStorage
{
    // The size and time of the local and system-folder copies; without them a read checks the files themselves.
    private static void ForgetReceiptStamps(Dictionary<string, object> entry)
    {
        entry.Remove("sharedLength");
        entry.Remove("sharedLastWriteUtcTicks");
    }

    private enum RecordsRule
    {
        Apply,
        Review,
        Cancel,
        LeaveWaiting,
    }

    // The table above, also for the Full Rescan listings (StaysAtOldName). waits: asked only when it decides. reason:
    // that of a review, else null.
    private static RecordsRule RuleOfRecords(
        Dictionary<string, object> entry,
        bool sourceNamed,
        bool destinationNamed,
        Func<bool> waits,
        out string reason
    )
    {
        reason = null;
        if (!destinationNamed && (sourceNamed || IsRestore(entry)))
            return waits() ? RecordsRule.LeaveWaiting : RecordsRule.Cancel;
        if (sourceNamed && IsRestore(entry) && waits())
            return RecordsRule.LeaveWaiting;
        if (sourceNamed)
            reason = "records still name the old path";
        else if (!destinationNamed && MapFlag(entry, "shareMoveRecordsNamedSource"))
            reason = ShareMoveUnnamedReason;
        else if (!destinationNamed && !AppliesWithoutRecord(entry))
            reason = ShareMoveNeverNamedReason;
        return reason == null ? RecordsRule.Apply : RecordsRule.Review;
    }

    // Step 3a for one move. False when it is cancelled or left waiting, and so not part of this Commit. For a review
    // item.Reason is set. named: the paths in the records, made again when a record changes.
    // A request built before the queue (or before an archive took a free _N) may name an old name of this Document;
    // only this Document's own artifacts follow (PointRecordsAtMove).
    // A move that a stopped Commit did after it wrote its records (DoneEarlier) has its file at Q, and P may be gone: a
    // record at P does not cancel it, leave it waiting or turn it back. This Document's records follow the file to Q; a
    // record of another Document or of another file at P stays, and P is then left in place for it.
    private bool IsMoveOfRecords(
        ShareMovePlan plan,
        ShareMoveItem item,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        Func<Dictionary<string, object>, bool> waits,
        ref HashSet<string> named
    )
    {
        Dictionary<string, object> entry = item.Entry;
        if (!SettleRestoredNames(plan, item, sharedRoot, records, database, renamed, waits, ref named))
            return false;
        if (item.Reason != null)
            return true;
        bool sourceNamed = named.Contains(item.Source),
            destinationNamed = named.Contains(item.Destination);
        HashSet<string> identity = ShareMoveIdentity(entry, plan.Committed, item.Source);
        destinationNamed |= PointRecordsAtMove(records, plan.Committed, database, entry, named, renamed);
        if (sourceNamed && IsMoveIn(plan.DoneEarlier, entry))
        {
            item.Followed = FollowMoveOfStoppedCommit(sharedRoot, database, item, renamed, identity);
            destinationNamed |= item.Followed;
            sourceNamed = false;
            named = RecordPaths(database);
        }
        // The local copy is of the file before that change, so it does not stand in for it (MatchingLocalCopy).
        item.Updated = ArtifactsAt(database, item.Destination)
            .Select(artifact => MapField(artifact, "sha256"))
            .Any(hash => IsSha256(hash) && !identity.Contains(hash));
        switch (RuleOfRecords(entry, sourceNamed, destinationNamed, () => waits(entry), out item.Reason))
        {
            case RecordsRule.LeaveWaiting:
                plan.Left.Add(entry);
                return false;
            case RecordsRule.Cancel:
                RevertLedgerEntry(records, entry, null, null);
                plan.MapChanged = true;
                plan.Audit(
                    "move:" + item.Source,
                    "COMMIT FILE MOVE CANCELLED: "
                        + (sourceNamed ? ShareMoveStillNamed + item.Source : ShareMoveNotNamed + item.Destination),
                    item.MoveId
                );
                return false;
            default:
                return true;
        }
    }

    // The hash that a record at the move's new name gives, when the file at path has it (hash: its own), else null.
    private static string RecordedHashOf(
        ShareMoveItem item,
        Dictionary<string, object> database,
        string path,
        string hash
    )
    {
        return ArtifactsAt(database, item.Destination)
            .Select(artifact => MapField(artifact, "sha256"))
            .FirstOrDefault(recorded => IsSha256(recorded) && MatchesExpected(path, hash, recorded));
    }

    // For a file that does not have the expected hash any more: true when a record at its new name gives the one it has
    // now. The move and the receipt then have that hash, kept in the map before the records file is written, so a Commit
    // that stops and opening the system know the file as well. The local copy is of the file before the change; reads
    // check it against the receipt and do not use it.
    private static bool FollowsChangedFile(
        ShareMovePlan plan,
        ShareMoveItem item,
        Dictionary<string, object> database,
        string path,
        string hash
    )
    {
        string recorded = RecordedHashOf(item, database, path, hash);
        if (recorded == null || !SetHashesOfChangedFile(item.Entry, path, hash, recorded))
            return false;
        item.Expected = recorded.ToLowerInvariant();
        plan.MapChanged = true;
        return true;
    }

    // hash: that of the changed file at path. recorded: the one that its record gives, which can be that of the PDF in it.
    // False, with nothing changed, for a ZIP that is no evidence.
    private static bool SetHashesOfChangedFile(
        Dictionary<string, object> entry,
        string path,
        string hash,
        string recorded
    )
    {
        if (entry.ContainsKey("publishedSha256"))
        {
            string pdf;
            try
            {
                pdf = EvidencePdfSha256(path);
            }
            catch (InvalidOperationException)
            {
                // A ZIP without exactly one PDF is no evidence: left for review as changed.
                return false;
            }
            entry["pdfSha256"] = pdf.ToLowerInvariant();
            entry["publishedSha256"] = hash;
        }
        entry["sha256"] = hash;
        entry["shareMoveSha256"] = recorded.ToLowerInvariant();
        ForgetReceiptStamps(entry);
        foreach (
            string field in new[] { "localLength", "localLastWriteUtcTicks", ShareMoveLengthField, ShareMoveTicksField }
        )
            entry.Remove(field);
        return true;
    }

    // When the system is opened (SettleCommittedMoves): the hashes that identify an entry's Document. waiting: its move
    // waits. The ledger holds the new name of that move, so a record there in this computer's working records is the
    // Document's, also when Sync recorded a changed file. When the records in the system folder (shared) have the same
    // record and the file there has its hash, another operator made the move with the changed file, and the entry gets
    // that hash. The move stays as it is while a file or the records cannot be read.
    private HashSet<string> IdentityAtOpen(
        string systemId,
        Dictionary<string, object> entry,
        Dictionary<string, object> before,
        Dictionary<string, object> shared,
        bool waiting
    )
    {
        string name = MapField(entry, "destination"),
            source = waiting ? MapField(entry, "shareSource") : name;
        HashSet<string> identity = ShareMoveIdentity(entry, before, source);
        if (
            !waiting
            || before == null
            || ArtifactsAt(before, name).Any()
            || !ArtifactsAt(shared, name).Any()
            || NamesOwnFile(shared, name, identity)
        )
            return identity;
        try
        {
            string path = SafeRelativePath(Root(systemId), name);
            Dictionary<string, object> working = ReadLocalWorkspaceDatabase(LocalWorkspaceRoot(systemId));
            string[] given = ArtifactsAt(working, name).Select(artifact => MapField(artifact, "sha256")).ToArray();
            string hash = ShareFileExists(Root(systemId), path) ? ShareHash(path) : null,
                recorded = hash == null
                    ? null
                    : ArtifactsAt(shared, name)
                        .Select(artifact => MapField(artifact, "sha256"))
                        .FirstOrDefault(value =>
                            IsSha256(value)
                            && given.Contains(value, StringComparer.OrdinalIgnoreCase)
                            && MatchesExpected(path, hash, value)
                        );
            if (recorded != null && SetHashesOfChangedFile(entry, path, hash, recorded))
                return ShareMoveIdentity(entry, before, source);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
        }
        return identity;
    }

    // For a move left for review, or one that this Commit leaves so: the Document's hashes, with those that only a record
    // at name, a name the move did not get, gives: Sync recorded the changed file there, and the file at the old name
    // cannot be read, or was changed again. Without those of a record in the last committed records, which is another
    // Document's, and of one whose file is there. None are added when another file of this computer has the name or
    // waits for it, or when the file there cannot be read now.
    private static HashSet<string> WithHashesOfChangedFile(
        ShareMovePlan plan,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, object> entry,
        string name,
        HashSet<string> identity
    )
    {
        string[] given = ArtifactsAt(database, name)
            .Select(artifact => MapField(artifact, "sha256"))
            .Where(hash => IsSha256(hash) && !identity.Contains(hash))
            .ToArray();
        if (
            given.Length == 0
            || plan.Committed == null
            || records.Values.Any(item =>
                item != entry && SamePath(WithoutZip(MapField(item, "destination")), WithoutZip(name))
            )
            || NamesWithZip(WithoutZip(name))
                .Select(path => RecordedPathUnder(plan.LocalRoot, path))
                .Any(path => path != null && File.Exists(path))
        )
            return identity;
        given = given
            .Except(
                ArtifactsAt(plan.Committed, name).Select(artifact => MapField(artifact, "sha256")),
                StringComparer.OrdinalIgnoreCase
            )
            .ToArray();
        string there = given.Length == 0 ? null : RecordedPathUnder(sharedRoot, name);
        try
        {
            if (there != null && ShareFileExists(sharedRoot, there))
            {
                string hash = ShareHash(there);
                given = given.Where(recorded => !MatchesExpected(there, hash, recorded)).ToArray();
            }
        }
        catch (InvalidDataException)
        {
            // Larger than any Document may be: not a file that a record gives.
        }
        catch (Exception error)
        {
            if (!IsPerFileShareError(error))
                throw;
            return identity;
        }
        return new HashSet<string>(identity.Concat(given), StringComparer.OrdinalIgnoreCase);
    }

    // For Try Again and Keep Where It Is on a move left for review (review), whose file is at key: the Document's hashes,
    // with that of a changed file whose record this computer's working records have at key, or at a name the move did not
    // get. The last committed records may still give the hash the file had before, as after a Commit that stopped.
    private HashSet<string> IdentityOfReviewed(
        string systemId,
        Dictionary<string, object> entry,
        Dictionary<string, object> committed,
        string key,
        Dictionary<string, object> review
    )
    {
        HashSet<string> identity = ShareMoveIdentity(entry, committed, key);
        string workspaceRoot = LocalWorkspaceRoot(systemId);
        Dictionary<string, object> working;
        try
        {
            working = ReadLocalWorkspaceDatabase(workspaceRoot);
        }
        catch (Exception)
        {
            return identity;
        }
        if (!NamesOwnFile(working, key, identity))
            identity.UnionWith(
                ArtifactsAt(working, key).Select(artifact => MapField(artifact, "sha256")).Where(IsSha256)
            );
        var plan = new ShareMovePlan { Committed = committed, LocalRoot = workspaceRoot };
        var records = ReadLocalEvidenceMap(systemId);
        records.Remove(key);
        try
        {
            foreach (string name in ReviewedNames(review))
                identity = WithHashesOfChangedFile(plan, Root(systemId), records, working, null, name, identity);
        }
        catch (IOException)
        {
            // The system folder cannot be read now: Commit decides then.
        }
        return identity;
    }

    // The copy of a changed file that the stopped Commit of another computer made at the new name (hash: what that name
    // holds): a record gives its hash there, and the old name still has the same bytes.
    private static bool IsCopyOfChangedFile(
        string sharedRoot,
        ShareMoveItem item,
        Dictionary<string, object> database,
        string destination,
        string hash
    )
    {
        string source = SafeRelativePath(sharedRoot, item.Source);
        return RecordedHashOf(item, database, destination, hash) != null
            && ShareFileExists(sharedRoot, source)
            && SamePath(ShareHash(source), hash);
    }

    // The local evidence map as the rest of the Commit sees it: a move left waiting is not there, and its entry is back
    // at P. The same map when none was left. For reading only: the entries of the moves are copies. restores: false
    // leaves out the file that Archive recovery brings back.
    private static Dictionary<string, Dictionary<string, object>> WithoutLeftMoves(
        ShareMovePlan plan,
        Dictionary<string, Dictionary<string, object>> records,
        bool restores = true
    )
    {
        if (plan.Left.Count == 0)
            return records;
        var view = new Dictionary<string, Dictionary<string, object>>(records, StringComparer.OrdinalIgnoreCase);
        foreach (Dictionary<string, object> entry in plan.Left)
            if (!restores && (IsRestore(entry) || entry.ContainsKey(ShareMoveRestoredField)))
                view.Remove(MapField(entry, "destination"));
            else
                RevertLedgerEntry(view, new Dictionary<string, object>(entry), null, null);
        return view;
    }

    // Where the Document of an entry is once this Commit has done its moves.
    private static string PlaceAfterCommit(ShareMovePlan plan, Dictionary<string, object> entry)
    {
        return MapField(entry, plan.Left.Contains(entry) ? "shareSource" : "destination");
    }
}
