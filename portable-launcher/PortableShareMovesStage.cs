using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// Commit's move copies (step 5) and review items (step 6), planned in PortableShareMovesCommit.cs: the journal with
// every final name, each copy verified by hash before the records file, and a move that cannot be done turned back to
// P in the records and the map. Old copies are removed after the records file (PortableShareMovesRetire.cs).
//
// A known limit of step 6, for a move that Commit applies with no record. A Commit of this computer wrote a record
// at the new name and stopped, the file there was replaced by hand, and the system was opened. The next Commit leaves
// the move for review and takes that record back to the old name, because the journal lists the move as done. When it
// stops too, after its own journal and before the records file, that list is gone: the Commit after it leaves the
// record at the new name, with the file that is there now, and a review line kept before that stop may still say that
// the records keep the old name. No file is changed or removed; the operator can point the record back again.
internal sealed partial class PortableStorage
{
    private static bool IsPerFileShareError(Exception error)
    {
        if (error is UnauthorizedAccessException)
            return true;
        int code = error.HResult & 0xFFFF;
        // ERROR_ACCESS_DENIED (5), ERROR_SHARING_VIOLATION (32) and ERROR_LOCK_VIOLATION (33).
        return error is IOException && (code == 5 || code == 32 || code == 33);
    }

    // committed: the records file in the system folder already holds this Commit's records, so no later Commit may take
    // these copies for leftovers. A move that an earlier Commit did keeps that mark when the same Commit is sent again,
    // whatever this one reaches: it may stop as well, and the old file can be gone already.
    private static object[] ShareMoveJournal(ShareMovePlan plan, bool committed)
    {
        if (plan == null || !plan.Active)
            return null;
        return plan
            .Moves.Select(item =>
                (object)
                    new Dictionary<string, object>
                    {
                        { "operationKey", ShareMoveOperationKey(item) },
                        { "moveId", item.MoveId },
                        { "source", item.Source },
                        { "destination", item.Destination },
                        { "sha256", item.Sha256 },
                        { "mode", item.Uploaded ? "upload-local" : "server-copy" },
                        { "sourceLength", item.SourceLength },
                        { "sourceTicks", item.SourceTicks },
                        {
                            "committed",
                            committed || plan.DoneEarlier.Contains(ShareMoveMarker(item.MoveId, item.Destination))
                        },
                        { "orphanCandidate", false },
                    }
            )
            .Concat(plan.Orphans.Cast<object>())
            .ToArray();
    }

    private static string ShareMoveOperationKey(ShareMoveItem item)
    {
        return Sha256("share-move-v1\n" + item.MoveId + "\n" + item.Destination.ToUpperInvariant());
    }

    // Step 5: the journal with every final name first, then the copies. Copies run only on an unchanged base.
    private void StageShareMoves(
        ShareMovePlan plan,
        string sharedRoot,
        string workspaceRoot,
        string baseSharedSha256,
        bool baseCurrent,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        List<PublicationEvidence> staged,
        Dictionary<string, string> renamed,
        PublicationHashCache hashCache,
        Action requireLease
    )
    {
        if (!plan.Active)
            return;
        if (!baseCurrent)
        {
            // A re-run after the records file was written finds every copy in place and every review already made;
            // anything else is a moved base. Nothing was changed yet: not the journal, the map or the local records.
            if (plan.Reviews.Count > 0 || plan.AuditLines.Count > 0 || plan.Moves.Any(item => item.Mode != "copied"))
                throw PublicationBaseMoved(
                    "The records file in the system folder changed during this session. No local records were committed. Reopen the system and reconcile the newer records in the system folder before retrying."
                );
            return;
        }
        // Written again before a copy goes to a name planned again during the copy, so every copy is journaled first.
        Action journal = () =>
            WritePublicationJournal(
                workspaceRoot,
                "moves-staging",
                baseSharedSha256,
                "",
                staged,
                0,
                null,
                ShareMoveJournal(plan, false)
            );
        journal();
        FailAfter("moves-staging");
        RemoveOrphanCopies(plan, sharedRoot, records, RecordPaths(database), plan.Committed, requireLease);
        int done = 0,
            total = plan.Moves.Count(item => item.Mode != "copied");
        foreach (ShareMoveItem item in plan.Moves.Where(item => item.Mode != "copied").ToArray())
        {
            requireLease();
            if (BeforeShareMoveCopyForTests != null)
                BeforeShareMoveCopyForTests(item.Destination);
            try
            {
                CopyShareMove(
                    plan,
                    item,
                    sharedRoot,
                    workspaceRoot,
                    records,
                    database,
                    staged,
                    renamed,
                    hashCache,
                    journal
                );
            }
            catch (PublicationLeaseLostException)
            {
                throw;
            }
            catch (Exception error)
            {
                if (!IsShareMoveReviewError(plan.SystemId, error))
                    throw;
                item.Reason = "could not be copied on the system folder: " + ShareMoveErrorText(error);
            }
            if (item.Reason != null)
            {
                plan.Moves.Remove(item);
                plan.Reviews.Add(item);
            }
            done++;
            WriteLiveProgress(workspaceRoot, "move-copy", "", done, total, Path.GetFileName(item.Destination));
            FailAfter("move-copy");
        }
    }

