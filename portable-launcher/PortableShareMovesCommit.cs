using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Commit applies the move ledger (PortableShareMoves.cs) inside PublishWorkspace, for the foreground Commit and the
// background job alike. This file plans the moves (records check, then what the system folder holds), writes the
// moves-staging journal, copies each file to its new name before the records file is written, and turns a move that
// cannot be done into a review item: the records and the map go back to the old name. PortableShareMovesRetire.cs
// removes the old copies after the records file and finishes the map.
internal sealed partial class PortableStorage
{
    private sealed class ShareMoveItem
    {
        public Dictionary<string, object> Entry;
        public string MoveId;
        public string Source;
        public string Destination;
        public string Action;
        public string Expected;
        public string Sha256 = "";
        public string Mode = "";
        public string LocalCopy;
        public string Reason;
        public string RetireReason;
        public long SourceLength;
        public long SourceTicks;
        public bool LeftChangedSource;
        public bool Retired;
        public bool RetireFailed;
    }

    private sealed class ShareMovePlan
    {
        public readonly List<ShareMoveItem> Moves = new List<ShareMoveItem>();
        public readonly List<ShareMoveItem> Reviews = new List<ShareMoveItem>();
        public readonly List<Dictionary<string, object>> Orphans = new List<Dictionary<string, object>>();
        public readonly List<string> AuditLines = new List<string>();
        public bool Active;
        public bool MapChanged;
        public int Retired;
        public int OldCopies;
        public int RetirePending;
    }

    // Called by tests just before each move copy (with the destination relative path).
    internal static Action<string> BeforeShareMoveCopyForTests { get; set; }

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

    // Points every artifact that names from at to (path and filename), and records the filename change for the CSV.
    private static bool RetargetRecordPaths(
        Dictionary<string, object> database,
        string from,
        string to,
        Dictionary<string, string> renamed
    )
    {
        bool changed = false;
        foreach (object user in ObjectArray(database["users"]))
        foreach (object value in ObjectArray(ObjectDictionary(user)["artifacts"]))
        {
            Dictionary<string, object> artifact = ObjectDictionary(value);
            if (!SamePath((MapField(artifact, "path") ?? "").Replace('\\', '/'), from))
                continue;
            artifact["path"] = to;
            artifact["filename"] = Path.GetFileName(to);
            changed = true;
        }
        if (changed && !String.Equals(Path.GetFileName(from), Path.GetFileName(to), StringComparison.Ordinal))
            renamed[Path.GetFileName(from)] = Path.GetFileName(to);
        return changed;
    }

