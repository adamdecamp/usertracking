using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Commit applies the move ledger (PortableShareMoves.cs) inside PublishWorkspace, for the foreground Commit and the
// background job alike. This file plans the moves: the records check, then what the system folder holds, which
// decides how each move is done or whether it is left for review. PortableShareMovesStage.cs writes the moves-staging
// journal, copies each file to its new name before the records file is written, and turns a move that cannot be done
// back to its old name. PortableShareMovesRetire.cs removes the old copies after the records file and finishes the map.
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

        // Q holds the local copy's bytes (uploaded by this run or by a stopped one), whose PDF has this hash.
        public bool Uploaded;
        public string UploadedPdf;
        public bool LeftChangedSource;
        public bool RetireFailed;

        // This Commit pointed a record at P to Q, for a move that a stopped Commit had done (PlanShareMoves).
        public bool Followed;
    }

    private sealed class ShareMovePlan
    {
        public readonly List<ShareMoveItem> Moves = new List<ShareMoveItem>();
        public readonly List<ShareMoveItem> Reviews = new List<ShareMoveItem>();
        public readonly List<Dictionary<string, object>> Orphans = new List<Dictionary<string, object>>();
        public readonly List<ShareMoveAuditLine> AuditLines = new List<ShareMoveAuditLine>();

        // Waiting audit lines this run settled: an old copy an earlier line reported has been removed.
        public readonly HashSet<string> Settled = new HashSet<string>(StringComparer.Ordinal);

        // Names and hashes that earlier moves changed (PortableShareMovesNames.cs).
        public List<ShareMoveName> Names = new List<ShareMoveName>();

        // The last committed records, or null when they cannot be read (ShareMoveIdentity).
        public Dictionary<string, object> Committed;

        // The moves an earlier Commit of this computer did before it stopped (CommittedMoveMarkers).
        public HashSet<string> DoneEarlier = new HashSet<string>();

        // "old name|hash": a record stays there with another file; the old copy with that hash is gone (IsReplaced).
        public readonly HashSet<string> Replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string SystemId;
        public bool Active;
        public bool MapChanged;
        public int Retired;
        public int OldCopies;

        // key: what the line describes (ShareMoveAuditLine.Key, PortableShareMovesAudit.cs).
        public void Audit(string key, string line)
        {
            AuditLines.RemoveAll(item => item.Key == key);
            AuditLines.Add(NewShareMoveAuditLine(key, line));
        }
    }

    // Called by tests just before each move copy (with the destination relative path).
    internal static Action<string> BeforeShareMoveCopyForTests { get; set; }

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
        string local = RecordedPathUnder(workspaceRoot, MapField(item.Entry, "localPath"));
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
        // A local file: tests check that opening the system reads it once.
        ShareTouchProbe.Record("journal", path);
        Dictionary<string, object> journal = ObjectDictionary(
            json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-publication", JournalLimit))
        );
        return journal.ContainsKey("moves")
            ? ObjectArray(journal["moves"]).Select(ObjectDictionary).ToList()
            : new List<Dictionary<string, object>>();
    }

    // Step 3: plan every waiting move, local records check first, then the system folder (reads only). baseCurrent is
    // false when the records file changed since the local copy's starting point: usually a Commit of this computer that
    // stopped after it wrote that file.
    private ShareMovePlan PlanShareMoves(
        string systemId,
        string sharedRoot,
        string workspaceRoot,
        bool baseCurrent,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        List<PublicationEvidence> staged,
        Dictionary<string, string> renamed,
        PublicationHashCache hashCache
    )
    {
        var plan = new ShareMovePlan { SystemId = systemId, Names = ReadShareMoveNames(workspaceRoot) };
        List<Dictionary<string, object>> previous = PreviousJournalMoves(workspaceRoot);
        string committedHash;
        if (
            (
                plan.Names.Count > 0
                || previous.Count > 0
                || records.Values.Any(item => HasPendingShareMove(item) || item.ContainsKey("shareMoveReview"))
            ) && !TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out plan.Committed, out committedHash)
        )
            plan.Committed = null;
        FollowShareMoveNames(plan, sharedRoot, records, database, renamed);
        KeepReviewedRecordsAtSource(sharedRoot, records, database, renamed, plan.Committed);
        List<Dictionary<string, object>> entries = records.Values.Where(HasPendingShareMove).ToList();
        if (entries.Count == 0 && previous.Count == 0)
            return plan;
        plan.Active = true;
        plan.DoneEarlier = CommittedMoveMarkers(previous);
        if (entries.Count > 0)
            RecoverTransactions(sharedRoot);
        HashSet<string> named = RecordPaths(database);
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
            // 3a. The records about to be published are the truth; the ledger never moves a file they name at P.
            // A request built before the queue (or before an archive took a free _N) may name an old name of this
            // Document; only this Document's own artifacts follow (PortableShareMovesRecords.cs).
            bool sourceNamed = named.Contains(item.Source),
                destinationNamed = named.Contains(item.Destination);
            HashSet<string> identity = ShareMoveIdentity(entry, plan.Committed, item.Source);
            if (!sourceNamed && !destinationNamed)
                foreach (
                    string alias in Aliases(entry)
                        .Concat(new[] { MapField(entry, "shareMoveReservedFrom") })
                        .Where(alias => alias != null && named.Contains(alias))
                        .ToArray()
                )
                    destinationNamed |= RetargetRecordPaths(database, alias, item.Destination, renamed, identity);
            // A move that a stopped Commit did after it wrote its records (DoneEarlier) has its file at Q, and P may be
            // gone: a record at P does not cancel it or turn it back. This Document's records follow the file to Q;
            // a record of another Document or of another file at P stays, and P is then left in place for it.
            if (sourceNamed && IsMoveIn(plan.DoneEarlier, entry))
            {
                item.Followed = FollowMoveOfStoppedCommit(plan, sharedRoot, database, item, renamed, identity);
                destinationNamed |= item.Followed;
                sourceNamed = false;
                named = RecordPaths(database);
            }
            if (sourceNamed && !destinationNamed)
            {
                RevertLedgerEntry(records, entry, null, null);
                plan.MapChanged = true;
                plan.Audit("move:" + item.Source, "COMMIT FILE MOVE CANCELLED: records still name " + item.Source);
                continue;
            }
            if (sourceNamed)
                item.Reason = "records still name the old path";
            else if (!destinationNamed && MapFlag(entry, "shareMoveRecordsNamedSource"))
                item.Reason = ShareMoveUnnamedReason;
            else if (!destinationNamed && !AppliesWithoutRecord(entry))
                item.Reason = ShareMoveNeverNamedReason;
            if (item.Reason == null)
                try
                {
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
                        previous.Where(move => MapField(move, "moveId") == item.MoveId).ToList()
                    );
                }
                catch (PublicationLeaseLostException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    // A file that is locked, denied or too large, or whose path is too long, is a review item, as at
                    // copy (step 5); an unreachable system folder still stops the Commit. Once the records file is
                    // written the move is committed and is never turned back: the error stops this Commit, and the same
                    // one can run again. So does a move that a stopped Commit did and that left the records file as it
                    // was (DoneEarlier): its old file may be gone, and a review would name it there.
                    if (!baseCurrent || IsMoveIn(plan.DoneEarlier, entry) || !IsShareMoveReviewError(systemId, error))
                        throw;
                    item.Reason = "could not be read on the system folder: " + ShareMoveErrorText(error);
                }
            (item.Reason == null ? plan.Moves : plan.Reviews).Add(item);
        }
        var current = new HashSet<string>(plan.Moves.Select(item => ShareMoveMarker(item.MoveId, item.Destination)));
        foreach (Dictionary<string, object> move in previous)
        {
            string marker = ShareMoveMarker(MapField(move, "moveId"), MapField(move, "destination"));
            // The records of a committed move are in the system folder, so its copy is never a leftover.
            if (current.Contains(marker) || MapFlag(move, "committed"))
                continue;
            move["orphanCandidate"] = true;
            plan.Orphans.Add(move);
        }
        return plan;
    }

    // 3c. What the system folder holds decides how the move is done, or whether it becomes a review item. earlier: what
    // a stopped Commit's journal says about this move.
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
        List<Dictionary<string, object>> earlier
    )
    {
        string source = SafeRelativePath(sharedRoot, item.Source),
            destination = SafeRelativePath(sharedRoot, item.Destination);
        if (ShareFileExists(sharedRoot, destination))
        {
            string hash = ShareHash(destination);
            // The stopped Commit's own copy: it may be the local ZIP, another container around the same PDF.
            Dictionary<string, object> copy = earlier.FirstOrDefault(move =>
                SamePath(MapField(move, "destination"), item.Destination) && SamePath(MapField(move, "sha256"), hash)
            );
            if (copy != null || MatchesExpected(destination, hash, item.Expected))
            {
                item.Mode = "copied";
                item.Sha256 = hash;
                item.Uploaded = copy != null && MapField(copy, "mode") == "upload-local";
                if (item.Uploaded)
                    item.UploadedPdf = EvidencePdfSha256(destination);
                return;
            }
            if (item.Action != "archive")
            {
                item.Reason = "name taken on the system folder";
                return;
            }
            // The name is free now, or it holds the copy a stopped Commit made under it: either way, look again.
            if (ReserveArchiveName(plan, item, sharedRoot, workspaceRoot, records, database, staged, renamed, earlier))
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
                    earlier
                );
            return;
        }
        if (ShareFileExists(sharedRoot, source))
        {
            var info = new FileInfo(source);
            item.SourceLength = info.Length;
            item.SourceTicks = info.LastWriteTimeUtc.Ticks;
            string published = MapField(item.Entry, "publishedSha256");
            bool receipt = IsSha256(published) && SameAsReceipt(item.Entry, info),
                queued = !receipt && SameAsQueued(item.Entry, info);
            string hash =
                receipt ? published.ToLowerInvariant()
                : queued ? item.Expected.ToLowerInvariant()
                : ShareHash(source);
            if (receipt || queued || MatchesExpected(source, hash, item.Expected))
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
            item.LocalCopy = earlier.Count > 0 ? MatchingLocalCopy(workspaceRoot, item, hashCache) : null;
            if (item.LocalCopy == null)
            {
                item.Reason = "missing on the system folder";
                return;
            }
        }
        item.Mode = "upload-local";
        item.Sha256 = hashCache.Container(item.LocalCopy).ToLowerInvariant();
        item.Uploaded = true;
        item.UploadedPdf = EvidencePdfSha256(item.LocalCopy);
    }

    // An archive name taken on the system folder by another file: the next free _N against the system folder, the
    // ledger, the records and every file this Commit stages, shortened when _N makes it too long (ArchiveName). This
    // Document's records and the map follow the new name. When the records give the name to another Document as well,
    // that file is someone's: the move is left for review and those records are not touched. The planned name is kept
    // in shareMoveReservedFrom (not as an alias, so a read of the other file never resolves to this one) for a request
    // built before the reservation. A copy that a stopped Commit already made for this move under such a name (earlier,
    // from its journal) is used again. False: review.
    private bool ReserveArchiveName(
        ShareMovePlan plan,
        ShareMoveItem item,
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        List<PublicationEvidence> staged,
        Dictionary<string, string> renamed,
        List<Dictionary<string, object>> earlier
    )
    {
        HashSet<string> identity = ShareMoveIdentity(item.Entry, plan.Committed, item.Source, item.Sha256);
        if (NamedByOtherDocument(database, item.Destination, identity))
        {
            item.Reason = "name taken on the system folder";
            return false;
        }
        var taken = new HashSet<string>(RecordPaths(database), StringComparer.OrdinalIgnoreCase);
        foreach (Dictionary<string, object> entry in records.Values)
        {
            foreach (string key in new[] { "destination", "shareSource" })
                if (MapField(entry, key) != null)
                    taken.Add(MapField(entry, key));
            taken.UnionWith(OldCopySources(entry));
        }
        taken.UnionWith(staged.Select(evidence => evidence.Relative));
        taken.UnionWith(plan.Moves.Select(move => move.Destination));
        string name = Path.GetFileName(item.Destination),
            folder = item.Destination.Substring(0, item.Destination.Length - name.Length),
            extension = name.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase)
                ? ".pdf.zip"
                : Path.GetExtension(name),
            stem = name.Substring(0, name.Length - extension.Length),
            copied =
                EarlierArchiveCopy(sharedRoot, earlier, folder + stem, extension, taken)
                ?? EarlierArchiveCopy(
                    sharedRoot,
                    earlier,
                    NumberedArchiveStart(sharedRoot, workspaceRoot, item.Destination, extension),
                    extension,
                    taken
                ),
            candidate = copied ?? item.Destination;
        for (
            int index = 1;
            copied == null
                && (taken.Contains(candidate) || ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, candidate)));
            index++
        )
            candidate = folder + ArchiveName(sharedRoot, workspaceRoot, folder, name, extension, index);
        RetargetRecordPaths(database, item.Destination, candidate, renamed, identity);
        records.Remove(item.Destination);
        if (!item.Entry.ContainsKey("shareMoveReservedFrom"))
            item.Entry["shareMoveReservedFrom"] = item.Destination;
        item.Entry["destination"] = candidate;
        records[candidate] = item.Entry;
        item.Destination = candidate;
        plan.MapChanged = true;
        return true;
    }
}
