using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Commit applies the move ledger (PortableShareMoves.cs) inside PublishWorkspace, for the foreground Commit and the
// background job alike. This file plans the moves: the records check (PortableShareMovesPlanRules.cs), then what the
// system folder holds, which decides how each move is done or whether it is left for review.
// PortableShareMovesStage.cs writes the moves-staging journal, copies each file to its new name before the records file
// is written, and turns a move that cannot be done back to its old name. PortableShareMovesRetire.cs removes the old
// copies after the records file and finishes the map.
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

        // A record at Q gives a hash that is not the Document's: Sync recorded a changed file (IsMoveOfRecords).
        public bool Updated;
        public bool LeftChangedSource;
        public bool RetireFailed;

        // This Commit pointed a record at P to Q, for a move that a stopped Commit had done (PlanShareMoves).
        public bool Followed;

        // A stopped Commit did this move, and the file it put at Q is not there any more (IsDoneWithAnotherFile):
        // what its line says is at Q now.
        public string Changed;
    }

    private sealed partial class ShareMovePlan
    {
        public readonly List<ShareMoveItem> Moves = new List<ShareMoveItem>();
        public readonly List<ShareMoveItem> Reviews = new List<ShareMoveItem>();

        // The entries of the moves that this Commit leaves waiting (PortableShareMovesPlanRules.cs).
        public readonly List<Dictionary<string, object>> Left = new List<Dictionary<string, object>>();

        // How many of them the open Sync review holds.
        public int Held;
        public readonly List<Dictionary<string, object>> Orphans = new List<Dictionary<string, object>>();
        public readonly List<ShareMoveAuditLine> AuditLines = new List<ShareMoveAuditLine>();

        // Waiting audit lines this run settled: an old copy an earlier line reported has been removed.
        public readonly HashSet<string> Settled = new HashSet<string>(StringComparer.Ordinal);

        // Names and hashes that earlier moves changed (PortableShareMovesNames.cs).
        public List<ShareMoveName> Names = new List<ShareMoveName>();

        // The last committed records, or null when they cannot be read (ShareMoveIdentity).
        public Dictionary<string, object> Committed;

        // The records in the system folder when they changed since the starting point, else null (PublishedRecords).
        public Lazy<Dictionary<string, object>> Published;

        // The moves an earlier Commit of this computer did before it stopped (CommittedMoveMarkers).
        public HashSet<string> DoneEarlier = new HashSet<string>();

        public string SystemId;
        public string LocalRoot;
        public bool Active;
        public bool MapChanged;
        public int Retired;
        public int OldCopies;

        // key: what the line describes (ShareMoveAuditLine.Key, PortableShareMovesAudit.cs). moveId: the move whose
        // outcome it is, else null.
        public void Audit(string key, string line, string moveId = null)
        {
            AuditLines.RemoveAll(item => item.Key == key);
            AuditLines.Add(NewShareMoveAuditLine(key, line, moveId));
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
        if (IsMoveOnlyEntry(item.Entry) || item.Updated)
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
        var plan = new ShareMovePlan
        {
            SystemId = systemId,
            LocalRoot = workspaceRoot,
            Names = ReadShareMoveNames(workspaceRoot),
            Published = baseCurrent ? null : PublishedRecords(systemId),
        };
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
        TakeBackMovesOfNewerRecords(plan, previous, sharedRoot, records, baseCurrent ? database : null);
        FollowShareMoveNames(plan, sharedRoot, records, database, renamed);
        KeepReviewedRecordsAtSource(plan, sharedRoot, records, database, renamed);
        List<Dictionary<string, object>> entries = records.Values.Where(HasPendingShareMove).ToList();
        if (entries.Count == 0 && previous.Count == 0)
            return plan;
        plan.Active = true;
        plan.DoneEarlier = CommittedMoveMarkers(previous);
        if (entries.Count > 0)
            RecoverTransactions(sharedRoot);
        HashSet<string> named = RecordPaths(database);
        Func<Dictionary<string, object>, bool> held = LiveHolds(systemId),
            waits = baseCurrent ? held : entry => entry.ContainsKey(ShareMoveHeldField);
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
            // 3a. What the records name (PortableShareMovesPlanRules.cs).
            if (!IsMoveOfRecords(plan, item, sharedRoot, records, database, renamed, waits, ref named))
                continue;
            List<Dictionary<string, object>> earlier = previous
                .Where(move => MapField(move, "moveId") == item.MoveId)
                .ToList();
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
                        earlier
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
                    // was (DoneEarlier): its old file may be gone, and a review would name it there. Such a move is
                    // never turned back once its old file is gone (IsDoneWithAnotherFile). A move the stopped Commit
                    // did not have (earlier) is not committed; a review of it stops this Commit too (StageShareMoves).
                    bool committed = baseCurrent ? IsMoveIn(plan.DoneEarlier, entry) : earlier.Count > 0;
                    if (committed || !IsShareMoveReviewError(systemId, error))
                        throw;
                    item.Reason = "could not be read on the system folder: " + ShareMoveErrorText(error);
                }
            (item.Reason == null ? plan.Moves : plan.Reviews).Add(item);
        }
        plan.Held = plan.Left.Count(held);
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
    // a stopped Commit's journal says about this move. A move that such a Commit did, and whose old file is gone, is
    // never a review item (IsDoneWithAnotherFile).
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
            bool expected = MatchesExpected(destination, hash, item.Expected);
            if (copy != null || expected || IsCopyOfChangedFile(sharedRoot, item, database, destination, hash))
            {
                item.Mode = "copied";
                item.Sha256 = hash;
                item.Uploaded = copy != null && MapField(copy, "mode") == "upload-local";
                if (item.Uploaded)
                    item.UploadedPdf = EvidencePdfSha256(destination);
                else if (!expected)
                    FollowsChangedFile(plan, item, database, destination, hash);
                return;
            }
            if (IsDoneWithAnotherFile(plan, item, sharedRoot, workspaceRoot, database, hashCache, earlier, true))
                return;
            if (item.Action != "archive")
            {
                item.Reason = ShareMoveNameTakenReason;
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
            if (
                receipt
                || queued
                || MatchesExpected(source, hash, item.Expected)
                || FollowsChangedFile(plan, item, database, source, hash)
            )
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
                if (!IsDoneWithAnotherFile(plan, item, sharedRoot, workspaceRoot, database, hashCache, earlier, false))
                    item.Reason = "missing on the system folder";
                return;
            }
        }
        item.Mode = "upload-local";
        item.Sha256 = hashCache.Container(item.LocalCopy).ToLowerInvariant();
        item.Uploaded = true;
        item.UploadedPdf = EvidencePdfSha256(item.LocalCopy);
    }

    // A move that a stopped Commit did, and whose old file is gone, is never turned back to its old name, whatever its
    // new name holds by now: that Commit put the file there, and a review would give the records a path with no file.
    // Asked when the file it put there is not there any more: the name holds another file (taken), or none, and the
    // local copy cannot put the file back at that name. True for such a move, which is then finished as it is: the
    // records keep the new name with the file that has it, nothing is copied or removed, and one line says so
    // (AuditAppliedShareMoves). False for any other move, and for an archive that the local copy can put back under a
    // free _N (ReserveArchiveName), which no record of another Document prevents.
    private bool IsDoneWithAnotherFile(
        ShareMovePlan plan,
        ShareMoveItem item,
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, object> database,
        PublicationHashCache hashCache,
        List<Dictionary<string, object>> earlier,
        bool taken
    )
    {
        if (
            !plan.DoneEarlier.Contains(ShareMoveMarker(item.MoveId, item.Destination))
            || ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, item.Source))
        )
            return false;
        HashSet<string> identity = ShareMoveIdentity(item.Entry, plan.Committed, item.Source);
        if (
            taken
            && item.Action == "archive"
            && MatchingLocalCopy(workspaceRoot, item, hashCache) != null
            && !NamedByOtherDocument(database, item.Destination, identity)
        )
            return false;
        Dictionary<string, object> written = earlier.First(move =>
            MapFlag(move, "committed") && SamePath(MapField(move, "destination"), item.Destination)
        );
        item.Mode = "copied";
        item.Sha256 = MapField(written, "sha256");
        item.Changed = taken ? "another file has that name now" : "no file has that name now";
        return true;
    }

    // The result's counts of what this Commit did. Null when it had no file moves or old copies to handle.
    private static Dictionary<string, object> ShareMoveResult(ShareMovePlan plan)
    {
        if (!plan.Active && plan.Retired == 0 && plan.OldCopies == 0)
            return null;
        int retirePending = plan.Moves.Count(item => item.RetireFailed);
        return new Dictionary<string, object>
        {
            { "applied", plan.Moves.Count(item => item.Changed == null) },
            { "healed", plan.Moves.Count(item => item.Uploaded) },
            { "reviewed", plan.Reviews.Count },
            { "held", plan.Held },
            { "retired", plan.Retired },
            { "retirePending", retirePending },
            { "oldCopies", plan.OldCopies + retirePending },
        };
    }
}
