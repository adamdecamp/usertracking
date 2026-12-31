using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// The hold on the file moves of a Full Rescan run (local-first PR 9d and 9e). Between the scan and Apply the records
// still name each file at its old name, so a Commit in that time would cancel the run's moves under the open review. A
// move that the run queues for a recorded file therefore carries the run's token (shareMoveHeld in the ledger, map
// version 4), and Commit leaves it waiting while its hold is live (PortableShareMovesPlanRules.cs). RunHold sets it
// (PortableShareMovesRun.cs). Before the review is saved no hold is live: a Commit cannot start while a Sync runs, nor
// a Sync while a Commit runs, so a Commit in that time comes after a Sync that stopped, and no review will ask for the
// moves.
//
// The launcher owns the hold. A hold is live when the entry's token is the one in the run file and the saved Sync review
// can be read and is at most 7 days old, as the page reopens it (app/application/last-results.ts). The review and the
// run file go together (EndSyncRun): when the page clears the review, when it cannot be read, and when a daily Sync
// starts. No entry is changed then; a token that is no longer in the run file means nothing.
//
// Both files are in the local copy. Nothing here writes the system folder; ConfirmMove asks it for one file.
internal sealed partial class PortableStorage
{
    private const string ShareMoveHeldField = "shareMoveHeld";
    private const string ShareMoveSettledLine = "FILE MOVE CANCELLED BEFORE FULL RESCAN: ";
    private const string SyncRunFilename = "sync-run.json.dpapi";
    private const long SyncRunLimit = 4L * 1024;
    private static readonly TimeSpan SyncReviewLifetime = TimeSpan.FromDays(7);

    // The page's clock can be a little ahead of this one.
    private static readonly TimeSpan SyncReviewClockSkew = TimeSpan.FromMinutes(5);