    // A move that is not done: the entry goes back to P, keeps its review, and its move fields are dropped. A
    // cancel (review null) leaves no review; a cancelled move-only entry is removed.
    private static void RevertLedgerEntry(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string action,
        string reason
    )
    {
        string source = MapField(entry, "shareSource"),
            key = MapField(entry, "destination");
        records.Remove(key);
        foreach (string field in ShareMoveFields)
            entry.Remove(field);
        SetAliases(entry, Aliases(entry).Where(alias => !SamePath(alias, source)));
        entry["destination"] = source;
        if (reason == null && IsMoveOnlyEntry(entry))
            return;
        if (reason != null)
            entry["shareMoveReview"] = new Dictionary<string, object>
            {
                { "intended", key },
                { "action", action },
                { "reason", CleanLine(reason, ShareMoveReviewReasonLimit) },
                { "atUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
            };
        records[source] = entry;
    }

    private static bool ShareFileExists(string sharedRoot, string path)
    {
        if (File.Exists(path))
            return true;
        string folder = Path.GetDirectoryName(path);
        if (Directory.Exists(folder) ? FileIsAbsent(path) : Directory.Exists(sharedRoot))
            return false;
        throw new IOException("The system folder could not be read to check " + Path.GetFileName(path) + ".");
    }

    private static string ShareHash(string path)
    {
        return FileHashWithRetry(path, EvidenceLimit).ToLowerInvariant();
    }

    // The container-or-PDF rule: a file matches the expected hash when its container hash equals it, or when the
    // PDF inside a ZIP does (recorded hashes are sometimes the PDF's).
    private static bool MatchesExpected(string path, string containerHash, string expected)
    {
        if (String.Equals(containerHash, expected, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            return String.Equals(EvidencePdfSha256(path), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidDataException)
        {
            // Not a ZIP (a changed file): it does not match.
            return false;
        }
        catch (InvalidOperationException)
        {
            // A ZIP without exactly one PDF: it does not match.
            return false;
        }
    }

    // The verified local copy L when it matches the expected hash (directly, or as the same PDF as the receipt).
    private string MatchingLocalCopy(string workspaceRoot, ShareMoveItem item, PublicationHashCache hashCache)
    {
        if (IsMoveOnlyEntry(item.Entry))
            return null;
        string local = SafeRelativePath(workspaceRoot, MapField(item.Entry, "localPath"));
        if (!File.Exists(local))
            return null;
        string pdf = MapField(item.Entry, "pdfSha256");
        bool receiptPdf =
            IsSha256(pdf)
            && String.Equals(
                MapField(item.Entry, "publishedSha256"),
                item.Expected,
                StringComparison.OrdinalIgnoreCase
            );
        return
            MatchesExpected(local, hashCache.Container(local), item.Expected)
            || (receiptPdf && String.Equals(hashCache.Pdf(local), pdf, StringComparison.OrdinalIgnoreCase))
            ? local
            : null;
    }

    private List<Dictionary<string, object>> PreviousJournalMoves(string workspaceRoot)
    {
        string path = LocalWorkspacePublicationPath(workspaceRoot);
        if (!File.Exists(path))
            return new List<Dictionary<string, object>>();
        Dictionary<string, object> journal = ObjectDictionary(
            json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-publication", JournalLimit))
        );
        return journal.ContainsKey("moves")
            ? ObjectArray(journal["moves"]).Select(ObjectDictionary).ToList()
            : new List<Dictionary<string, object>>();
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

    // Step 3: plan every waiting move, local records check first, then the system folder (reads only).
    private ShareMovePlan PlanShareMoves(
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        List<PublicationEvidence> staged,
        Dictionary<string, string> renamed,
        PublicationHashCache hashCache
    )
    {
        var plan = new ShareMovePlan();
        KeepReviewedRecordsAtSource(records, database, renamed);
        List<Dictionary<string, object>> previous = PreviousJournalMoves(workspaceRoot);
        List<Dictionary<string, object>> entries = records.Values.Where(HasPendingShareMove).ToList();
        if (entries.Count == 0 && previous.Count == 0)
            return plan;
        plan.Active = true;
        if (entries.Count > 0)
            RecoverTransactions(sharedRoot);
        HashSet<string> named = RecordPaths(database);
        var resumed = new HashSet<string>(previous.Select(move => MapField(move, "moveId") ?? ""));
        foreach (Dictionary<string, object> entry in entries)
        {
            var item = new ShareMoveItem
            {
                Entry = entry,
                MoveId = MapField(entry, "shareMoveId"),
                Source = MapField(entry, "shareSource"),
                Destination = MapField(entry, "destination"),
                Action = MapField(entry, "shareMoveAction"),
                Expected = MapField(entry, "shareMoveSha256"),
            };
            // 3a. The records about to be published are the truth; the ledger never moves a file they do not name.
            bool sourceNamed = named.Contains(item.Source),
                destinationNamed = named.Contains(item.Destination);
            if (!sourceNamed && !destinationNamed)
                foreach (string alias in Aliases(entry).Where(alias => named.Contains(alias)).ToArray())
                    destinationNamed |= RetargetRecordPaths(database, alias, item.Destination, renamed);
            if (sourceNamed && !destinationNamed)
            {
                RevertLedgerEntry(records, entry, null, null);
                plan.MapChanged = true;
                plan.AuditLines.Add("COMMIT FILE MOVE CANCELLED: records still name " + item.Source);
                continue;
            }
            if (sourceNamed)
                item.Reason = "records still name the old path";
            else if (!destinationNamed && (item.Action != "archive" || MapFlag(entry, "shareMoveRecordsNamedSource")))
                item.Reason = "records no longer name this file";
            if (item.Reason == null)
                ClassifyShareMove(
                    plan,
                    item,
                    sharedRoot,
                    workspaceRoot,
                    records,
                    database,
                    staged,
                    renamed,
                    hashCache,
                    resumed.Contains(item.MoveId)
                );
            (item.Reason == null ? plan.Moves : plan.Reviews).Add(item);
        }
        var current = new HashSet<string>(
            plan.Moves.Select(item => item.MoveId + "\n" + item.Destination.ToUpperInvariant())
        );
        foreach (Dictionary<string, object> move in previous)
        {
            string marker = MapField(move, "moveId") + "\n" + (MapField(move, "destination") ?? "").ToUpperInvariant();
            if (current.Contains(marker))
                continue;
            move["orphanCandidate"] = true;
            plan.Orphans.Add(move);
        }
        return plan;
    }

    // A move left for review keeps its records at P. A request built before the review (a resumed Commit, a background
    // job's saved request) may still name the intended path; it goes back to P too, unless another entry owns that name.
    private static void KeepReviewedRecordsAtSource(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        foreach (KeyValuePair<string, Dictionary<string, object>> pair in records.ToArray())
        {
            if (!pair.Value.ContainsKey("shareMoveReview"))
                continue;
            Dictionary<string, object> review = ObjectDictionary(pair.Value["shareMoveReview"]);
            string intended = MapField(review, "intended");
            if (
                ShareMoveActions.Contains(MapField(review, "action"), StringComparer.Ordinal)
                && !records.ContainsKey(intended)
            )
                RetargetRecordPaths(database, intended, pair.Key, renamed);
        }
    }

    // 3c. What the system folder holds decides how the move is done, or whether it becomes a review item.
    private void ClassifyShareMove(
        ShareMovePlan plan,
        ShareMoveItem item,
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        List<PublicationEvidence> staged,
        Dictionary<string, string> renamed,
        PublicationHashCache hashCache,
        bool resume
    )
    {
        string source = SafeRelativePath(sharedRoot, item.Source),
            destination = SafeRelativePath(sharedRoot, item.Destination);
        if (ShareFileExists(sharedRoot, destination))
        {
            string hash = ShareHash(destination);
            if (MatchesExpected(destination, hash, item.Expected))
            {
                item.Mode = "copied";
                item.Sha256 = hash;
                return;
            }
            if (item.Action != "archive")
            {
                item.Reason = "name taken on the system folder";
                return;
            }
            ReserveArchiveName(plan, item, sharedRoot, records, database, staged, renamed);
        }
        if (ShareFileExists(sharedRoot, source))
        {
            var info = new FileInfo(source);
            item.SourceLength = info.Length;
            item.SourceTicks = info.LastWriteTimeUtc.Ticks;
            string published = MapField(item.Entry, "publishedSha256");
            object length,
                ticks;
            bool receipt =
                IsSha256(published)
                && item.Entry.TryGetValue("sharedLength", out length)
                && item.Entry.TryGetValue("sharedLastWriteUtcTicks", out ticks)
                && Convert.ToInt64(length, CultureInfo.InvariantCulture) == info.Length
                && Convert.ToInt64(ticks, CultureInfo.InvariantCulture) == info.LastWriteTimeUtc.Ticks;
            string hash = receipt ? published.ToLowerInvariant() : ShareHash(source);
            if (receipt || MatchesExpected(source, hash, item.Expected))
            {
                item.Mode = "server-copy";
                item.Sha256 = hash;
                return;
            }
            item.LocalCopy = item.Action == "archive" ? MatchingLocalCopy(workspaceRoot, item, hashCache) : null;
            if (item.LocalCopy == null)
            {
                item.Reason = "changed on the system folder";
                return;
            }
            // The archived copy gets the committed bytes; the changed file stays where it is and is listed.
            item.LeftChangedSource = true;
        }
        else
        {
            item.LocalCopy = resume ? MatchingLocalCopy(workspaceRoot, item, hashCache) : null;
            if (item.LocalCopy == null)
            {
                item.Reason = "missing on the system folder";
                return;
            }
        }
        item.Mode = "upload-local";
        item.Sha256 = hashCache.Container(item.LocalCopy).ToLowerInvariant();
    }

    // An archive name taken on the system folder by another file: the next free _N against the system folder, the
    // ledger, the records and every file this Commit stages. The records and the map follow the new name.
    private void ReserveArchiveName(
        ShareMovePlan plan,
        ShareMoveItem item,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        List<PublicationEvidence> staged,
        Dictionary<string, string> renamed
    )
    {
        var taken = new HashSet<string>(RecordPaths(database), StringComparer.OrdinalIgnoreCase);
        foreach (Dictionary<string, object> entry in records.Values)
        foreach (string key in new[] { "destination", "shareSource", "retireSource" })
            if (MapField(entry, key) != null)
                taken.Add(MapField(entry, key));
        taken.UnionWith(staged.Select(evidence => evidence.Relative));
        taken.UnionWith(plan.Moves.Select(move => move.Destination));
        string name = Path.GetFileName(item.Destination),
            folder = item.Destination.Substring(0, item.Destination.Length - name.Length),
            extension = name.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase)
                ? ".pdf.zip"
                : Path.GetExtension(name),
            stem = name.Substring(0, name.Length - extension.Length),
            candidate = item.Destination;
        for (
            int index = 1;
            taken.Contains(candidate) || ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, candidate));
            index++
        )
            candidate = folder + stem + "_" + index.ToString(CultureInfo.InvariantCulture) + extension;
        RetargetRecordPaths(database, item.Destination, candidate, renamed);
        records.Remove(item.Destination);
        SetAliases(item.Entry, Aliases(item.Entry).Concat(new[] { item.Destination }));
        item.Entry["destination"] = candidate;
        records[candidate] = item.Entry;
        item.Destination = candidate;
        plan.MapChanged = true;
    }
}
