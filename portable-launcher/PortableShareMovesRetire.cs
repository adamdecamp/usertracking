using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// After Commit writes the records file (PortableShareMovesCommit.cs and PortableShareMovesStage.cs did the copies):
// remove each old copy P and finish the map entries. Also the Recovery Center's route for moves left for review
// (share-move-review); what it lists is in PortableShareMoveRoutes.cs.
internal sealed partial class PortableStorage
{
    private const int ShareMoveRetireAttempts = 5;

    // holder: the entry or one of its parked old copies (PortableShareMovesRecords.cs). A review the entry already has
    // is never replaced: the new one is parked in oldCopies instead. kept: where the Document is.
    private static void SetOldCopyReview(
        Dictionary<string, object> entry,
        Dictionary<string, object> holder,
        string kept,
        string oldCopy,
        string kind,
        string reason
    )
    {
        if (holder == entry && entry.ContainsKey("shareMoveReview"))
        {
            holder = new Dictionary<string, object>();
            SetOldCopyReview(entry, holder, kept, oldCopy, kind, reason);
            SetOldCopies(entry, OldCopyHolders(entry).Skip(1).Concat(new[] { holder }));
            return;
        }
        holder["shareMoveReview"] = new Dictionary<string, object>
        {
            { "intended", kept },
            { "source", oldCopy },
            { "action", kind },
            { "reason", reason },
            { "atUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
        };
    }

    // One old copy: "retired" (removed or already gone), "retire-skipped" (something still names it), "old-copy-left"
    // (it changed, or the file at its new name does not hold the same Document) or "failed" (it could not be removed
    // now). newName: the file that makes the old copy redundant. mine: a move of this Commit, which verified that file
    // already; else it is checked here before the delete. changed: this Commit found the file at the old name changed
    // and left it. A name that a record names and that holds no old copy any more (IsOldCopyGone) counts as removed,
    // and the file there is not touched. Never throws for the file itself: the records file is already written, so a
    // problem here leaves the old copy for the next Commit instead of failing this one.
    private string RetireOldCopy(
        string sharedRoot,
        string relative,
        Dictionary<string, object> entry,
        string sha256,
        string newName,
        bool mine,
        bool changed,
        HashSet<string> named,
        Dictionary<string, Dictionary<string, object>> records,
        Action requireLease,
        out string reason
    )
    {
        reason = null;
        HashSet<string> known = ShareMoveIdentity(entry, null, null, sha256);
        if (IsOldCopyGone(sharedRoot, relative, newName, known, named))
            return "retired";
        if (changed)
        {
            reason = "changed on the system folder; left in place";
            return "old-copy-left";
        }
        // A file that waits in the local copy and had this name there (an alias) is another one, with its own bytes.
        if (named.Contains(relative) || records.ContainsKey(relative))
        {
            reason = "still referenced";
            return "retire-skipped";
        }
        try
        {
            string path = SafeRelativePath(sharedRoot, relative);
            if (!ShareFileExists(sharedRoot, path))
                return "retired";
            var info = new FileInfo(path);
            bool same = mine && (SameAsReceipt(entry, info) || SameAsQueued(entry, info));
            try
            {
                // known has the hash of the file at the new name when this Commit verified it; else that file is read,
                // and one that cannot be read now fails below, so the old copy is tried again.
                same = same || IsOldCopy(sharedRoot, ShareHash(path), newName, known, !mine);
            }
            catch (InvalidDataException)
            {
                // Larger than any Document may be: it changed.
            }
            if (!same)
            {
                reason = "changed on the system folder";
                return "old-copy-left";
            }
            bool redundant = mine;
            try
            {
                string kept = redundant ? null : SafeRelativePath(sharedRoot, newName);
                redundant =
                    redundant || ShareFileExists(sharedRoot, kept) && MatchesExpected(kept, ShareHash(kept), sha256);
            }
            catch (InvalidDataException)
            {
                // Larger than any Document may be: it changed.
            }
            if (!redundant)
            {
                reason = "the file at its new name is missing or different";
                return "old-copy-left";
            }
            requireLease();
            File.Delete(path);
            if (!File.Exists(path))
                return "retired";
        }
        catch (PublicationLeaseLostException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        reason = "could not be removed";
        return "failed";
    }

    // Step 10: removes the old copies (this Commit's moves and old copies earlier Commits could not remove), then
    // step 11 finishes every moved entry: no move fields, the receipt describes Q, and P leaves the aliases. Each line
    // is kept before the map write (PortableShareMovesAudit.cs).
    private void RetireShareMoves(
        ShareMovePlan plan,
        string systemId,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Action requireLease
    )
    {
        CommitStep("moves");
        HashSet<string> named = RecordPaths(database);
        RemoveOrphanCopies(plan, sharedRoot, records, named, database, requireLease);
        bool changed = false;
        string reason = null;
        foreach (Dictionary<string, object> entry in records.Values.Where(item => OldCopySources(item).Any()).ToArray())
        {
            string kept = PlaceAfterCommit(plan, entry);
            foreach (
                Dictionary<string, object> holder in OldCopyHolders(entry)
                    .Where(item => item.ContainsKey("retireSource"))
                    .ToArray()
            )
            {
                string oldCopy = MapField(holder, "retireSource"),
                    status = RetireOldCopy(
                        sharedRoot,
                        oldCopy,
                        holder,
                        MapField(holder, "retireSha256")
                            ?? MapField(entry, "publishedSha256")
                            ?? MapField(entry, "sha256"),
                        kept,
                        false,
                        false,
                        named,
                        records,
                        requireLease,
                        out reason
                    );
                int attempts = holder.ContainsKey("retireAttempts")
                    ? Convert.ToInt32(holder["retireAttempts"], CultureInfo.InvariantCulture) + 1
                    : 1;
                changed = true;
                if (status == "failed" && attempts < ShareMoveRetireAttempts)
                {
                    holder["retireAttempts"] = attempts;
                    // A move that opening the system finished (SettleCommittedMoves) has no line for its old copy yet.
                    if (attempts == 1)
                        plan.Audit(
                            "old-copy:" + oldCopy,
                            "COMMIT FILE MOVE RETIRE: "
                                + oldCopy
                                + " left in place: "
                                + reason
                                + "; tried again at the next Commit"
                        );
                    continue;
                }
                ClearRetire(holder);
                if (status == "retired")
                {
                    plan.Retired++;
                    plan.Settled.Add("old-copy:" + oldCopy);
                    continue;
                }
                if (status == "failed")
                    reason =
                        "could not be removed after " + attempts.ToString(CultureInfo.InvariantCulture) + " attempts";
                SetOldCopyReview(entry, holder, kept, oldCopy, status == "failed" ? "old-copy-left" : status, reason);
                plan.OldCopies++;
                plan.Audit("old-copy:" + oldCopy, "COMMIT FILE MOVE RETIRE: " + oldCopy + " left in place: " + reason);
            }
            SetOldCopies(entry, OldCopyHolders(entry).Skip(1));
            if (IsMoveOnlyEntry(entry) && !HasShareLedgerFields(entry))
                records.Remove(MapField(entry, "destination"));
        }
        RecordShareMoveNames(LocalWorkspaceRoot(systemId), plan, database);
        foreach (ShareMoveItem item in plan.Moves)
        {
            changed = true;
            // A move whose file is not at its new name any more (ShareMoveItem.Changed) had no file at its old name
            // when it was planned. One put there since is not its old copy, and stays.
            string status =
                item.Changed != null
                    ? "retired"
                    : RetireOldCopy(
                        sharedRoot,
                        item.Source,
                        item.Entry,
                        item.Sha256,
                        item.Destination,
                        true,
                        item.LeftChangedSource,
                        named,
                        records,
                        requireLease,
                        out reason
                    );
            // A P that could not be removed waits for the next Commit even when the entry already waits to remove an
            // older copy: that one is parked (CompleteShareMove), so both are retried.
            item.RetireFailed = status == "failed";
            if (status == "retired")
            {
                plan.Retired++;
                plan.Settled.Add("old-copy:" + item.Source);
            }
            else if (item.RetireFailed)
                plan.Audit(
                    "old-copy:" + item.Source,
                    "COMMIT FILE MOVE RETIRE: "
                        + item.Source
                        + " left in place: "
                        + reason
                        + "; tried again at the next Commit"
                );
            else
            {
                item.RetireReason = status;
                plan.OldCopies++;
                plan.Audit(
                    "old-copy:" + item.Source,
                    "COMMIT FILE MOVE RETIRE: " + item.Source + " left in place: " + reason
                );
            }
            WriteLiveProgress(
                LocalWorkspaceRoot(systemId),
                "move-retire",
                "",
                plan.Moves.IndexOf(item) + 1,
                plan.Moves.Count,
                Path.GetFileName(item.Source)
            );
            FailAfter("move-retire");
            CompleteShareMove(item, sharedRoot, records, reason);
        }
        AuditAppliedShareMoves(plan);
        RecordShareMoveAudit(LocalWorkspaceRoot(systemId), plan);
        if (plan.Active)
            MarkMovesInJournal(LocalWorkspaceRoot(systemId), ShareMoveEndedField, journal => move => true);
        if (changed)
            WriteLocalEvidenceMap(systemId, records);
        FailAfter("move-retire-map-written");
    }

    private static void CompleteShareMove(
        ShareMoveItem item,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        string reason
    )
    {
        Dictionary<string, object> entry = item.Entry;
        foreach (string field in ShareMoveFields)
            entry.Remove(field);
        SetAliases(entry, Aliases(entry).Where(alias => !SamePath(alias, item.Source)));
        if (item.RetireFailed)
        {
            ParkOldCopy(entry, true, false);
            entry["retireSource"] = item.Source;
            entry["retireAttempts"] = 1;
            entry["retireSha256"] = item.Sha256;
        }
        else if (item.RetireReason != null)
            SetOldCopyReview(entry, entry, item.Destination, item.Source, item.RetireReason, reason);
        if (IsMoveOnlyEntry(entry))
        {
            if (!HasShareLedgerFields(entry))
                records.Remove(item.Destination);
            return;
        }
        // The receipt now describes Q, read back from the system folder (a copy keeps its write time; checked here).
        // It describes no file that is not the one Commit put there (ShareMoveItem.Changed).
        var copy = new FileInfo(SafeRelativePath(sharedRoot, item.Destination));
        if (item.Changed != null)
            ForgetReceiptStamps(entry);
        if (!copy.Exists || item.Changed != null)
            return;
        entry["sharedLength"] = copy.Length;
        entry["sharedLastWriteUtcTicks"] = copy.LastWriteTimeUtc.Ticks;
    }

    // share-move-review (Full Access, local copy only). GET lists the moves left for review, old copies left on the
    // system folder and old copies waiting to be removed. POST {"operation":"retry"|"dismiss","key":...,"path":...}:
    // retry arms the move again for the next Commit (with the bucket, records flag and planned name the review kept) and
    // returns the new path; a file no record names is read again first (RetrySha256), and its organize, rename or
    // rework is refused, with the review kept, while another file has the new name on the system folder. dismiss keeps
    // the file where it is and, for a move, returns where the records go back to. An answer that names a path gives the
    // Document's hashes (sha256); alsoFrom names a second path the page points the same way. The page points only that
    // Document's records. path picks an old copy parked in oldCopies. The move that is queued again keeps the earlier
    // names of the file that no other file has by now (IsNameOfAnotherFile).
    public string ShareMoveReview(string systemId, string method, byte[] body)
    {
        lock (RootLock(systemId))
        {
            var records = ReadLocalEvidenceMap(systemId);
            if (method == "GET")
                return json.Serialize(new Dictionary<string, object> { { "items", ShareMoveReviewItems(records) } });
            Dictionary<string, object> request;
            try
            {
                request = ObjectDictionary(json.DeserializeObject(Encoding.UTF8.GetString(body ?? new byte[0])));
            }
            catch (Exception)
            {
                throw new InvalidDataException("The file move review request is invalid.");
            }
            string operation = MapField(request, "operation"),
                key = (MapField(request, "key") ?? "").Replace('\\', '/'),
                path = MapField(request, "path");
            Dictionary<string, object> entry,
                holder = null;
            if (records.TryGetValue(key, out entry))
                holder = OldCopyHolders(entry)
                    .FirstOrDefault(item =>
                        item.ContainsKey("shareMoveReview")
                        && (path == null ? item == entry : SamePath(ReviewedPath(item, key), path.Replace('\\', '/')))
                    );
            if (holder == null)
                throw new InvalidDataException("This file move review no longer exists.");
            object review = holder["shareMoveReview"];
            Dictionary<string, object> fields = ObjectDictionary(review);
            string action = MapField(fields, "action"),
                intended = MapField(fields, "intended");
            bool retry = operation == "retry";
            if (!retry && operation != "dismiss")
                throw new InvalidDataException("The file move review operation is invalid.");
            if (retry && (holder != entry || !ShareMoveActions.Contains(action, StringComparer.Ordinal)))
                throw new InvalidDataException("Only a file move left for review can be tried again.");
            Dictionary<string, object> dismissed = null;
            if (!retry)
                dismissed =
                    holder == entry && ShareMoveActions.Contains(action, StringComparer.Ordinal)
                        ? DismissShareMove(systemId, records, entry, key, fields)
                        : KeepOldCopy(systemId, key, ReviewedPath(holder, key));
            string[] earlier = Aliases(entry).ToArray();
            if (retry)
                SetAliases(entry, earlier.Where(alias => !IsNameOfAnotherFile(systemId, entry, alias)));
            holder.Remove("shareMoveReview");
            SetOldCopies(entry, OldCopyHolders(entry).Skip(1));
            // Try Again queues a move-only entry anew, so one that tracks nothing else goes either way.
            if (IsMoveOnlyEntry(entry) && !HasShareLedgerFields(entry))
                records.Remove(key);
            WriteLocalEvidenceMap(systemId, records);
            if (!retry)
                return json.Serialize(dismissed);
            string destination,
                sha256;
            try
            {
                bool named = !fields.ContainsKey("recordsNamedSource") || MapFlag(fields, "recordsNamedSource");
                ShareMoveStamp stamp;
                sha256 = RetrySha256(systemId, entry, key, intended, action, named, out stamp);
                // As the queue does for a move that Commit applies with no record (QueueCommittedRelocation): with
                // another file at the new name the move would wait under that file's name.
                if (
                    !named
                    && (action == "organize" || action == "rename" || action == "rework")
                    && IsTakenOnSystemFolder(systemId, intended, sha256, QueuedLength(stamp, sha256))
                )
                    throw new InvalidDataException(
                        "Another file has the name "
                            + intended
                            + " on the system folder. Try again once that file has been renamed or moved; a rename or"
                            + " move made here is done at Commit."
                    );
                destination = QueueHashedShareMove(
                    systemId,
                    key,
                    intended,
                    action,
                    MapField(fields, "bucket"),
                    sha256,
                    named,
                    stamp,
                    Aliases(entry),
                    null,
                    MapFlag(fields, "unrecorded")
                );
            }
            catch
            {
                entry["shareMoveReview"] = review;
                SetAliases(entry, earlier);
                records[key] = entry;
                WriteLocalEvidenceMap(systemId, records);
                throw;
            }
            PassReviewLineToRetry(systemId, key, destination);
            // The answer gives the hash the move is queued with: for a file that was read again, the one it has now.
            if (IsMoveOnlyEntry(entry) && IsSha256(sha256))
                entry["sha256"] = sha256.ToLowerInvariant();
            var retried = new Dictionary<string, object>
            {
                { "retried", true },
                { "from", key },
                { "to", destination },
            };
            AnswerShareMoveRetry(systemId, entry, fields, retried);
            return json.Serialize(retried);
        }
    }

    // The path a review item names: the old copy for an old-copy review, else the entry's own name.
    private static string ReviewedPath(Dictionary<string, object> holder, string key)
    {
        return MapField(ObjectDictionary(holder["shareMoveReview"]), "source") ?? key;
    }
}