    private static string SyncRunPath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, SyncRunFilename);
    }

    // The token of the run that is open, made when there is none. A run file that is damaged is replaced: the holds of
    // that run end.
    private string SyncRunToken(string systemId)
    {
        lock (RootLock(systemId))
        {
            string path = SyncRunPath(LocalWorkspaceRoot(systemId)),
                token = ReadSyncRunToken(path);
            if (token != null)
                return token;
            token = Guid.NewGuid().ToString("D");
            WriteProtectedLocalJson(
                path,
                "sync-run",
                json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "token", token },
                        { "startedUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                    }
                )
            );
            return token;
        }
    }

    // Null when there is no run file or it is damaged. One that is only locked is an error.
    private string ReadSyncRunToken(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            string token = MapField(
                ObjectDictionary(json.DeserializeObject(ReadProtectedLocalJson(path, "sync-run", SyncRunLimit))),
                "token"
            );
            return IsRunToken(token) ? token : null;
        }
        catch (IOException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsRunToken(string value)
    {
        Guid token;
        return Guid.TryParseExact(value, "D", out token);
    }

    // The one place where a run and its holds end: the saved Sync review goes, then the run file. When the review cannot
    // be removed neither goes, and the error says so: a new run must not start while an older review could hold its
    // moves.
    private void EndSyncRun(string systemId)
    {
        lock (RootLock(systemId))
        {
            string workspaceRoot = LocalWorkspaceRoot(systemId);
            File.Delete(LastResultPath(workspaceRoot, "sync"));
            File.Delete(SyncRunPath(workspaceRoot));
        }
    }

    // For a saved review that cannot be read. When it cannot be removed either, that is tried again the next time.
    private void TryEndSyncRun(string systemId)
    {
        try
        {
            EndSyncRun(systemId);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // For one Commit: whether the hold of an entry is live. The files are read once, and only when an entry has a hold.
    // While one of them is only locked every hold counts as live: a move left waiting is always safe, and the next
    // Commit decides it.
    private Func<Dictionary<string, object>, bool> LiveHolds(string systemId)
    {
        bool unknown = false;
        var live = new Lazy<string>(() =>
        {
            try
            {
                return LiveSyncRunToken(systemId);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            unknown = true;
            return null;
        });
        return entry =>
        {
            string held = MapField(entry, ShareMoveHeldField);
            return held != null && (SamePath(held, live.Value) || unknown);
        };
    }

    // The token of the run whose saved review can still be applied, else null.
    private string LiveSyncRunToken(string systemId)
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId),
            review = LastResultPath(workspaceRoot, "sync"),
            token = File.Exists(review) ? ReadSyncRunToken(SyncRunPath(workspaceRoot)) : null;
        if (token == null)
            return null;
        try
        {
            Dictionary<string, object> saved = ObjectDictionary(
                json.DeserializeObject(ReadProtectedLocalJson(review, "last-results-sync", LastResultLimit))
            );
            ValidateLastResult(saved, systemId, "sync");
            TimeSpan age =
                DateTime.UtcNow
                - DateTime
                    .Parse(MapField(saved, "savedAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                    .ToUniversalTime();
            return age <= SyncReviewLifetime && age >= -SyncReviewClockSkew ? token : null;
        }
        catch (IOException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // For ValidateShareMoveEntry, as ValidateShareMoveStamp: an older release that turns a move back leaves the field on
    // an entry with no waiting move, where it is dropped.
    private static void ValidateShareMoveHold(Dictionary<string, object> item, bool waiting)
    {
        if (!waiting)
            item.Remove(ShareMoveHeldField);
        else if (item.ContainsKey(ShareMoveHeldField) && !IsRunToken(item[ShareMoveHeldField] as string))
            throw InvalidShareMove("file move");
    }

    // The settle step (local-first PR 9f), before the first listing of a Full Rescan: Archive recovery and the Sync
    // pipeline. A waiting move whose file this computer's working records still name at its old name P, and not at its
    // new name Q, was left by a run that stopped or whose review was dropped, or by a change that was never saved. The
    // listings show the file of a waiting move at Q, so the run would not ask for the move again, would not hold it, and
    // a Commit with its review open would cancel it under that review. So it is cancelled here, as Commit cancels it,
    // with one line that is kept and appended at the next Commit (PortableShareMovesAudit.cs). The run lists the file
    // at P and asks again.
    //
    // A restore of Archive recovery is cancelled here also when they name neither name: it was made for a record that
    // was never saved (IsRestore), and the run finds the file in the Archive again.
    //
    // One that the run gave another name, which the records did not get, goes back to the name they give
    // (PortableRestoreActiveNames.cs), with one line, and the next Commit makes it. When another file of this computer
    // has that name by now, the move stays as it is and the next Commit leaves it for review.
    //
    // Left as they are: a move whose records name Q or both names, or neither (a file no record names, a Rework, a
    // relabel that Apply left out of the records: Commit decides those, and they are listed at Q); a move that a
    // stopped Commit did after it wrote its records, whose file is at Q, unless newer records take it back
    // (TakeBackMovesOfNewerRecords); and a move with the token of the run that is open. The page ends the run before it
    // starts a Full Rescan (EndSyncRun), so that token is of this run. A move left for review does not wait.
    //
    // organization: the one organization that the Full Rescan covers, else null or empty. Only a move from or to its
    // folder is then cancelled: the run lists no other folder, so it could not ask for another move again. The others
    // wait as before, and the next Commit, or a Full Rescan that covers them, cancels them.
    //
    // Local reads and writes only, but for a move that a stopped Commit did: whether newer records take it back is
    // asked of the system folder (the checksum of the records file, then the old file). When the working records, the
    // journal of a stopped Commit or the kept lines cannot be read, nothing is cancelled and the error stops the Full
    // Rescan.
    private void SettleMovesBeforeFullRescan(string systemId, string organization)
    {
        if (!String.IsNullOrWhiteSpace(organization))
            organization = ValidOrganizationName(organization);
        lock (RootLock(systemId))
        {
            var records = ReadLocalEvidenceMap(systemId);
            if (!records.Values.Any(HasPendingShareMove))
                return;
            string workspaceRoot = LocalWorkspaceRoot(systemId),
                run = ReadSyncRunToken(SyncRunPath(workspaceRoot));
            Dictionary<string, object> working = ReadLocalWorkspaceDatabase(workspaceRoot);
            List<Dictionary<string, object>> stopped = PreviousJournalMoves(workspaceRoot);
            TakeBackMovesForListing(systemId, stopped, ReadLocalEvidenceMap(systemId));
            HashSet<string> named = RecordPaths(working),
                done = CommittedMoveMarkers(stopped);
            List<Dictionary<string, object>> earlier = records
                .Values.Where(entry =>
                    HasPendingShareMove(entry)
                    && (
                        PathInOrganizationScope(MapField(entry, "shareSource"), organization)
                        || PathInOrganizationScope(MapField(entry, "destination"), organization)
                    )
                    && !IsMoveIn(done, entry)
                    && (run == null || !SamePath(MapField(entry, ShareMoveHeldField), run))
                )
                .ToList();
            List<ShareMoveAuditLine> changed = TakeBackLeftoverNames(records, working, named, earlier);
            List<Dictionary<string, object>> leftover = earlier
                .Where(entry => SettledReason(named, entry) != null)
                .ToList();
            if (leftover.Count + changed.Count == 0)
                return;
            // As DropLinesOfCancelledMove: a line that such a move was cancelled or left for review is of an outcome
            // that was not made final, also the line of this step when it stopped before its map write.
            var moves = new HashSet<string>(leftover.Select(entry => MapField(entry, "shareMoveId")));
            List<ShareMoveAuditLine> lines = ReadShareMoveAudit(workspaceRoot);
            lines.RemoveAll(line => changed.Any(item => item.Key == line.Key));
            lines.AddRange(changed);
            lines.RemoveAll(line =>
                line.Move != null
                && moves.Contains(line.Move)
                && !IsRetriedReviewLine(line)
                && !line.Line.StartsWith(ShareMoveDoneLine, StringComparison.Ordinal)
            );
            foreach (Dictionary<string, object> entry in leftover)
            {
                string source = MapField(entry, "shareSource");
                lines.Add(
                    NewShareMoveAuditLine(
                        "move:" + source,
                        ShareMoveSettledLine + SettledReason(named, entry),
                        MapField(entry, "shareMoveId")
                    )
                );
                RevertLedgerEntry(records, entry, null, null);
            }
            WriteShareMoveAudit(workspaceRoot, lines);
            FailAfter("settle-lines-kept");
            WriteLocalEvidenceMap(systemId, records);
        }
    }

    // confirm-move, an item of the evidence batch: whether anything stands behind a path that Apply is about to record
    // and that the review got from the answer of a queued move. A move that waits has the name, or this computer knows a
    // file by it, or, for a name it does not know, the system folder has a file there (one existence check). The name a
    // move left for review did not get is not confirmed: a file there is another one. Nor is a name that a finished move
    // gave up at Commit because another file had it (PortableShareMovesNames.cs).
    private string ConfirmMove(string systemId, string relative)
    {
        string path = (relative ?? "").Replace('\\', '/');
        lock (RootLock(systemId))
        {
            var records = ReadLocalEvidenceMap(systemId);
            bool confirmed =
                records.ContainsKey(path)
                || WaitingMoveAt(systemId, records, path) != null
                || HasNewLocalFile(systemId, records, path)
                || (
                    !records.Values.Any(entry => WasToGet(entry, path))
                    && HasFileAt(Root(systemId), path)
                    && !ReadShareMoveNames(LocalWorkspaceRoot(systemId))
                        .Any(name => !name.Moved && SamePath(name.From, path) && !SamePath(name.To, path))
                );
            return json.Serialize(new Dictionary<string, object> { { "path", path }, { "confirmed", confirmed } });
        }
    }
}