    // An orphan is a copy an earlier run made for a move that no longer exists. One that could not be removed is carried
    // forward to the next journal. committed: the records in the system folder. A Commit that finds its records already
    // there changes nothing before it knows that, so it does this with the old copies (RetireShareMoves).
    private void RemoveOrphanCopies(
        ShareMovePlan plan,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        HashSet<string> named,
        Dictionary<string, object> committed,
        Action requireLease
    )
    {
        foreach (Dictionary<string, object> orphan in plan.Orphans.ToArray())
        {
            requireLease();
            if (IsRedundantCopy(orphan, sharedRoot, named, WithoutLeftMoves(plan, records), committed))
            {
                string path = SafeRelativePath(sharedRoot, MapField(orphan, "destination"));
                TryDelete(path);
                if (File.Exists(path))
                    continue;
            }
            plan.Orphans.Remove(orphan);
        }
    }

    // True only when the copy is proven not needed: nothing names it (records, ledger, receipt), it holds the bytes the
    // earlier run wrote, and the file it was copied from is still there with the same bytes. The receipt that run kept
    // for the copy itself (HasOwnReceipt) does not count while the records in the system folder (committed) do not name
    // it. When any of this cannot be read, the copy is kept; so it is with damaged receipts and none of its own.
    private bool IsRedundantCopy(
        Dictionary<string, object> orphan,
        string sharedRoot,
        HashSet<string> named,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> committed
    )
    {
        string relative = MapField(orphan, "destination");
        if (named.Contains(relative) || records.ContainsKey(relative) || IsLedgerOccupied(records, relative))
            return false;
        if (HasOwnReceipt(sharedRoot, orphan))
            return committed != null
                && !RecordPaths(committed).Contains(relative)
                && IsCopyOfPresentFile(orphan, sharedRoot);
        var damaged = new List<string>();
        Dictionary<string, Dictionary<string, object>> receipts;
        Dictionary<string, object> receipt;
        if (
            !ReceiptListIsWhole(sharedRoot)
            || (receipts = LoadPublishedEvidence(sharedRoot, PublicationOrganization(relative), damaged)) == null
            || damaged.Count > 0
        )
            return false;
        if (
            receipts.TryGetValue(relative, out receipt)
            && (
                MapField(receipt, "operationKey") != MapField(orphan, "operationKey")
                || committed == null
                || RecordPaths(committed).Contains(relative)
            )
        )
            return false;
        return IsCopyOfPresentFile(orphan, sharedRoot);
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

    // The copy a stopped Commit made for this move under a free archive name (start + _N) and did not record: it is still
    // there with the bytes the journal lists, and nothing else has the name. Null when there is none.
    private static string EarlierArchiveCopy(
        string sharedRoot,
        List<Dictionary<string, object>> earlier,
        string start,
        string extension,
        HashSet<string> taken
    )
    {
        var numbered = new Regex(
            "^" + Regex.Escape(start) + "_[0-9]+" + Regex.Escape(extension) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
        );
        foreach (Dictionary<string, object> move in earlier ?? new List<Dictionary<string, object>>())
        {
            string relative = MapField(move, "destination");
            if (relative == null || !numbered.IsMatch(relative) || taken.Contains(relative))
                continue;
            string path = SafeRelativePath(sharedRoot, relative);
            if (ShareFileExists(sharedRoot, path) && SamePath(ShareHash(path), MapField(move, "sha256")))
                return relative;
        }
        return null;
    }

    private void CopyShareMove(
        ShareMovePlan plan,
        ShareMoveItem item,
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        List<PublicationEvidence> staged,
        Dictionary<string, string> renamed,
        PublicationHashCache hashCache,
        Action journal
    )
    {
        string destination = SafeRelativePath(sharedRoot, item.Destination);
        // A relabel into an organization gets its document-type folders, as the relabel route made them before PR 8d;
        // so does one whose file was reworked since (PortableShareMovesRework.cs).
        if (
            item.Action == "relabel"
            || (item.Action == "rework" && !SameOrganizationFolder(item.Source, item.Destination))
        )
        {
            string organization = item.Destination.Split('/')[1];
            EnsureOrganizationDocumentFolders(
                SafeRelativePath(sharedRoot, "Organizations/" + organization),
                organization
            );
        }
        if (item.Mode == "upload-local")
        {
            TransferPublicationEvidence(
                new PublicationEvidence
                {
                    Source = item.LocalCopy,
                    Destination = destination,
                    Relative = item.Destination,
                    SourceSha256 = item.Sha256,
                    Sha256 = item.Sha256,
                },
                hashCache
            );
            return;
        }
        RequireRoomToCopy(destination, CommitMoveNameLength);
        string folder = Path.GetDirectoryName(destination),
            temporary = Path.Combine(folder, ".isut-move-" + Guid.NewGuid().ToString("N") + ".tmp");
        Directory.CreateDirectory(folder);
        try
        {
            // A server-side copy where the file server offers one; the copy is then read once to verify it.
            File.Copy(SafeRelativePath(sharedRoot, item.Source), temporary);
            if (!String.Equals(ShareHash(temporary), item.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                item.Reason = "changed on the system folder";
                return;
            }
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Never overwrites: a name another file took meanwhile is planned again once.
                    File.Move(temporary, destination);
                    return;
                }
                catch (IOException)
                {
                    if (!File.Exists(destination))
                        throw;
                }
                if (String.Equals(ShareHash(destination), item.Sha256, StringComparison.OrdinalIgnoreCase))
                    return;
                if (item.Action != "archive" || attempt > 0)
                {
                    item.Reason = ShareMoveNameTakenReason;
                    return;
                }
                if (
                    !ReserveArchiveName(plan, item, sharedRoot, workspaceRoot, records, database, staged, renamed, null)
                )
                    return;
                destination = SafeRelativePath(sharedRoot, item.Destination);
                journal();
            }
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    // Step 6: review items go back to P in the records (path, filename, CSV) and in the map, which is written first.
    // Their audit lines are kept before that map write (PortableShareMovesAudit.cs), so they survive a later stop.
    // For a move that Commit applies with no record, the records at the new name stay when the last committed records
    // already gave this file that name, as they stay from then on (KeepReviewedRecordsAtSource): another operator
    // committed a record of the file that has the name, and a record with no hash cannot be told from this file's.
    // Not when a stopped Commit of this computer wrote that record with this move (DoneEarlier).
    private void ApplyShareMoveReviews(
        string systemId,
        ShareMovePlan plan,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        string sharedRoot = Root(systemId);
        foreach (ShareMoveItem item in plan.Reviews)
        {
            HashSet<string> identity = ShareMoveIdentity(item.Entry, plan.Committed, item.Source, item.Sha256);
            if (
                !AppliesWithoutRecord(item.Entry)
                || IsMoveIn(plan.DoneEarlier, item.Entry)
                || plan.Committed == null
                || !NamesOwnFile(plan.Committed, item.Destination, identity)
            )
                RetargetRecordPaths(
                    database,
                    item.Destination,
                    item.Source,
                    renamed,
                    WithHashesOfChangedFile(plan, sharedRoot, records, database, item.Entry, item.Destination, identity)
                );
            RevertLedgerEntry(records, item.Entry, item.Action, item.Reason);
            // A record at a name in between stayed there while another file's record has the new name.
            SendReviewedRecordsBack(plan, sharedRoot, records, database, renamed, item.Entry, item.Source, true);
            plan.Audit(
                "move:" + item.Source,
                ShareMoveReviewLine(
                    item.Source,
                    item.Destination,
                    item.Action,
                    item.Reason,
                    ArtifactsAt(database, item.Source).Any()
                ),
                item.MoveId
            );
            plan.MapChanged = true;
        }
        // An archived copy uploaded from the local copy holds the local bytes; its records and its entry's receipt say
        // so. The receipt's size and time described P; the retire step records those of Q.
        foreach (ShareMoveItem item in plan.Moves.Where(item => item.Uploaded))
        {
            if (item.Entry.ContainsKey("publishedSha256"))
                item.Entry["publishedSha256"] = item.Sha256;
            ForgetReceiptStamps(item.Entry);
            HashSet<string> identity = ShareMoveIdentity(item.Entry, plan.Committed, item.Source, item.Sha256);
            foreach (Dictionary<string, object> artifact in ArtifactsAt(database, item.Destination))
                if (
                    OwnArtifact(artifact, identity)
                    && !SamePath(MapField(artifact, "sha256"), item.UploadedPdf)
                    && MayGetHash(database, artifact, item.Destination)
                )
                    artifact["sha256"] = item.Sha256;
        }
        RecordShareMoveAudit(LocalWorkspaceRoot(systemId), plan);
        if (plan.MapChanged)
            WriteLocalEvidenceMap(systemId, records);
    }

    // Receipts for each new name, so a later Full Rescan knows the file as committed. None for a file that is not the
    // one a stopped Commit put there (ShareMoveItem.Changed): the receipt would give it the moved file's hash.
    // database: the records that Commit writes.
    private static IEnumerable<PublicationEvidence> ShareMoveReceipts(
        ShareMovePlan plan,
        string sharedRoot,
        Dictionary<string, object> database
    )
    {
        if (plan == null)
            return new PublicationEvidence[0];
        return plan
            .Moves.Where(item => item.Changed == null)
            .Select(item => new PublicationEvidence
            {
                Destination = SafeRelativePath(sharedRoot, item.Destination),
                Relative = item.Destination,
                Sha256 = item.Sha256,
                SourceSha256 = item.Sha256,
                PdfSha256 = "",
                OperationKey = ShareMoveOperationKey(item),
                Unproven = !IsProvenMove(item, database),
            })
            .ToArray();
    }
}
