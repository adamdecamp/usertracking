using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Relabel of a committed Document (local-first PR 8d). The relabel route (v9 relabel-user and restore-saar, a matched
// user of a Sync, a user-panel identity edit) queues a move in the ledger (PortableShareMoves.cs) for a file that only
// the system folder holds, and changes nothing there; Commit applies it (PortableShareMovesCommit.cs). A name that is
// taken only on the system folder is found at Commit and left for review, with the records put back to the old path and
// filename; in a Full Rescan run it is looked up at once and is a collision (PortableShareMovesRun.cs). A relabel of a
// file whose archive, relabel, organize, rename, rework or restore waits chains the move. Files outside Organizations/
// (older layouts the ledger does not hold) move at once.
internal sealed partial class PortableStorage
{
    private const string ShareMoveUnrecordedField = "shareMoveUnrecorded";

    // Waiting moves a relabel chains onto (organize and rename since PR 8e, rework since PR 9b, restore since
    // PR 9h). Any other is refused.
    private static readonly string[] RelabelChainActions =
    {
        "archive",
        "relabel",
        "organize",
        "rename",
        "rework",
        "restore",
    };

    // Null when the local copy holds the file or the file is outside Organizations/: the route's own branch relabels it.
    private string QueueCommittedRelabel(
        string systemId,
        string relative,
        string organization,
        string kind,
        string filename,
        string requestSha256,
        bool fullRescanRun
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
            || MovesAtOnceInRun(fullRescanRun, source)
        )
            return null;
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = CommittedMapEntry(records, source);
        // A file the map does not know (another computer, an older record) is looked for on the system folder: reads only.
        // So is an old name (alias) of a known one: another computer may have moved the file back to that name, and
        // then the file there is the one to move, not the map's.
        if ((entry == null || !records.ContainsKey(source)) && File.Exists(SafeRelativePath(Root(systemId), source)))
            entry = null;
        // One not at its recorded path is found by its hash, in the map and the ledger first and then in the published
        // catalog.
        else if (entry == null)
        {
            string found;
            try
            {
                found = ResolveRelabelEvidencePath(systemId, source, requestSha256, true, out root);
            }
            catch (FileNotFoundException)
            {
                return RelabelMissing(relative);
            }
            if (IsLocalWorkspaceRoot(systemId, root))
                return null;
            source = Relative(root, found).Replace(Path.DirectorySeparatorChar, '/');
            if (!source.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase))
                return null;
            // A file whose move waits is chained as a relabel of its waiting name is (RelabelChainActions).
            entry = WaitingMoveAt(systemId, records, source);
            if (entry != null)
            {
                string chained = RelabelWaitingShareMove(
                    systemId,
                    records,
                    entry,
                    organization,
                    kind,
                    filename,
                    fullRescanRun
                );
                if (chained != null)
                    return chained;
                throw new InvalidDataException(WaitingShareMoveRefusal);
            }
            entry = CommittedMapEntry(records, source);
        }
        if (entry != null)
            source = MapField(entry, "destination");
        // A move left for review, including one of a file this computer has no local copy of, is answered first.
        Dictionary<string, object> keyed;
        RefuseMoveLeftForReview(records.TryGetValue(source, out keyed) ? keyed : null);
        string workspace = LocalWorkspaceRoot(systemId);
        bool named;
        // The map, the working records, the last committed records, then the request: restore-saar sends no hash.
        string expected = ArchiveExpectedSha256(workspace, entry, source, requestSha256, out named);
        bool legacy = !IsSha256(expected);
        ShareMoveStamp stamp = null;
        if (legacy)
            try
            {
                // Records with no hash, or with different ones: one counted read of the system folder, never a write.
                expected = QueuedSourceSha256(systemId, source, null, false, named, out stamp, fullRescanRun);
            }
            catch (FileNotFoundException)
            {
                return RelabelMissing(relative);
            }
        Dictionary<string, object> result = RelabelInLedger(
            systemId,
            records,
            source,
            null,
            organization,
            kind,
            filename,
            expected,
            named,
            fullRescanRun,
            stamp
        );
        if (legacy && !(stamp != null && stamp.Staged) && result.ContainsKey("queued"))
        {
            KeepLegacyHashLine(workspace, source, "relabel");
            result["legacyHash"] = true;
        }
        return json.Serialize(result);
    }

    // Relabel of a file whose move waits for Commit (restore-saar after an archive, relabel-user after a failed
    // publish, two identity edits in one session, an identity edit after a Sync organized or renamed the file): the
    // name is worked out from the waiting move's name Q (an archived file keeps its archive folder) and the move is
    // chained in the ledger: P to the new name at Commit. Null when relative names no such waiting move.
    private string RelabelWaitingShareMove(
        string systemId,
        string relative,
        string organization,
        string kind,
        string filename,
        bool fullRescanRun
    )
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = FindShareMoveEntry(systemId, records, relative);
        return RelabelWaitingShareMove(systemId, records, entry, organization, kind, filename, fullRescanRun);
    }

    private string RelabelWaitingShareMove(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string organization,
        string kind,
        string filename,
        bool fullRescanRun
    )
    {
        if (
            entry == null
            || !RelabelChainActions.Contains(MapField(entry, "shareMoveAction") ?? "", StringComparer.Ordinal)
        )
            return null;
        return json.Serialize(
            RelabelInLedger(
                systemId,
                records,
                MapField(entry, "destination"),
                MapField(entry, "shareSource"),
                organization,
                kind,
                filename,
                MapField(entry, "shareMoveSha256"),
                true,
                fullRescanRun
            )
        );
    }

    // The relabel name of key, worked out locally (nothing is created on the system folder; Commit's copy makes the
    // folders), then: already there, a move back to where the file still is (cancelled), a name the local copy, the
    // records or the ledger hold, or in a Full Rescan run the system folder has (collision, as the route reports it),
    // or a queued move. shareSource: P of a waiting move.
    private Dictionary<string, object> RelabelInLedger(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string key,
        string shareSource,
        string organization,
        string kind,
        string filename,
        string expected,
        bool named,
        bool fullRescanRun,
        ShareMoveStamp stamp = null
    )
    {
        string safeName = SafePart(filename, 180),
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
        var result = new Dictionary<string, object> { { "sha256", expected } };
        if (SamePath(destination, key))
        {
            result["alreadyCompleted"] = true;
            // Asked again while the relabel still waits (an Apply that stopped and is sent again): the answer says so.
            if (shareSource != null && MapField(records[key], "shareMoveAction") == "relabel")
                result["queued"] = true;
        }
        else if (shareSource != null && SamePath(destination, shareSource))
        {
            // Back to where the file still is on the system folder: the move is cancelled, not a clash with itself.
            key = QueueShareMove(systemId, key, destination, "relabel", null, expected, named);
            result["cancelled"] = true;
        }
        else if (
            IsOccupiedLocally(systemId, destination, LocallyOccupiedPaths(systemId, records))
            || (fullRescanRun && IsNameTakenInRun(systemId, destination))
        )
        {
            result["collision"] = true;
            result["existing"] = destination;
        }
        else
        {
            RequireNewDocumentPathFits(systemId, destination, CommitMoveNameLength);
            LocalIntakeDirectory(systemId, ValidOrganizationName(organization));
            key = QueueHashedShareMove(
                systemId,
                key,
                destination,
                "relabel",
                null,
                expected,
                named,
                stamp,
                null,
                RunHold(systemId, fullRescanRun && shareSource == null, named)
            );
            result["queued"] = true;
        }
        result["path"] = key;
        result["filename"] = Path.GetFileName(key);
        return result;
    }

    // A matched document that Apply gives the name of its user and leaves out of the records on purpose, as the user
    // has one as new or newer. relative: the name its relabel waits under. Commit then applies that relabel with
    // neither name in the records (AppliesWithoutRecord); the move keeps this through a review and Try Again, and
    // loses it when it is chained to another name (QueueHashedShareMove).
    private string LeaveRelabelUnrecorded(string systemId, string relative, string filename)
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = FindShareMoveEntry(systemId, records, relative);
        string key = entry == null ? null : MapField(entry, "destination");
        if (
            entry == null
            || MapField(entry, "shareMoveAction") != "relabel"
            || !SamePath(Path.GetFileName(key), filename)
        )
            throw new InvalidDataException("No relabel of this file to that name waits for Commit.");
        if (!MapFlag(entry, ShareMoveUnrecordedField))
        {
            entry[ShareMoveUnrecordedField] = true;
            WriteLocalEvidenceMap(systemId, records);
        }
        return json.Serialize(
            new Dictionary<string, object>
            {
                { "path", key },
                { "filename", Path.GetFileName(key) },
                { "queued", true },
            }
        );
    }

    private string RelabelMissing(string relative)
    {
        return json.Serialize(new Dictionary<string, object> { { "path", relative }, { "missing", true } });
    }

    // The committed entry relative names, by its key or an old name (alias). Null for a pending file, a move-only entry
    // and a name the map does not know.
    private static Dictionary<string, object> CommittedMapEntry(
        Dictionary<string, Dictionary<string, object>> records,
        string relative
    )
    {
        Dictionary<string, object> entry;
        if (records.TryGetValue(relative, out entry))
            return MapFlag(entry, "pending") || IsMoveOnlyEntry(entry) ? null : entry;
        return records.Values.FirstOrDefault(item =>
            !MapFlag(item, "pending") && !IsMoveOnlyEntry(item) && HasAlias(item, relative)
        );
    }

    // A move left for review is answered in the Recovery Center before the file is moved again.
    private static void RefuseMoveLeftForReview(Dictionary<string, object> entry)
    {
        if (
            entry != null
            && entry.ContainsKey("shareMoveReview")
            && ShareMoveActions.Contains(
                MapField(ObjectDictionary(entry["shareMoveReview"]), "action") ?? "",
                StringComparer.Ordinal
            )
        )
            throw new InvalidDataException(
                "This file has a move left for review. Choose Try Again or Keep Where It Is in the Recovery Center first."
            );
    }

    // The relabel fallback for a stale record, used only when the relabel is queued: committed Documents the local
    // evidence map knows in the organization, and those whose move waits (by their waiting name and the move's hash),
    // matched by hash (or by name when there is no hash) as the published catalog is, so the catalog on the system
    // folder is not read for them. Their place on the system folder is the map's; the queued move's hash check at
    // Commit covers it.
    private List<Tuple<string, string>> RelabelMapCandidates(
        string systemId,
        string organization,
        string requestedName,
        string expected
    )
    {
        string sharedRoot = Root(systemId);
        var candidates = new List<Tuple<string, string>>();
        foreach (Dictionary<string, object> item in ReadLocalEvidenceMap(systemId).Values)
        {
            string path = MapField(item, "destination") ?? "";
            string[] parts = path.Split('/');
            bool waiting = HasPendingShareMove(item);
            if (
                MapFlag(item, "pending")
                || (!waiting && (IsMoveOnlyEntry(item) || HasShareLedgerFields(item)))
                || parts.Length < 3
                || !parts[0].Equals("Organizations", StringComparison.OrdinalIgnoreCase)
                || !parts[1].Equals(organization ?? "", StringComparison.OrdinalIgnoreCase)
                || ContainsManagedStorageDirectory(path)
                || !(
                    RelabelEvidenceIdentityMatches(
                        requestedName,
                        Path.GetFileName(path),
                        expected,
                        MapField(item, waiting ? "shareMoveSha256" : "publishedSha256")
                    )
                    || (
                        !waiting
                        && RelabelEvidenceIdentityMatches(
                            requestedName,
                            Path.GetFileName(path),
                            expected,
                            MapField(item, "pdfSha256")
                        )
                    )
                )
            )
                continue;
            candidates.Add(Tuple.Create(sharedRoot, SafeRelativePath(sharedRoot, path)));
        }
        return candidates;
    }
}
