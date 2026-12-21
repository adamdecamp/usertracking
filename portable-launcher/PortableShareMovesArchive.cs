using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Archive of a committed Document (local-first PR 8c). Outside a Full Rescan run, an Archive request for a file that
// only the system folder holds queues a move in the ledger (PortableShareMoves.cs) and changes nothing on the system
// folder; Commit applies it (PortableShareMovesCommit.cs). The single Archive route and the evidence batch both come
// here, so the Commit requests archive-user, archive-file and archive-deleted-user, Clean Up and Sync archives are
// all queued, on any computer, with or without a local copy. A Full Rescan run still moves at once until PR 9,
// because the run lists the system folder again and checks what it finds there. Files outside Organizations/ (older
// layouts the ledger does not hold) also move at once. A relabel of a file whose archive waits is chained here too.
internal sealed partial class PortableStorage
{
    private const string LegacyHashAuditKey = "legacy-hash:";

    // Null when the local copy holds the file (a pending Document or a local intake file): the local branch archives it.
    private string QueueCommittedArchive(
        string systemId,
        string relative,
        string requestedFilename,
        bool allowReworkSource,
        string requestSha256,
        bool dropFromRecords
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
        // or a top-level organization folder) is archived at once by the branch below, as before PR 8c, until PR 9.
        if (!source.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase))
            return null;
        if (IsOrganizationReworkEvidencePath(source) ? !allowReworkSource : ContainsManagedStorageDirectory(source))
            throw new InvalidDataException(
                "Only active evidence files can be moved to an organization Archive folder. Collision cleanup may move a verified REWORK-marked file."
            );
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry;
        if (!records.TryGetValue(source, out entry))
            entry = null;
        else if (
            entry.ContainsKey("shareMoveReview")
            && ShareMoveActions.Contains(
                MapField(ObjectDictionary(entry["shareMoveReview"]), "action") ?? "",
                StringComparer.Ordinal
            )
        )
            throw new InvalidDataException(
                "This file has a move left for review. Choose Try Again or Keep Where It Is in the Recovery Center first."
            );
        string workspace = LocalWorkspaceRoot(systemId);
        bool named;
        string expected = ArchiveExpectedSha256(workspace, entry, source, requestSha256, out named);
        bool legacy = !IsSha256(expected);
        if (legacy)
        {
            // Old records with no hash, or a file no record names: one counted read of the system folder, never a write.
            try
            {
                expected = FileHashWithRetry(SafeRelativePath(Root(systemId), source), EvidenceLimit);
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
        // collision kept-incoming) says so: Commit then applies the move with neither name in the records.
        var result = new Dictionary<string, object>
        {
            {
                "archived",
                QueueShareMove(systemId, source, destination, "archive", bucket, expected, named && !dropFromRecords)
            },
            { "queued", true },
        };
        if (legacy)
        {
            KeepLegacyHashLine(workspace, source);
            result["legacyHash"] = true;
        }
        return json.Serialize(result);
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
    // committed records, then the hash the request carries. named: the working records name the file now.
    private string ArchiveExpectedSha256(
        string workspace,
        Dictionary<string, object> entry,
        string source,
        string requestSha256,
        out bool named
    )
    {
        named = false;
        string expected = entry == null ? null : MapField(entry, "publishedSha256");
        Dictionary<string, object> database = null;
        try
        {
            database = ReadLocalWorkspaceDatabase(workspace);
        }
        catch (Exception)
        {
            // No readable working records: the next sources decide.
        }
        string working = RecordedArtifactSha256(database, source, out named);
        if (!IsSha256(expected))
            expected = working;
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
        string local = SafeRelativePath(workspace, MapField(entry, "localPath")),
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

    // Relabel of a file whose archive waits for Commit (restore-saar, or relabel-user after a failed publish): the
    // route works out the name from the archive name Q, as it did when the archive had already moved the file (an
    // archived file keeps its archive folder), and the move is chained in the ledger: P to the new name at Commit.
    // Nothing is done on the system folder. Null when relative names no waiting archive; other waiting moves are
    // refused as before.
    private string RelabelWaitingArchive(
        string systemId,
        string relative,
        string organization,
        string kind,
        string filename
    )
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = FindShareMoveEntry(records, relative);
        if (entry == null || MapField(entry, "shareMoveAction") != "archive")
            return null;
        string key = MapField(entry, "destination"),
            safeName = SafePart(filename, 180),
            extension = Path.GetExtension(key);
        if (
            !String.Equals(safeName, filename, StringComparison.Ordinal)
            || !String.Equals(Path.GetFileName(filename), filename, StringComparison.Ordinal)
        )
            throw new InvalidDataException("The relabeled evidence filename is invalid or too long.");
        if (
            (
                !extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            ) || !extension.Equals(Path.GetExtension(safeName), StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("The relabeled evidence filename must preserve the PDF or ZIP extension.");
        string publicDirectory;
        // local: true works out the folder name only; nothing is created on the system folder (Commit's copy does).
        RelabelEvidenceDestinationDirectory(
            systemId,
            Root(systemId),
            key,
            ValidOrganizationName(organization),
            ArtifactStorageFolder(kind),
            true,
            out publicDirectory
        );
        string destination = publicDirectory + "/" + safeName;
        var result = new Dictionary<string, object> { { "sha256", MapField(entry, "shareMoveSha256") } };
        if (SamePath(destination, key))
            result["alreadyCompleted"] = true;
        else if (IsOccupiedLocally(systemId, destination, LocallyOccupiedPaths(systemId, records)))
        {
            result["collision"] = true;
            result["existing"] = destination;
        }
        else
        {
            key = QueueShareMove(systemId, key, destination, "relabel", null, null, true);
            result["queued"] = true;
        }
        result["path"] = key;
        result["filename"] = Path.GetFileName(key);
        return json.Serialize(result);
    }

    // Kept with the waiting file move lines (PortableShareMovesAudit.cs) and appended at the next Commit, once per file.
    private void KeepLegacyHashLine(string workspace, string source)
    {
        List<ShareMoveAuditLine> stored = ReadShareMoveAudit(workspace);
        string key = LegacyHashAuditKey + source;
        if (stored.Any(line => SamePath(line.Key, key)))
            return;
        stored.Add(
            NewShareMoveAuditLine(key, "LEGACY HASH: " + source + " hashed from the system folder to queue archive")
        );
        WriteShareMoveAudit(workspace, stored);
    }
}
