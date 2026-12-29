using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Organize and Rename (Normalize, clear the REWORK marker) of a file on the system folder (local-first PR 8e; files no
// record names since PR 9a; in a Full Rescan run too since PR 9e). The organize and normalize routes (a Sync or
// user-panel call, single or batched) queue a move in the ledger (PortableShareMoves.cs) for a file that only the
// system folder holds, and change nothing there; Commit applies it (PortableShareMovesCommit.cs), also when no record
// names the file (such as most loose PDFs). Such a file, like one whose record has no hash or whose records give
// different ones, is read once when its move is queued (PortableShareMoveSource.cs), and an organize then refuses an
// invalid one. The canonical name is checked against local knowledge (IsOccupiedLocally): a name the records, the
// evidence map or the ledger hold is a collision, as the routes report it today. For a file that a record names nothing
// else is checked: a name taken only on the system folder is found at Commit and left for review, with the records put
// back to the old path and filename. For a file no record names, the name is looked up on the system folder as well
// (IsTakenOnSystemFolder), so another file that has it is a collision at once, as before PR 9a; one that takes it later
// is found at Commit. A file there with the same bytes is the file to move (a copy that a stopped Commit of another
// computer made, or a duplicate): the move is queued, and Commit finishes it by removing the file at the old name. An
// organize or rename of a file whose move waits chains onto it (OrganizeWaitingShareMove, RenameWaitingShareMove), so
// an organize and then a normalize in one Sync leave a single move P to R. In a Full Rescan run any new name is looked
// up on the system folder first, and one that a file has is a collision (IsNameTakenInRun). Files that are not in an
// organization's folder under Organizations/ (older layouts the ledger does not hold) move at once and stay that way.
// In a folder there whose name is not an organization's (a reserved name such as SAAR or Users), Commit, which keeps
// its receipts by organization, could not apply a move: a rename of a file no record names is done at once, and one of
// a file that a record names is refused, except in a Full Rescan run, which does it at once
// (ReservedFolderRenameRefusal, MovesAtOnceInRun). A rename that changes only letter case is a collision with the file
// itself: P and R name one file on the system folder, which a ledger move (copy, then remove P) cannot apply.
internal sealed partial class PortableStorage
{
    private const string OrganizeManagedRefusal =
        "Only active evidence or corrected REWORK-marked evidence can be organized by document type.";
    private const string RenameManagedRefusal = "Only active evidence or REWORK-marked evidence can be normalized.";
    private const string ReservedFolderRenameRefusal =
        "A record names this file, and its folder under Organizations is not an organization's folder. Rename it in a"
        + " Full Rescan.";

    // Null when the local copy holds the file or the route's own branch moves it (see the header).
    private string QueueCommittedOrganize(string systemId, string relative, string folder, bool fullRescanRun)
    {
        return QueueCommittedRelocation(
            systemId,
            relative,
            "organize",
            fullRescanRun,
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
    private string QueueCommittedRename(string systemId, string relative, string filename, bool fullRescanRun)
    {
        return QueueCommittedRelocation(
            systemId,
            relative,
            "rename",
            fullRescanRun,
            source => source.Substring(0, source.LastIndexOf('/') + 1) + ValidRenameFilename(source, filename)
        );
    }

    // canonicalOf checks the request and gives the canonical name for the file's committed path.
    private string QueueCommittedRelocation(
        string systemId,
        string relative,
        string action,
        bool fullRescanRun,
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
        if (
            !source.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase)
            || source.Split('/').Length < 3
            || MovesAtOnceInRun(fullRescanRun, source)
        )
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
        string workspace = LocalWorkspaceRoot(systemId);
        bool named,
            unreadable;
        string expected = ArchiveExpectedSha256(workspace, entry, source, null, out named, out unreadable);
        // An organize was refused just above. A rename is left to the route's own branch only for a file that no record
        // names (see the header): done at once for a file that one names, or may name, the records that Read-Only reads
        // would give a path with no file until the next Commit.
        if (!IsInOrganizationFolder(source))
        {
            if (
                String.Equals(canonical, source, StringComparison.Ordinal)
                || !(named || unreadable || LastCommittedRecordsMayName(workspace, source, out named))
            )
                return null;
            throw new InvalidDataException(ReservedFolderRenameRefusal);
        }
        if (
            String.Equals(canonical, source, StringComparison.Ordinal)
            || (action == "organize" && SamePath(canonical, source))
        )
            return json.Serialize(
                new Dictionary<string, object> { { resultKey, source }, { "alreadyCompleted", true } }
            );
        // Only the letter case changes: not a ledger move (see the header).
        if (SamePath(canonical, source))
        {
            if (!File.Exists(SafeRelativePath(Root(systemId), source)))
                throw new FileNotFoundException("The selected evidence file no longer exists.");
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { resultKey, source },
                    { "collision", true },
                    { "existing", canonical },
                }
            );
        }
        // A move left for review, including one of a file this computer has no local copy of, is answered first.
        Dictionary<string, object> keyed;
        RefuseMoveLeftForReview(records.TryGetValue(source, out keyed) ? keyed : null);
        // A file the working records dropped since the last Commit is still named by the records on the system folder:
        // Commit leaves its move for review when the records it publishes name neither path. It applies the move of a
        // file that no record was known to name.
        bool recorded = named || unreadable;
        if (!named)
            LastCommittedRecordsMayName(workspace, source, out named);
        bool legacy = !IsSha256(expected);
        ShareMoveStamp stamp = null;
        if (legacy)
            try
            {
                // No record names the file or gives its hash, or two give different ones: one counted read of the
                // system folder, never a write.
                expected = QueuedSourceSha256(
                    systemId,
                    source,
                    canonical,
                    action == "organize",
                    named && !unreadable,
                    out stamp,
                    fullRescanRun
                );
            }
            catch (FileNotFoundException)
            {
                throw new FileNotFoundException("The selected evidence file no longer exists.");
            }
        // Organize refused an invalid file; a local copy with the expected bytes is checked the same way.
        if (action == "organize")
            ValidateArchiveFromLocalCopy(workspace, entry, expected);
        var result = new Dictionary<string, object>();
        if (
            IsOccupiedLocally(systemId, canonical, LocallyOccupiedPaths(systemId, records))
            || (
                fullRescanRun
                    ? IsNameTakenInRun(systemId, canonical)
                    : !named && IsTakenOnSystemFolder(systemId, canonical, expected, QueuedLength(stamp, expected))
            )
        )
        {
            result[resultKey] = source;
            result["collision"] = true;
            result["existing"] = canonical;
            return json.Serialize(result);
        }
        result[resultKey] = QueueHashedShareMove(
            systemId,
            source,
            canonical,
            action,
            null,
            expected,
            named,
            stamp,
            null,
            RunHold(systemId, fullRescanRun, recorded)
        );
        result["queued"] = true;
        if (!named)
            result["unrecorded"] = true;
        result["sha256"] = MovedFileHashes(entry, expected);
        if (legacy && !(stamp != null && stamp.Staged))
        {
            KeepLegacyHashLine(workspace, source, action);
            result["legacyHash"] = true;
        }
        return json.Serialize(result);
    }

    // False for a folder under Organizations/ whose name is not a valid organization name.
    private static bool IsInOrganizationFolder(string relative)
    {
        try
        {
            PublicationOrganization(relative);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    // The last committed records still name a file the working records dropped since: the published records point at
    // it on the system folder. A local copy of them that is missing or fails its checks may name it too: true, with
    // named false (not known).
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
    private string RenameWaitingShareMove(string systemId, string relative, string filename, bool fullRescanRun)
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = FindShareMoveEntry(systemId, records, relative);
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
            // Back to the old name: the move is cancelled, not a clash with itself. Refused for a file no record names
            // while the system folder has it at the new name already (RefuseChangeOfMoveInPlace).
            RefuseRunMoveOfEarlierMove(systemId, entry, fullRescanRun);
            key = QueueShareMove(systemId, relative, canonical, "rename", null, null, true);
            WaitingMoveQueued(result, "cancelled");
        }
        else if (!idempotent && IsTakenForWaitingMove(systemId, records, entry, canonical, fullRescanRun))
        {
            result["collision"] = true;
            result["existing"] = canonical;
        }
        else
        {
            RefuseRunMoveOfEarlierMove(systemId, entry, fullRescanRun);
            key = QueueShareMove(systemId, relative, canonical, "rename", null, null, true);
            result["queued"] = true;
        }
        result["renamed"] = key;
        // The rename keeps a waiting relabel or restore-saar, which Commit applies only with a record.
        if (result.ContainsKey("queued") && AppliesWithoutRecord(entry))
            result["unrecorded"] = true;
        if (result.ContainsKey("queued"))
            result["sha256"] = MovedFileHashes(entry, null);
        return json.Serialize(result);
    }

    // The answer of a queued organize or rename gives the file's hashes, so the page points only the Document's own
    // records at the new path: those of its entry (null for a file the map did not have) and the hash its move was
    // queued with, which is checked against the file when the records at the old path give different ones
    // (QueuedSourceSha256). Unlike Try Again's answer it leaves out what the last committed records say of the old
    // path: two of them there with different hashes would both be the Document's.
    private static string[] MovedFileHashes(Dictionary<string, object> entry, string expected)
    {
        return ShareMoveIdentity(entry ?? new Dictionary<string, object>(), null, null, expected).ToArray();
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
