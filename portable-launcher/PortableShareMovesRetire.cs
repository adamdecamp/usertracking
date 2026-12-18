using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// After Commit writes the records file (PortableShareMovesCommit.cs and PortableShareMovesStage.cs did the copies):
// remove each old copy P, finish the map entries, and report the moves. Also the Recovery Center's list of moves left
// for review (share-move-review), and the rebase check that turns a move another Commit overtook into a review item.
internal sealed partial class PortableStorage
{
    private const int ShareMoveRetireAttempts = 5;

    private static void SetOldCopyReview(Dictionary<string, object> entry, string oldCopy, string kind, string reason)
    {
        entry["shareMoveReview"] = new Dictionary<string, object>
        {
            { "intended", MapField(entry, "destination") },
            { "source", oldCopy },
            { "action", kind },
            { "reason", reason },
            { "atUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
        };
    }

    private static void ClearRetire(Dictionary<string, object> entry)
    {
        entry.Remove("retireSource");
        entry.Remove("retireAttempts");
        entry.Remove("retireSha256");
    }

    // One old copy: "retired" (removed or already gone), "retire-skipped" (something still names it), "old-copy-left"
    // (it changed) or "failed" (it could not be removed now). Never throws for the file itself: the records file is
    // already written, so a problem here leaves the old copy for the next Commit instead of failing this one.
    private string RetireOldCopy(
        string sharedRoot,
        string relative,
        Dictionary<string, object> entry,
        string sha256,
        bool useReceipt,
        HashSet<string> named,
        Dictionary<string, Dictionary<string, object>> records,
        Action requireLease,
        out string reason
    )
    {
        reason = null;
        if (
            named.Contains(relative)
            || records.ContainsKey(relative)
            || records.Values.Any(other =>
                Convert.ToBoolean(other["pending"], CultureInfo.InvariantCulture) && HasAlias(other, relative)
            )
        )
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
            object length,
                ticks;
            bool sameAsReceipt =
                useReceipt
                && entry.TryGetValue("sharedLength", out length)
                && entry.TryGetValue("sharedLastWriteUtcTicks", out ticks)
                && Convert.ToInt64(length, CultureInfo.InvariantCulture) == info.Length
                && Convert.ToInt64(ticks, CultureInfo.InvariantCulture) == info.LastWriteTimeUtc.Ticks;
            if (!sameAsReceipt && !MatchesExpected(path, ShareHash(path), sha256))
            {
                reason = "changed on the system folder";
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
    // step 11 finishes every moved entry: no move fields, the receipt describes Q, and P leaves the aliases.
    private void RetireShareMoves(
        ShareMovePlan plan,
        string systemId,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Action requireLease
    )
    {
        HashSet<string> named = RecordPaths(database);
        bool changed = false;
        string reason = null;
        foreach (
            Dictionary<string, object> entry in records.Values.Where(item => item.ContainsKey("retireSource")).ToArray()
        )
        {
            string oldCopy = MapField(entry, "retireSource"),
                status = RetireOldCopy(
                    sharedRoot,
                    oldCopy,
                    entry,
                    MapField(entry, "retireSha256") ?? MapField(entry, "publishedSha256") ?? MapField(entry, "sha256"),
                    false,
                    named,
                    records,
                    requireLease,
                    out reason
                );
            int attempts = entry.ContainsKey("retireAttempts")
                ? Convert.ToInt32(entry["retireAttempts"], CultureInfo.InvariantCulture) + 1
                : 1;
            changed = true;
            if (status == "failed" && attempts < ShareMoveRetireAttempts)
            {
                entry["retireAttempts"] = attempts;
                continue;
            }
            ClearRetire(entry);
            if (status == "retired")
            {
                plan.Retired++;
                continue;
            }
            if (status == "failed")
                reason = "could not be removed after " + attempts.ToString(CultureInfo.InvariantCulture) + " attempts";
            SetOldCopyReview(entry, oldCopy, status == "failed" ? "old-copy-left" : status, reason);
            plan.OldCopies++;
            plan.AuditLines.Add("COMMIT FILE MOVE RETIRE: " + oldCopy + " left in place: " + reason);
        }
        foreach (ShareMoveItem item in plan.Moves)
        {
            changed = true;
            string status = item.LeftChangedSource
                ? "old-copy-left"
                : RetireOldCopy(
                    sharedRoot,
                    item.Source,
                    item.Entry,
                    item.Sha256,
                    true,
                    named,
                    records,
                    requireLease,
                    out reason
                );
            if (item.LeftChangedSource)
                reason = "changed on the system folder; left in place";
            item.Retired = status == "retired";
            item.RetireFailed = status == "failed" && !item.Entry.ContainsKey("retireSource");
            if (item.Retired)
                plan.Retired++;
            else if (item.RetireFailed)
            {
                plan.RetirePending++;
                plan.AuditLines.Add(
                    "COMMIT FILE MOVE RETIRE: "
                        + item.Source
                        + " left in place: "
                        + reason
                        + "; tried again at the next Commit"
                );
            }
            else
            {
                item.RetireReason = status == "failed" ? "old-copy-left" : status;
                plan.OldCopies++;
                plan.AuditLines.Add("COMMIT FILE MOVE RETIRE: " + item.Source + " left in place: " + reason);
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
        if (changed)
            WriteLocalEvidenceMap(systemId, records);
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
            entry["retireSource"] = item.Source;
            entry["retireAttempts"] = 1;
            entry["retireSha256"] = item.Sha256;
        }
        else if (item.RetireReason != null)
            SetOldCopyReview(entry, item.Source, item.RetireReason, reason);
        if (IsMoveOnlyEntry(entry))
        {
            if (!HasShareLedgerFields(entry))
                records.Remove(item.Destination);
            return;
        }
        // The receipt now describes Q, read back from the system folder (a copy keeps its write time; checked here).
        var copy = new FileInfo(SafeRelativePath(sharedRoot, item.Destination));
        if (!copy.Exists)
            return;
        entry["sharedLength"] = copy.Length;
        entry["sharedLastWriteUtcTicks"] = copy.LastWriteTimeUtc.Ticks;
        if (item.Mode == "upload-local" && entry.ContainsKey("publishedSha256"))
            entry["publishedSha256"] = item.Sha256;
    }

    // The result's moves summary; the launcher writes the audit lines, so both Commits word them the same way.
    private static Dictionary<string, object> ShareMoveResult(ShareMovePlan plan)
    {
        return new Dictionary<string, object>
        {
            { "applied", plan.Moves.Count },
            { "healed", plan.Moves.Count(item => item.Mode == "upload-local") },
            { "reviewed", plan.Reviews.Count },
            { "retired", plan.Retired },
            { "retirePending", plan.RetirePending },
            { "oldCopies", plan.OldCopies + plan.RetirePending },
            { "auditLines", plan.AuditLines.Select(line => CleanLine(line, 500)).ToArray() },
        };
    }

    private static bool ShareMoveResultNeeded(ShareMovePlan plan)
    {
        return plan != null && (plan.Active || plan.Retired > 0 || plan.AuditLines.Count > 0);
    }

    // The COMMIT line's moves part, the same text the page adds (app/application/move-review.ts).
    internal static string ShareMoveAuditSuffix(int applied, int healed, int reviewed, int oldCopies)
    {
        if (applied == 0 && healed == 0 && reviewed == 0 && oldCopies == 0)
            return "";
        return "; file moves: "
            + AuditCount(applied)
            + " applied, "
            + AuditCount(healed)
            + " restored from the local copy, "
            + AuditCount(reviewed)
            + " left for review, "
            + AuditCount(oldCopies)
            + " old copies left in place";
    }

    // 3b. After a rebase: a move whose source the base records named but the newer records in the system folder do
    // not was overtaken by another Commit. It becomes a review item before anything is uploaded, and the merged records
    // go back to P.
    private void ReviewShareMovesAfterRebase(
        string systemId,
        Dictionary<string, object> baseDatabase,
        Dictionary<string, object> latestShared,
        Dictionary<string, object> merged
    )
    {
        var records = ReadLocalEvidenceMap(systemId);
        HashSet<string> before = RecordPaths(baseDatabase),
            after = RecordPaths(latestShared);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (Dictionary<string, object> entry in records.Values.Where(HasPendingShareMove).ToArray())
        {
            string source = MapField(entry, "shareSource");
            if (!before.Contains(source) || after.Contains(source))
                continue;
            RetargetRecordPaths(merged, MapField(entry, "destination"), source, renamed);
            RevertLedgerEntry(records, entry, MapField(entry, "shareMoveAction"), "changed by another Commit");
            changed = true;
        }
        if (changed)
            WriteLocalEvidenceMap(systemId, records);
    }

    // share-move-review (Full Access, local copy only). GET lists the moves left for review, old copies left on the
    // system folder and old copies waiting to be removed. POST {"operation":"retry"|"dismiss","key":...}: retry arms
    // the move again for the next Commit and returns the new path; dismiss keeps the file where it is.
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
                key = (MapField(request, "key") ?? "").Replace('\\', '/');
            Dictionary<string, object> entry;
            if (!records.TryGetValue(key, out entry) || !entry.ContainsKey("shareMoveReview"))
                throw new InvalidDataException("This file move review no longer exists.");
            object review = entry["shareMoveReview"];
            string action = MapField(ObjectDictionary(review), "action"),
                intended = MapField(ObjectDictionary(review), "intended");
            bool retry = operation == "retry";
            if (!retry && operation != "dismiss")
                throw new InvalidDataException("The file move review operation is invalid.");
            if (retry && !ShareMoveActions.Contains(action, StringComparer.Ordinal))
                throw new InvalidDataException("Only a file move left for review can be tried again.");
            entry.Remove("shareMoveReview");
            if (!retry && IsMoveOnlyEntry(entry) && !HasShareLedgerFields(entry))
                records.Remove(key);
            WriteLocalEvidenceMap(systemId, records);
            if (!retry)
                return json.Serialize(new Dictionary<string, object> { { "dismissed", true }, { "key", key } });
            try
            {
                string destination = QueueShareMove(
                    systemId,
                    key,
                    intended,
                    action,
                    null,
                    MapField(entry, "publishedSha256") ?? MapField(entry, "sha256"),
                    true
                );
                return json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "retried", true },
                        { "from", key },
                        { "to", destination },
                    }
                );
            }
            catch
            {
                entry["shareMoveReview"] = review;
                WriteLocalEvidenceMap(systemId, records);
                throw;
            }
        }
    }

    private static object[] ShareMoveReviewItems(Dictionary<string, Dictionary<string, object>> records)
    {
        var items = new List<object>();
        foreach (KeyValuePair<string, Dictionary<string, object>> pair in records)
        {
            if (pair.Value.ContainsKey("shareMoveReview"))
            {
                Dictionary<string, object> review = ObjectDictionary(pair.Value["shareMoveReview"]);
                bool oldCopy = ShareMoveReviewKinds.Contains(MapField(review, "action"), StringComparer.Ordinal);
                items.Add(
                    new Dictionary<string, object>
                    {
                        { "key", pair.Key },
                        { "kind", oldCopy ? "old-copy" : "move" },
                        { "path", oldCopy ? MapField(review, "source") ?? pair.Key : pair.Key },
                        { "intended", MapField(review, "intended") },
                        { "action", MapField(review, "action") },
                        { "reason", MapField(review, "reason") },
                        { "atUtc", MapField(review, "atUtc") },
                    }
                );
            }
            if (pair.Value.ContainsKey("retireSource"))
                items.Add(
                    new Dictionary<string, object>
                    {
                        { "key", pair.Key },
                        { "kind", "retire-pending" },
                        { "path", MapField(pair.Value, "retireSource") },
                        { "intended", pair.Key },
                        { "action", "retire" },
                        { "reason", "waiting to be removed at the next Commit" },
                        {
                            "attempts",
                            pair.Value.ContainsKey("retireAttempts")
                                ? Convert.ToInt32(pair.Value["retireAttempts"], CultureInfo.InvariantCulture)
                                : 0
                        },
                    }
                );
        }
        return items.Take(5000).ToArray();
    }
}
