using System;
using System.Collections.Generic;
using System.IO;

// Organize and Rename (Normalize, clear the REWORK marker) of a committed Document (local-first PR 8e). Outside a
// Full Rescan run, the organize and normalize routes (a daily-Sync or user-panel call, single or batched) queue a
// move in the ledger (PortableShareMoves.cs) for a file that only the system folder holds and that the records name
// (the working records, or the last committed ones), and change nothing there; Commit applies it
// (PortableShareMovesCommit.cs). The canonical name is checked against local knowledge only (IsOccupiedLocally): a
// name the records, the evidence map or the ledger hold is a collision, as the routes report it today; a name taken
// only on the system folder is found at Commit and left for review, with the records put back to the old path and
// filename. An organize or rename of a file whose move waits chains onto it (OrganizeWaitingShareMove,
// RenameWaitingShareMove), so an organize and then a normalize in one Sync leave a single move P to R. A Full Rescan
// run, files outside Organizations/ (older layouts the ledger does not hold) and system-folder files no record names
// (such as most loose PDFs the Document Renamer lists) still move at once until PR 9, as Commit applies a move only
// while a record names it; while the records cannot be read, the move is queued. A rename that changes only letter
// case is not queued either: P and R name one file on the system folder, which a ledger move (copy, then remove P)
// cannot apply, so the route's own branch answers it as before.
internal sealed partial class PortableStorage
{
    private const string OrganizeManagedRefusal =
        "Only active evidence or corrected REWORK-marked evidence can be organized by document type.";
    private const string RenameManagedRefusal = "Only active evidence or REWORK-marked evidence can be normalized.";

    // Null when the local copy holds the file or the route's own branch moves it (see the header).
    private string QueueCommittedOrganize(string systemId, string relative, string folder)
    {
        return QueueCommittedRelocation(
            systemId,
            relative,
            "organize",
            source =>
                "Organizations/"
                + source.Split('/')[1]
                + "/"
                + OrganizationArtifactStorageFolder(ValidOrganizeFolder(folder), source.Split('/')[1])
                + "/"
                + Path.GetFileName(source)
        );
    }

    // Null when the local copy holds the file or the route's own branch renames it (see the header).
    private string QueueCommittedRename(string systemId, string relative, string filename)
    {
        return QueueCommittedRelocation(
            systemId,
            relative,
            "rename",
            source => source.Substring(0, source.LastIndexOf('/') + 1) + ValidRenameFilename(source, filename)
        );
    }

