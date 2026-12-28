using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Archive of a committed Document (local-first PR 8c; in a Full Rescan run too since PR 9e, PortableShareMovesRun.cs).
// An Archive request for a file that only the system folder holds queues a move in the ledger (PortableShareMoves.cs)
// and changes nothing on the system folder; Commit applies it (PortableShareMovesCommit.cs). The single Archive route
// and the evidence batch both come here, so the Commit requests archive-user, archive-file and archive-deleted-user,
// Clean Up and Sync archives are all queued, on any computer, with or without a local copy. Files outside
// Organizations/ (older layouts the ledger does not hold) move at once. Relabels are in PortableShareMovesRelabel.cs.
// Also the free _N name that Commit gives an archive whose name another file has taken (ReserveArchiveName).
internal sealed partial class PortableStorage
{
    private const string LegacyHashAuditKey = "legacy-hash:";
    private const string ArchiveManagedRefusal =
        "Only active evidence files can be moved to an organization Archive folder. Collision cleanup may move a verified REWORK-marked file.";

    // Null when the local copy holds the file (a pending Document or a local intake file): the local branch archives it.
    private string QueueCommittedArchive(
        string systemId,
        string relative,
        string requestedFilename,
        bool allowReworkSource,
        string requestSha256,
        bool dropFromRecords,
        bool fullRescanRun
    )
    {
        string source = (relative ?? "").Replace('\\', '/'),
            localRoot;
        try
        {
            if (ResolveLocalEvidencePath(systemId, source, out localRoot) != null)
                return null;
        }
        catch (FileNotFoundException)
        {
            // A pending local file that is gone: the local branch reports it as before.
            return null;
        }
        // The ledger holds only paths under Organizations/ (LedgerPath). A file in an older layout ('User Evidence/<Org>/'
        // or a top-level organization folder) is archived at once by the route's own branch, as before PR 8c.
        if (
            !source.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase)
            || MovesAtOnceInRun(fullRescanRun, source)
        )
            return null;
        if (IsOrganizationReworkEvidencePath(source) ? !allowReworkSource : ContainsManagedStorageDirectory(source))
            throw new InvalidDataException(ArchiveManagedRefusal);
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry;
        if (!records.TryGetValue(source, out entry))
            entry = null;
        RefuseMoveLeftForReview(entry);
        string workspace = LocalWorkspaceRoot(systemId);
        bool named;
        string expected = ArchiveExpectedSha256(workspace, entry, source, requestSha256, out named);
        bool legacy = !IsSha256(expected);
        ShareMoveStamp stamp = null;
        if (legacy)
        {
            // Records with no hash or different ones, or a file none names: one counted read of the system folder,
            // never a write.
            try
            {
                expected = QueuedSourceSha256(systemId, source, null, false, named, out stamp, fullRescanRun);
            }
            catch (FileNotFoundException)
            {
                string alreadyArchived;
                bool waiting;
                if (TryResolveCompletedArchive(systemId, source, requestedFilename, out alreadyArchived, out waiting))
                    return CompletedArchiveResult(alreadyArchived, waiting);
                throw new FileNotFoundException("The selected evidence file no longer exists.");
            }
        }
        ValidateArchiveFromLocalCopy(workspace, entry, expected);
        string bucket,
            destination = LocalArchiveDestination(systemId, records, source, requestedFilename, out bucket);
        // A caller that drops the file from the records and records no archive name (Clean Up's superseded archive, a
        // collision, a flattened SAAR) says so: Commit then applies the move with neither name in the records.
        var result = new Dictionary<string, object>
        {
            {
                "archived",
                QueueHashedShareMove(
                    systemId,
                    source,
                    destination,
                    "archive",
                    bucket,
                    expected,
                    named && !dropFromRecords,
                    stamp,
                    null,
                    RunHold(systemId, fullRescanRun, named)
                )
            },
            { "queued", true },
        };
        if (legacy && !(stamp != null && stamp.Staged))
        {
            KeepLegacyHashLine(workspace, source, "archive");
            result["legacyHash"] = true;
        }
        return json.Serialize(result);
    }

    // The page drops an archived file from the records and records no archive name, so its archive needs none, as when
    // it is queued with no move waiting. A hold stays: until the records are saved they name the old path. Set before
    // the checks of a waiting move, which then are those of a move that Commit applies with no record.
    private static void SetArchiveOfDroppedFile(Dictionary<string, object> entry)
    {
        SetShareMoveAction(entry, "archive", null);
        entry["shareMoveRecordsNamedSource"] = false;
    }

    // An archive asked for again: alreadyCompleted, plus queued when the archive found is still waiting for Commit (its
    // file is still at the old name on the system folder), so the page's audit text says the move happens at Commit.
    private string CompletedArchiveResult(string archived, bool waiting)
    {
        var result = new Dictionary<string, object> { { "archived", archived }, { "alreadyCompleted", true } };
        if (waiting)
            result["queued"] = true;
        return json.Serialize(result);
    }

    private static bool SameOrganizationFolder(string left, string right)
    {
        string[] a = (left ?? "").Split('/'),
            b = (right ?? "").Split('/');
        return a.Length > 2
            && b.Length > 2
            && a[0].Equals("Organizations", StringComparison.OrdinalIgnoreCase)
            && b[0].Equals("Organizations", StringComparison.OrdinalIgnoreCase)
            && a[1].Equals(b[1], StringComparison.OrdinalIgnoreCase);
    }

    // The expected hash H, first match wins (design 2.3): the entry's published hash, the working records, the last
    // committed records, then the hash the request carries. named: the working records name the file now. Null when the
    // entry has no published hash and the working records give the path different hashes: they do not say which is the
    // file's, and the request's may be another Document's, so the caller reads the file (QueuedSourceSha256).
    private string ArchiveExpectedSha256(
        string workspace,
        Dictionary<string, object> entry,
        string source,
        string requestSha256,
        out bool named
    )
    {
        bool workingUnreadable;
        return ArchiveExpectedSha256(workspace, entry, source, requestSha256, out named, out workingUnreadable);
    }

    // workingUnreadable: the working records could not be read, so named says nothing.
    private string ArchiveExpectedSha256(
        string workspace,
        Dictionary<string, object> entry,
        string source,
        string requestSha256,
        out bool named,
        out bool workingUnreadable
    )
    {
        named = false;
        workingUnreadable = false;
        string expected = entry == null ? null : MapField(entry, "publishedSha256");
        Dictionary<string, object> database = null;
        try
        {
            database = ReadLocalWorkspaceDatabase(workspace);
        }
        catch (Exception)
        {
            // No readable working records: the next sources decide.
            workingUnreadable = true;
        }
        string working = RecordedArtifactSha256(database, source, out named);
        if (!IsSha256(expected))
        {
            if (
                working != null
                && NamedByOtherDocument(
                    database,
                    source,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { working }
                )
            )
                return null;
            expected = working;
        }
        string baseHash;
        bool baseNamed;
        if (!IsSha256(expected) && TryReadLocalWorkspaceBaseDatabase(workspace, out database, out baseHash))
            expected = RecordedArtifactSha256(database, source, out baseNamed);
        if (!IsSha256(expected))
            expected = (requestSha256 ?? "").Trim();
        return expected;
    }

    private static string RecordedArtifactSha256(Dictionary<string, object> database, string path, out bool named)
    {
        named = false;
        string found = null;
        if (database == null || !database.ContainsKey("users"))
            return null;
        foreach (object user in ObjectArray(database["users"]))
        foreach (object item in ObjectArray(ObjectDictionary(user)["artifacts"]))
        {
            Dictionary<string, object> artifact = ObjectDictionary(item);
            if (!SamePath((MapField(artifact, "path") ?? "").Replace('\\', '/'), path))
                continue;
            named = true;
            string sha256 = MapField(artifact, "sha256");
            if (found == null && IsSha256(sha256))
                found = sha256;
        }
        return found;
    }

    // The archive route refused an invalid file. A local copy with the expected bytes is checked the same way; without
    // one nothing is read, and Commit's hash check covers the file.
    private void ValidateArchiveFromLocalCopy(string workspace, Dictionary<string, object> entry, string expected)
    {
        if (
            entry == null
            || IsMoveOnlyEntry(entry)
            || MapFlag(entry, "pending")
            || String.IsNullOrEmpty(MapField(entry, "localPath"))
        )
            return;
        string local = RecordedPathUnder(workspace, MapField(entry, "localPath")),
            error;
        if (
            File.Exists(local)
            && MatchesExpected(local, TryFileHash(local), expected)
            && !TryValidateEvidenceFile(local, out error)
        )
            throw new InvalidDataException(
                String.IsNullOrWhiteSpace(error) ? "The selected evidence file is invalid." : error
            );
    }

    // Kept with the waiting file move lines (PortableShareMovesAudit.cs) and appended at the next Commit, once per file.
    private void KeepLegacyHashLine(string workspace, string source, string action)
    {
        List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspace);
        string key = LegacyHashAuditKey + source;
        if (stored.Any(line => SamePath(line.Key, key)))
            return;
        stored.Add(
            NewShareMoveAuditLine(key, "LEGACY HASH: " + source + " hashed from the system folder to queue " + action)
        );
        WriteShareMoveAudit(workspace, stored);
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
            item.Reason = ShareMoveNameTakenReason;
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
