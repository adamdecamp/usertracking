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
// neither, P was named    left for review
// neither, P never was    applied; a relabel or a restored SAAR is left for review (AppliesWithoutRecord)
//
// A move left waiting is one of a Full Rescan run whose review is still open. Nothing has happened to it, so it gets no
// line, and the rest of the Commit takes its Document to be at P, as if no move waited:
// - the reference step has its receipt at P (WithoutLeftMoves), so the record there keeps P and is filled as usual;
// - an old copy of that Document is compared with the file at P (PlaceAfterCommit), and a copy that a stopped Commit
//   made at Q is removed;
// - a PDF unarchived from its ZIP waits as well (PublishUnarchivedPdfs).
// The next Commit decides the move again. When a Commit is sent again, a hold may have ended since the one that
// stopped. The records it published name P, and a cancel would be a line that Commit did not have, so the move waits.
// A move with no hold was cancelled in the map before that Commit wrote its records, so it is not met there.
internal sealed partial class PortableStorage
{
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
        if (sourceNamed && !destinationNamed)
            return waits() ? RecordsRule.LeaveWaiting : RecordsRule.Cancel;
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
                    "COMMIT FILE MOVE CANCELLED: records still name " + item.Source,
                    item.MoveId
                );
                return false;
            default:
                return true;
        }
    }

    // The local evidence map as the rest of the Commit sees it: a move left waiting is not there, and its entry is back
    // at P. The same map when none was left. For reading only: the entries of the moves are copies.
    private static Dictionary<string, Dictionary<string, object>> WithoutLeftMoves(
        ShareMovePlan plan,
        Dictionary<string, Dictionary<string, object>> records
    )
    {
        if (plan.Left.Count == 0)
            return records;
        var view = new Dictionary<string, Dictionary<string, object>>(records, StringComparer.OrdinalIgnoreCase);
        foreach (Dictionary<string, object> entry in plan.Left)
            RevertLedgerEntry(view, new Dictionary<string, object>(entry), null, null);
        return view;
    }

    // Where the Document of an entry is once this Commit has done its moves.
    private static string PlaceAfterCommit(ShareMovePlan plan, Dictionary<string, object> entry)
    {
        return MapField(entry, plan.Left.Contains(entry) ? "shareSource" : "destination");
    }
}
