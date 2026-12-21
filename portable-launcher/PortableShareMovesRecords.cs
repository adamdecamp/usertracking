using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// How Commit's file moves change the records and the move ledger's own state (PortableShareMovesCommit.cs):
// - an entry's records are found by path and by the Document's identity (its hashes), so an artifact of another
//   Document that names the same path is never pointed elsewhere;
// - a move that is not done goes back to its old name with a review that keeps what Try Again needs, also when a rebase
//   finds that another Commit overtook it;
// - a move the records in the system folder already hold is done and is never turned back, whoever committed it;
// - old copies left on the system folder: the entry's retireSource (with retireAttempts and retireSha256) or its
//   old-copy review describes one. When a later move of the same entry leaves another, the earlier one is parked in
//   the entry's oldCopies list with the same fields, so it is still retried, listed and dismissed on its own.
internal sealed partial class PortableStorage
{
    private const int ShareMoveOldCopyLimit = 1000;
    private static readonly string[] OldCopyFields =
    {
        "retireSource",
        "retireAttempts",
        "retireSha256",
        "shareMoveReview",
    };

    private static HashSet<string> RecordPaths(Dictionary<string, object> database)
    {
        return new HashSet<string>(
            ObjectArray(database["users"])
                .SelectMany(user => ObjectArray(ObjectDictionary(user)["artifacts"]))
                .Select(artifact => MapField(ObjectDictionary(artifact), "path"))
                .Where(path => !String.IsNullOrEmpty(path))
                .Select(path => path.Replace('\\', '/')),
            StringComparer.OrdinalIgnoreCase
        );
    }

