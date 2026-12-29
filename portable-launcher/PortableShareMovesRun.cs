using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A move that a Full Rescan run asks for (local-first PR 9e): the scan's automatic steps, and the Clean Up and Apply
// that follow it. The request carries the run flag (fullRescan=1, or fullRescanRun on a batch item). It is queued in
// the ledger like any other move (PortableShareMoves.cs) and nothing on the system folder changes before Commit. The
// flag only adds this:
// - the new name is looked up on the system folder before an organize, a rename or a relabel is queued
//   (IsNameTakenInRun), so a clash shows in the Sync review and not at Commit;
// - a file with no recorded hash is hashed from the copy the scan staged on this computer, when that copy is of the
//   file as it is now (StagedCopy), so it is not read from the system folder again;
// - the move of a file that the records name is held while the run's review is open (RunHold, PortableSyncRun.cs).
// Try Again, Rework and a move chained onto a waiting one set no hold; a chained move keeps the one it has.
// - an organize or a rename is refused for a file that the records name while a move of it waits that this run does not
//   hold (RefuseRunMoveOfEarlierMove).
//
// A file that the ledger cannot hold is still moved at once in a run, as before: one outside Organizations/ (an older
// layout), or one in a folder there whose name is not an organization's (MovesAtOnceInRun). Such a move never gets a
// name that the ledger holds (LocalNameTaken, LedgerNamesHeld).
//
// A Full Rescan starts while moves wait (local-first PR 9f). The moves that an earlier run left with the records still
// at the old names are cancelled first, so the run finds those files where they are and asks again
// (SettleMovesBeforeFullRescan, PortableSyncRun.cs).
internal sealed partial class PortableStorage
{
    private const string EarlierMoveRefusal =
        "An earlier move of this file still waits for Commit. Commit first, then run Sync again.";

    // The hold for the move of a file that the records name (recorded), else null.
    private string RunHold(string systemId, bool fullRescanRun, bool recorded)
    {
        return fullRescanRun && recorded ? SyncRunToken(systemId) : null;
    }

    // Before a run chains an organize or a rename onto a waiting move (entry), or cancels that move. A move that waits
    // from before the run and that the records follow (the settle step leaves it, PortableSyncRun.cs) has no hold of
    // this run, and a chained move sets none. A Commit with the run's review open would do the chained move and point
    // the records at its new name before that review is applied or dropped. So the run leaves the file where the
    // earlier move puts it, and says so for that file. Not refused: a move that this run holds, and one of a file that
    // no record names, which Commit does whatever the review says. Records that cannot be read may name the file.
    private void RefuseRunMoveOfEarlierMove(string systemId, Dictionary<string, object> entry, bool fullRescanRun)
    {
        if (!fullRescanRun || !HasPendingShareMove(entry))
            return;
        string workspace = LocalWorkspaceRoot(systemId),
            held = MapField(entry, ShareMoveHeldField);
        if (held != null && SamePath(held, ReadSyncRunToken(SyncRunPath(workspace))))
            return;
        bool recorded;
        try
        {
            HashSet<string> named = RecordPaths(ReadLocalWorkspaceDatabase(workspace));
            recorded = new[] { MapField(entry, "destination"), MapField(entry, "shareSource") }
                .Concat(Aliases(entry))
                .Any(named.Contains);
        }
        catch (Exception)
        {
            recorded = true;
        }
        if (recorded)
            throw new InvalidDataException(EarlierMoveRefusal);
    }

    // Commit keeps its receipts by organization, so it could not apply the move of such a file.
    private static bool MovesAtOnceInRun(bool fullRescanRun, string source)
    {
        return fullRescanRun && !IsInOrganizationFolder(source);
    }

    // One lookup. The copy that a stopped Commit of this computer left at the name is not another file: Commit uses it
    // for the move when it is the same file, or leaves the move for review.
    private bool IsNameTakenInRun(string systemId, string relative)
    {
        string path = RecordedPathUnder(Root(systemId), relative);
        if (path == null)
            return false;
        return File.Exists(path)
            && !MovesOfStoppedCommit(LocalWorkspaceRoot(systemId))
                .Any(move => !MapFlag(move, "committed") && SamePath(MapField(move, "destination"), relative));
    }

    // The bytes that the scan staged of source, when the file still has the size and time it had then (stamp) and, with
    // validate, they are valid evidence. Null when there are none: the file itself is then read, and answers.
    private byte[] StagedCopy(string systemId, string source, string path, ShareMoveStamp stamp, bool validate)
    {
        try
        {
            string staged = StagedEvidencePath(
                Root(systemId),
                source,
                stamp.Length,
                new DateTimeOffset(new DateTime(stamp.Ticks, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                Path.GetExtension(path)
            );
            var info = new FileInfo(staged);
            if (!info.Exists || info.Length != stamp.Length || info.Length > EvidenceLimit)
                return null;
            byte[] bytes = File.ReadAllBytes(staged);
            string error;
            return !validate || TryValidateEvidenceBytes(bytes, path, out error) ? bytes : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // For an archive or a Rework that is made at once, which take the next free number: whether the ledger holds the
    // name of a path on the system folder. Null when it holds none.
    private Func<string, bool> LedgerNamesHeld(string systemId, string root)
    {
        var records = ReadLocalEvidenceMap(systemId);
        if (!records.Values.Any(HasShareLedgerFields))
            return null;
        return path => IsLedgerOccupied(records, Relative(root, path).Replace(Path.DirectorySeparatorChar, '/'));
    }

    // Local count of waiting moves: the protected status record, or the map when the record does not know it.
    private int PendingShareMoveCount(string systemId)
    {
        LocalWorkspaceState state = ReadLocalWorkspaceState(LocalWorkspaceRoot(systemId));
        if (state != null && state.PendingEvidenceCount >= 0 && state.PendingMoveCount >= 0)
            return state.PendingMoveCount;
        return ReadLocalEvidenceMap(systemId).Values.Count(HasPendingShareMove);
    }
}