    // canonicalOf checks the request and gives the canonical name for the file's committed path.
    private string QueueCommittedRelocation(
        string systemId,
        string relative,
        string action,
        Func<string, string> canonicalOf
    )
    {
        string source = (relative ?? "").Replace('\\', '/'),
            root;
        try
        {
            if (ResolveLocalEvidencePath(systemId, source, out root) != null)
                return null;
        }
        catch (FileNotFoundException)
        {
            // A pending local file that is gone: the route's own branch reports it as before.
            return null;
        }
        if (!source.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase))
            return null;
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = CommittedMapEntry(records, source);
        // An old name (alias) of a committed entry is trusted only while the system folder has no file at that name:
        // another computer may have moved the file back there, and then that file is the one to move (a read only).
        if (entry != null && !records.ContainsKey(source) && File.Exists(SafeRelativePath(Root(systemId), source)))
            entry = null;
        if (entry != null)
            source = MapField(entry, "destination");
        RefuseManagedRelocation(source, action);
        string canonical = canonicalOf(source),
            resultKey = action == "organize" ? "organized" : "renamed";
        if (
            String.Equals(canonical, source, StringComparison.Ordinal)
            || (action == "organize" && SamePath(canonical, source))
        )
            return json.Serialize(
                new Dictionary<string, object> { { resultKey, source }, { "alreadyCompleted", true } }
            );
        // Only the letter case changes: not a ledger move (see the header).
        if (SamePath(canonical, source))
            return null;
        // A move left for review, including one of a file this computer has no local copy of, is answered first.
        Dictionary<string, object> keyed;
        RefuseMoveLeftForReview(records.TryGetValue(source, out keyed) ? keyed : null);
        string workspace = LocalWorkspaceRoot(systemId);
        bool named,
            workingUnreadable,
            baseNamed = false;
        string expected = ArchiveExpectedSha256(workspace, entry, source, null, out named, out workingUnreadable);
        // A file no record names moves at once (see the header): Commit would leave its move for review. Records that
        // cannot be read may name it, so its move is queued then (fail closed), with the hash read from the file.
        if (!named && !workingUnreadable && !LastCommittedRecordsMayName(workspace, source, out baseNamed))
            return null;
        bool legacy = !IsSha256(expected);
        if (legacy)
            try
            {
                // Old records with no hash: one counted read of the system folder, never a write.
                expected = FileHashWithRetry(SafeRelativePath(Root(systemId), source), EvidenceLimit);
            }
            catch (FileNotFoundException)
            {
                throw new FileNotFoundException("The selected evidence file no longer exists.");
            }
        // Organize refused an invalid file; a local copy with the expected bytes is checked the same way.
        if (action == "organize")
            ValidateArchiveFromLocalCopy(workspace, entry, expected);
        var result = new Dictionary<string, object>();
        if (IsOccupiedLocally(systemId, canonical, LocallyOccupiedPaths(systemId, records)))
        {
            result[resultKey] = source;
            result["collision"] = true;
            result["existing"] = canonical;
            return json.Serialize(result);
        }
        result[resultKey] = QueueShareMove(systemId, source, canonical, action, null, expected, named || baseNamed);
        result["queued"] = true;
        if (legacy)
        {
            KeepLegacyHashLine(workspace, source, action);
            result["legacyHash"] = true;
        }
        return json.Serialize(result);
    }

    // The last committed records still name a file the working records dropped since: the published records point at
    // it on the system folder, so its move is queued too and Read-Only never meets a recorded path with no file. A
    // local copy of them that is missing or fails its checks may name it too: true, with named false (not known).
    private bool LastCommittedRecordsMayName(string workspace, string source, out bool named)
    {
        Dictionary<string, object> database;
        string baseHash;
        named = false;
        if (!TryReadLocalWorkspaceBaseDatabase(workspace, out database, out baseHash))
            return true;
        RecordedArtifactSha256(database, source, out named);
        return named;
    }

    // Rename of a file whose move waits for Commit (a normalize after an organize in one Sync, a rename after a
    // relabel): the new name goes in the waiting move's folder Q and the move is chained in the ledger: P to the new
    // name at Commit. A rename back to P cancels the move. Null when relative names no waiting move.
    private string RenameWaitingShareMove(string systemId, string relative, string filename)
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = FindShareMoveEntry(records, relative);
        if (entry == null)
            return null;
        string key = MapField(entry, "destination"),
            safeName = ValidRenameFilename(key, filename);
        // An archived file is not renamed: as on the system folder, the archive folder is refused.
        RefuseManagedRelocation(key, "rename");
        string canonical = key.Substring(0, key.LastIndexOf('/') + 1) + safeName;
        var result = new Dictionary<string, object>();
        bool idempotent = MapField(entry, "shareMoveAction") == "rename" && !SamePath(relative, key);
        // Asked again: the move still waits, so the answer says queued. A change of letter case only is a collision
        // with the file itself, as for a file with no waiting move: the waiting name keeps its case.
        if (String.Equals(canonical, key, StringComparison.Ordinal))
            WaitingMoveQueued(result, "alreadyCompleted");
        else if (SamePath(canonical, key))
        {
            result["collision"] = true;
            result["existing"] = key;
        }
        else if (!idempotent && SamePath(canonical, MapField(entry, "shareSource")))
        {
            // Back to where the file still is on the system folder: the move is cancelled, not a clash with itself.
            key = QueueShareMove(systemId, relative, canonical, "rename", null, null, true);
            WaitingMoveQueued(result, "cancelled");
        }
        else if (!idempotent && IsOccupiedLocally(systemId, canonical, LocallyOccupiedPaths(systemId, records)))
        {
            result["collision"] = true;
            result["existing"] = canonical;
        }
        else
        {
            key = QueueShareMove(systemId, relative, canonical, "rename", null, null, true);
            result["queued"] = true;
        }
        result["renamed"] = key;
        return json.Serialize(result);
    }

    // A repeat or a cancel of a waiting move changes only the local records, so its answer carries queued too: the
    // page's audit text then claims no move and no SHA-256 check on the system folder yet.
    private static void WaitingMoveQueued(Dictionary<string, object> result, string flag)
    {
        result[flag] = true;
        result["queued"] = true;
    }

    private static string ValidOrganizeFolder(string folder)
    {
        string safeFolder = SafePart(folder, 60);
        if (
            Array.FindIndex(
                ArtifactDirectoryNames,
                item => String.Equals(item, safeFolder, StringComparison.OrdinalIgnoreCase)
            ) < 0
            || !String.Equals(safeFolder, folder, StringComparison.Ordinal)
        )
            throw new InvalidDataException("The evidence document-type folder is invalid.");
        return safeFolder;
    }

    // The checks NormalizeEvidenceFilename makes on the name, for a file whose path is relative.
    private static string ValidRenameFilename(string relative, string filename)
    {
        string safeName = SafePart(filename, 180);
        if (
            !String.Equals(safeName, filename, StringComparison.Ordinal)
            || !String.Equals(Path.GetFileName(filename), filename, StringComparison.Ordinal)
        )
            throw new InvalidDataException("The normalized evidence filename is invalid or too long.");
        string sourceExtension = Path.GetExtension(relative ?? ""),
            targetExtension = Path.GetExtension(safeName);
        if (
            (
                !sourceExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                && !sourceExtension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            ) || !sourceExtension.Equals(targetExtension, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("The normalized filename must preserve the PDF or ZIP extension.");
        return safeName;
    }

    private static void RefuseManagedRelocation(string relative, string action)
    {
        if (ContainsManagedStorageDirectory(relative) && !IsOrganizationReworkEvidencePath(relative))
            throw new InvalidDataException(action == "organize" ? OrganizeManagedRefusal : RenameManagedRefusal);
    }
}