    // The hashes that identify an entry's Document in the records: the expected hash H, the receipt's container and
    // PDF hashes, the local copy's hash, the hash read at Commit, and the hash the last committed records (committed,
    // null when they cannot be read) give the file at its old name source.
    private static HashSet<string> ShareMoveIdentity(
        Dictionary<string, object> entry,
        Dictionary<string, object> committed,
        string source,
        string read = null
    )
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (
            string value in new[]
            {
                MapField(entry, "shareMoveSha256"),
                MapField(entry, "publishedSha256"),
                MapField(entry, "pdfSha256"),
                MapField(entry, "sha256"),
                read,
            }
        )
            if (IsSha256(value))
                hashes.Add(value);
        if (committed != null)
            hashes.UnionWith(
                ArtifactsAt(committed, source).Select(artifact => MapField(artifact, "sha256")).Where(IsSha256)
            );
        return hashes;
    }

    // An artifact is the entry's own when its recorded hash is one of the entry's, or when it records none (such a
    // record cannot be told apart, and it is the entry's file at that path).
    private static bool OwnArtifact(Dictionary<string, object> artifact, HashSet<string> identity)
    {
        string hash = MapField(artifact, "sha256");
        return String.IsNullOrEmpty(hash) || identity.Contains(hash);
    }

    private static IEnumerable<Dictionary<string, object>> ArtifactsAt(Dictionary<string, object> database, string path)
    {
        return ObjectArray(database["users"])
            .SelectMany(user => ObjectArray(ObjectDictionary(user)["artifacts"]))
            .Select(ObjectDictionary)
            .Where(artifact => SamePath((MapField(artifact, "path") ?? "").Replace('\\', '/'), path));
    }

    private static bool NamesOwnFile(Dictionary<string, object> database, string path, HashSet<string> identity)
    {
        return ArtifactsAt(database, path).Any(artifact => OwnArtifact(artifact, identity));
    }

    // True when an artifact of another Document (a different recorded hash) names path.
    private static bool NamedByOtherDocument(Dictionary<string, object> database, string path, HashSet<string> identity)
    {
        return ArtifactsAt(database, path).Any(artifact => !OwnArtifact(artifact, identity));
    }

    // True when a record in database (null: none) names path and is not the Document's by its hash. Unlike
    // NamedByOtherDocument, a record with no hash counts: it cannot be told apart.
    private static bool NamedByAnotherRecord(Dictionary<string, object> database, string path, HashSet<string> identity)
    {
        return database != null
            && ArtifactsAt(database, path).Any(artifact => !identity.Contains(MapField(artifact, "sha256") ?? ""));
    }

    // Points the entry's own artifacts that name from at to (path and filename), and records the filename change for
    // the CSV. Artifacts of another Document at from are left alone.
    private static bool RetargetRecordPaths(
        Dictionary<string, object> database,
        string from,
        string to,
        Dictionary<string, string> renamed,
        HashSet<string> identity
    )
    {
        bool changed = false;
        foreach (Dictionary<string, object> artifact in ArtifactsAt(database, from).ToArray())
        {
            if (!OwnArtifact(artifact, identity))
                continue;
            artifact["path"] = to;
            artifact["filename"] = Path.GetFileName(to);
            changed = true;
        }
        if (changed && !String.Equals(Path.GetFileName(from), Path.GetFileName(to), StringComparison.Ordinal))
            renamed[Path.GetFileName(from)] = Path.GetFileName(to);
        return changed;
    }

    // Try Again answers with the Document's hashes, so the page points only its own records at the move, as Commit does.
    // An archive that had given up its planned name for a free _N keeps that name, so a request that still names it
    // follows the move (PlanShareMoves). The page points its records there at the move too (alsoFrom), unless the
    // committed records cannot be read, or a record of another Document (or one with no hash) has that name in them or
    // in the local copy.
    private void AnswerShareMoveRetry(
        string systemId,
        Dictionary<string, object> reviewed,
        Dictionary<string, object> review,
        Dictionary<string, object> response
    )
    {
        string root = LocalWorkspaceRoot(systemId),
            destination = (string)response["to"],
            reserved = MapField(review, "reservedFrom"),
            committedHash;
        Dictionary<string, object> committed,
            entry;
        TryReadLocalWorkspaceBaseDatabase(root, out committed, out committedHash);
        HashSet<string> identity = ShareMoveIdentity(reviewed, committed, (string)response["from"]);
        response["sha256"] = identity.ToArray();
        var records = ReadLocalEvidenceMap(systemId);
        if (
            reserved == null
            || SamePath(reserved, destination)
            || !records.TryGetValue(destination, out entry)
            || !HasPendingShareMove(entry)
        )
            return;
        entry["shareMoveReservedFrom"] = reserved;
        WriteLocalEvidenceMap(systemId, records);
        bool free =
            committed != null
            && !records.ContainsKey(reserved)
            && !IsLedgerOccupied(records, reserved)
            && !NamedByAnotherRecord(committed, reserved, identity);
        try
        {
            free &= !NamedByAnotherRecord(ReadLocalWorkspaceDatabase(root), reserved, identity);
        }
        catch (Exception)
        {
            free &= !File.Exists(LocalWorkspaceManifestPath(root));
        }
        if (free)
            response["alsoFrom"] = reserved;
    }

    // A move that is not done: the entry goes back to P, keeps its review, and its move fields are dropped. The review
    // keeps whether the records named P, the archive bucket and the planned name an archive gave up for a free _N
    // (reservedFrom: a request built before may still name it), so Try Again queues the same move. A cancel (reason
    // null) leaves no review; a cancelled move-only entry is removed unless it still tracks an old copy or a review.
    private static void RevertLedgerEntry(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string action,
        string reason
    )
    {
        string source = MapField(entry, "shareSource"),
            key = MapField(entry, "destination"),
            bucket = MapField(entry, "shareMoveBucket"),
            reserved = MapField(entry, "shareMoveReservedFrom");
        bool recordsNamedSource = MapFlag(entry, "shareMoveRecordsNamedSource");
        records.Remove(key);
        foreach (string field in ShareMoveFields)
            entry.Remove(field);
        SetAliases(entry, Aliases(entry).Where(alias => !SamePath(alias, source)));
        entry["destination"] = source;
        if (reason == null && IsMoveOnlyEntry(entry) && !HasShareLedgerFields(entry))
            return;
        if (reason != null)
        {
            ParkOldCopy(entry, false, true);
            var review = new Dictionary<string, object>
            {
                { "intended", key },
                { "action", action },
                { "reason", CleanLine(reason, ShareMoveReviewReasonLimit) },
                { "atUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                { "recordsNamedSource", recordsNamedSource },
            };
            if (bucket != null)
                review["bucket"] = bucket;
            if (reserved != null && !SamePath(reserved, key))
                review["reservedFrom"] = reserved;
            entry["shareMoveReview"] = review;
        }
        records[source] = entry;
    }

    // When the system is opened, before the local copy's starting point is replaced by shared (the records in the system
    // folder): a move, waiting or left for review, whose new name those records already give this Document is done. A
    // Commit of this computer that stopped after the records file did it, or another operator. Its records stay at the
    // new name and so does its entry; a waiting move's old copy is left for the next Commit, which removes it only when
    // the file at the new name holds the same Document.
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
            if (!NamesOwnFile(shared, destination, identity) || NamesOwnFile(shared, source, identity))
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
                    + "): the records in the system folder name the new path"
            );
        }
        if (plan.AuditLines.Count == 0)
            return;
        RecordShareMoveAudit(LocalWorkspaceRoot(systemId), plan);
        if (names != null)
            WriteShareMoveNames(LocalWorkspaceRoot(systemId), names);
        WriteLocalEvidenceMap(systemId, records);
    }

    // The size and time of the local and system-folder copies; without them a read checks the files themselves.
    private static void ForgetReceiptStamps(Dictionary<string, object> entry)
    {
        entry.Remove("sharedLength");
        entry.Remove("sharedLastWriteUtcTicks");
    }

    // 3b. After a rebase: a move whose source the base records named but the newer records in the system folder do
    // not was overtaken by another Commit. It becomes a review item before anything is uploaded, and this Document's
    // merged records go back to P. Its audit line waits for the next Commit (PortableShareMovesAudit.cs).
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
        var plan = new ShareMovePlan();
        foreach (Dictionary<string, object> entry in records.Values.Where(HasPendingShareMove).ToArray())
        {
            string source = MapField(entry, "shareSource"),
                destination = MapField(entry, "destination"),
                action = MapField(entry, "shareMoveAction");
            if (!before.Contains(source) || after.Contains(source))
                continue;
            RetargetRecordPaths(merged, destination, source, renamed, ShareMoveIdentity(entry, baseDatabase, source));
            RevertLedgerEntry(records, entry, action, "changed by another Commit");
            plan.Audit("move:" + source, ShareMoveReviewLine(source, destination, action, "changed by another Commit"));
        }
        if (plan.AuditLines.Count == 0)
            return;
        RecordShareMoveAudit(LocalWorkspaceRoot(systemId), plan);
        WriteLocalEvidenceMap(systemId, records);
    }

    // The entry itself, then each parked old copy.
    private static List<Dictionary<string, object>> OldCopyHolders(Dictionary<string, object> entry)
    {
        var holders = new List<Dictionary<string, object>> { entry };
        if (entry.ContainsKey("oldCopies"))
            holders.AddRange(ObjectArray(entry["oldCopies"]).Select(ObjectDictionary));
        return holders;
    }

    private static IEnumerable<string> OldCopySources(Dictionary<string, object> entry)
    {
        return OldCopyHolders(entry)
            .Select(holder => MapField(holder, "retireSource"))
            .Where(source => !String.IsNullOrEmpty(source));
    }

    private static bool IsOldCopyReview(Dictionary<string, object> holder)
    {
        return holder.ContainsKey("shareMoveReview")
            && ShareMoveReviewKinds.Contains(
                MapField(ObjectDictionary(holder["shareMoveReview"]), "action"),
                StringComparer.Ordinal
            );
    }

    // Before the entry takes a new old copy (retire) or a new review (review): the one it tracks moves to oldCopies.
    // Only old-copy reviews are parked: a move review describes a move of this entry that a newer one replaced.
    private static void ParkOldCopy(Dictionary<string, object> entry, bool retire, bool review)
    {
        var parked = new List<Dictionary<string, object>>();
        if (retire && entry.ContainsKey("retireSource"))
        {
            var holder = new Dictionary<string, object>();
            foreach (string field in new[] { "retireSource", "retireAttempts", "retireSha256" })
                if (entry.ContainsKey(field))
                {
                    holder[field] = entry[field];
                    entry.Remove(field);
                }
            parked.Add(holder);
        }
        if (review && IsOldCopyReview(entry))
        {
            parked.Add(new Dictionary<string, object> { { "shareMoveReview", entry["shareMoveReview"] } });
            entry.Remove("shareMoveReview");
        }
        if (parked.Count > 0)
            SetOldCopies(entry, OldCopyHolders(entry).Skip(1).Concat(parked));
    }

    // Keeps the parked old copies that still track something.
    private static void SetOldCopies(Dictionary<string, object> entry, IEnumerable<Dictionary<string, object>> holders)
    {
        object[] kept = holders
            .Where(holder => holder.ContainsKey("retireSource") || holder.ContainsKey("shareMoveReview"))
            .Cast<object>()
            .ToArray();
        if (kept.Length == 0)
            entry.Remove("oldCopies");
        else
            entry["oldCopies"] = kept;
    }

    // Each parked old copy holds exactly one old copy waiting to be removed or one old-copy review.
    private static void ValidateParkedOldCopies(string root, Dictionary<string, object> item, bool pending)
    {
        if (!item.ContainsKey("oldCopies"))
            return;
        object[] parked = ObjectArray(item["oldCopies"]);
        if (pending || parked.Length == 0 || parked.Length > ShareMoveOldCopyLimit)
            throw InvalidShareMove("old copy");
        foreach (object value in parked)
        {
            Dictionary<string, object> holder = ObjectDictionary(value);
            if (
                holder.Keys.Any(key => !OldCopyFields.Contains(key, StringComparer.Ordinal))
                || holder.ContainsKey("retireSource") == holder.ContainsKey("shareMoveReview")
            )
                throw InvalidShareMove("old copy");
            ValidateShareMoveEntry(root, holder, false);
            if (holder.ContainsKey("shareMoveReview") && !IsOldCopyReview(holder))
                throw InvalidShareMove("old copy");
        }
    }
}
