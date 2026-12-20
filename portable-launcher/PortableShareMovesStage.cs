using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Commit's move copies (step 5) and review items (step 6), planned in PortableShareMovesCommit.cs: the journal with
// every final name, each copy verified by hash before the records file, and a move that cannot be done turned back to
// P in the records and the map. Old copies are removed after the records file (PortableShareMovesRetire.cs).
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

    private static object[] ShareMoveJournal(ShareMovePlan plan)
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
                        { "mode", item.Mode == "upload-local" ? "upload-local" : "server-copy" },
                        { "sourceLength", item.SourceLength },
                        { "sourceTicks", item.SourceTicks },
                        { "finished", item.Retired },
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
                ShareMoveJournal(plan)
            );
        journal();
        FailAfter("moves-staging");
        if (!baseCurrent)
        {
            // A re-run after the records file was written finds every copy in place; anything else is a moved base.
            if (plan.Moves.Any(item => item.Mode != "copied"))
                throw PublicationBaseMoved(
                    "The records file in the system folder changed during this session. No local records were committed. Reopen the system and reconcile the newer records in the system folder before retrying."
                );
            return;
        }
        HashSet<string> named = RecordPaths(database);
        // An orphan is a copy an earlier run made for a move that no longer exists. It is removed only while it holds
        // that run's bytes and nothing names it (records, ledger, receipt); otherwise it is someone's file and is left
        // alone. One that could not be removed is carried forward to the next journal.
        foreach (Dictionary<string, object> orphan in plan.Orphans.ToArray())
        {
            requireLease();
            string relative = MapField(orphan, "destination"),
                path = SafeRelativePath(sharedRoot, relative);
            if (
                ShareFileExists(sharedRoot, path)
                && String.Equals(ShareHash(path), MapField(orphan, "sha256"), StringComparison.OrdinalIgnoreCase)
                && !named.Contains(relative)
                && !records.ContainsKey(relative)
                && !IsLedgerOccupied(records, relative)
                && !LoadPublishedEvidence(sharedRoot, PublicationOrganization(relative)).ContainsKey(relative)
            )
            {
                TryDelete(path);
                if (File.Exists(path))
                    continue;
            }
            plan.Orphans.Remove(orphan);
        }
        int done = 0,
            total = plan.Moves.Count(item => item.Mode != "copied");
        foreach (ShareMoveItem item in plan.Moves.Where(item => item.Mode != "copied").ToArray())
        {
            requireLease();
            if (BeforeShareMoveCopyForTests != null)
                BeforeShareMoveCopyForTests(item.Destination);
            try
            {
                CopyShareMove(plan, item, sharedRoot, records, database, staged, renamed, hashCache, journal);
            }
            catch (PublicationLeaseLostException)
            {
                throw;
            }
            catch (Exception error)
            {
                if (!IsPerFileShareError(error) && !(error is InvalidDataException))
                    throw;
                item.Reason = "could not be copied on the system folder: " + CleanLine(error.Message, 200);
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

    private void CopyShareMove(
        ShareMovePlan plan,
        ShareMoveItem item,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        List<PublicationEvidence> staged,
        Dictionary<string, string> renamed,
        PublicationHashCache hashCache,
        Action journal
    )
    {
        string destination = SafeRelativePath(sharedRoot, item.Destination);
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
                    item.Reason = "name taken on the system folder";
                    return;
                }
                if (!ReserveArchiveName(plan, item, sharedRoot, records, database, staged, renamed))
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
    private void ApplyShareMoveReviews(
        string systemId,
        ShareMovePlan plan,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        foreach (ShareMoveItem item in plan.Reviews)
        {
            RetargetRecordPaths(
                database,
                item.Destination,
                item.Source,
                renamed,
                ShareMoveIdentity(item.Entry, plan.Committed, item.Source, item.Sha256)
            );
            RevertLedgerEntry(records, item.Entry, item.Action, item.Reason);
            plan.Audit(
                "move:" + item.MoveId,
                "review",
                ShareMoveReviewLine(item.Source, item.Destination, item.Action, item.Reason)
            );
            plan.MapChanged = true;
        }
        // An archived copy uploaded from the local copy holds the local bytes; its records say so.
        foreach (ShareMoveItem item in plan.Moves.Where(item => item.Mode == "upload-local"))
        {
            string pdf = EvidencePdfSha256(item.LocalCopy);
            HashSet<string> identity = ShareMoveIdentity(item.Entry, plan.Committed, item.Source, item.Sha256);
            foreach (Dictionary<string, object> artifact in ArtifactsAt(database, item.Destination))
                if (OwnArtifact(artifact, identity) && !SamePath(MapField(artifact, "sha256"), pdf))
                    artifact["sha256"] = item.Sha256;
        }
        RecordShareMoveAudit(LocalWorkspaceRoot(systemId), plan);
        if (plan.MapChanged)
            WriteLocalEvidenceMap(systemId, records);
    }

    // Receipts for each new name, so a later Full Rescan knows the file as committed.
    private static IEnumerable<PublicationEvidence> ShareMoveReceipts(ShareMovePlan plan, string sharedRoot)
    {
        if (plan == null)
            return new PublicationEvidence[0];
        return plan
            .Moves.Select(item => new PublicationEvidence
            {
                Destination = SafeRelativePath(sharedRoot, item.Destination),
                Relative = item.Destination,
                Sha256 = item.Sha256,
                SourceSha256 = item.Sha256,
                PdfSha256 = "",
                OperationKey = ShareMoveOperationKey(item),
            })
            .ToArray();
    }
}
