using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// What the move ledger (PortableShareMoves.cs) changes for routes: names a waiting move holds, which sessions may
// read the local copy, reads of a moved file, Open File Location, and the Archive and Organize routes for a file
// whose move waits for Commit (Rename's is in PortableShareMovesOrganize.cs). The name checks never open the system
// folder, except to look up the new name of a file no record names, and to read a file there that has the size of the
// file to move (IsTakenOnSystemFolder), to look up any new name in a Full Rescan run (IsNameTakenInRun), and to look
// for another file at an earlier name of a moved file that no record tells apart (IsNameOfAnotherFile); queueing reads
// it only to check a file that nothing has checked yet (ValidateRenamedSource). Also what share-move-review lists.
internal sealed partial class PortableStorage
{
#if RAPTOR_E2E
    // Tests only: systems mapped with Map alone, with no lease. Only MapForFullSession calls Map in the launcher, after
    // its lease is taken, and release builds keep no such set. Guarded by mapGate.
    private readonly HashSet<string> leaseFreeMappings = new HashSet<string>(StringComparer.Ordinal);
#endif

    // Called by Map under mapGate. Does nothing in a release build.
    private void NoteLeaseFreeMapping(string systemId)
    {
#if RAPTOR_E2E
        if (heldLeases.ContainsKey(systemId))
            leaseFreeMappings.Remove(systemId);
        else
            leaseFreeMappings.Add(systemId);
#endif
    }

    // Called by MapReadOnly under mapGate. Does nothing in a release build.
    private void ForgetLeaseFreeMapping(string systemId)
    {
#if RAPTOR_E2E
        leaseFreeMappings.Remove(systemId);
#endif
    }

    // Read routes use the local copy only while this launcher holds a lease for the system in memory: the page's Full
    // Access session or a running Commit job. Read-Only, a downgraded session and a leftover local copy read the
    // system folder. The check never reads the shared fence, so it holds through a network drop.
    private bool HoldsAnyLeaseLocally(string systemId)
    {
        lock (mapGate)
        {
#if RAPTOR_E2E
            if (leaseFreeMappings.Contains(systemId))
                return true;
#endif
            return heldLeases.ContainsKey(systemId);
        }
    }

    // Names no new file may take, from local knowledge only: map destinations, ledger sources, old copies not yet
    // removed and artifact paths in the working records. A ledger source counts until a Commit removes it.
    private HashSet<string> LocallyOccupiedPaths(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records
    )
    {
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Dictionary<string, object> item in records.Values)
        {
            foreach (string key in new[] { "destination", "shareSource" })
                if (!String.IsNullOrEmpty(MapField(item, key)))
                    occupied.Add(MapField(item, key));
            occupied.UnionWith(OldCopySources(item));
        }
        try
        {
            Dictionary<string, object> database = ReadLocalWorkspaceDatabase(LocalWorkspaceRoot(systemId));
            foreach (object user in ObjectArray(database["users"]))
            foreach (object artifact in ObjectArray(ObjectDictionary(user)["artifacts"]))
                if (!String.IsNullOrEmpty(MapField(ObjectDictionary(artifact), "path")))
                    occupied.Add(MapField(ObjectDictionary(artifact), "path").Replace('\\', '/'));
        }
        catch (Exception)
        {
            // Without readable working records, a clash with a recorded name is found at Commit instead.
        }
        return occupied;
    }

    // A local file never takes a name another Document holds (Fact 4): a committed or pending name in the evidence map,
    // a name the move ledger holds on the system folder, or a path in the working records, even with no local file
    // there. previous, the file's own name, is not a clash with itself, unless the ledger holds it too (HasNewLocalFile).
    // A PDF whose ZIP would have such a name is accepted: the ZIP gets another one (PortableShareMovesZipNames.cs).
    // Not local: a file that is moved on the system folder at once (PortableShareMovesRun.cs) takes no name the ledger
    // holds there; the route looks up the files itself.
    private bool LocalNameTaken(string systemId, bool local, string relative, string previous)
    {
        var records = ReadLocalEvidenceMap(systemId);
        return !local || SamePath(relative, previous)
            ? IsLedgerOccupied(records, relative)
            : IsOccupiedLocally(systemId, relative, LocallyOccupiedPaths(systemId, records));
    }

    // The backstop for every local registration (RegisterLocalEvidenceInMap): a local file never takes a name the
    // ledger holds and never replaces a ledger entry, so no local branch can overwrite or shadow a waiting move, a
    // review entry or an old copy. A new file that had such a name in the local copy gives no previous name here
    // (RegisterNewLocalEvidence).
    private static void RefuseLedgerOverwrite(
        Dictionary<string, Dictionary<string, object>> records,
        string localPath,
        string destination,
        string previousDestination
    )
    {
        Dictionary<string, object> previous;
        if (
            IsLedgerOccupied(records, destination)
            || (
                !String.IsNullOrWhiteSpace(previousDestination)
                && records.TryGetValue(previousDestination.Replace('\\', '/'), out previous)
                && HasShareLedgerFields(previous)
            )
            || records.Values.Any(item =>
                HasShareLedgerFields(item) && !IsMoveOnlyEntry(item) && SamePath(MapField(item, "localPath"), localPath)
            )
        )
            throw new InvalidDataException("Another file already has the name this file needs.");
    }

    private bool IsOccupiedLocally(string systemId, string relative, HashSet<string> occupied)
    {
        if (occupied.Contains(relative))
            return true;
        try
        {
            string local = SafeRelativePath(LocalWorkspaceRoot(systemId), relative);
            return File.Exists(local) || Directory.Exists(local);
        }
        catch (PathTooLongException)
        {
            return false;
        }
    }

    // Read resolution for a committed entry reached by its key, an alias or a waiting move's source: the verified
    // local copy, else the system-folder file where it is now (P while a move waits, else the entry's destination).
    private string CommittedEntryReadPath(
        string systemId,
        Dictionary<string, object> entry,
        Dictionary<string, Dictionary<string, object>> records,
        out string evidenceRoot
    )
    {
        string key = MapField(entry, "destination"),
            local = CommittedLocalEvidenceCopy(systemId, key, records);
        if (local != null)
        {
            evidenceRoot = LocalWorkspaceRoot(systemId);
            return local;
        }
        evidenceRoot = Root(systemId);
        return SafeRelativePath(evidenceRoot, MapField(entry, "shareSource") ?? key);
    }

    // A read of an old name of a committed Document (an alias kept by publication recovery or a chained move) reads
    // that Document, unless another file has the name by now (IsNameOfAnotherFile). Otherwise returns path, the
    // system-folder file the map resolution chose.
    private string CommittedAliasReadPath(
        string systemId,
        string relative,
        Dictionary<string, Dictionary<string, object>> records,
        string path,
        out string evidenceRoot
    )
    {
        string wanted = (relative ?? "").Replace('\\', '/');
        Dictionary<string, object> entry = records.ContainsKey(wanted)
            ? null
            : records.Values.FirstOrDefault(item =>
                !Convert.ToBoolean(item["pending"], CultureInfo.InvariantCulture)
                && HasAlias(item, wanted)
                && !IsNameOfAnotherFile(systemId, item, wanted)
            );
        if (entry != null)
            return CommittedEntryReadPath(systemId, entry, records, out evidenceRoot);
        evidenceRoot = Root(systemId);
        return path;
    }

    // Open File Location: while a move waits, the file is still at P on the system folder.
    private string WaitingShareMoveSource(string systemId, string relative)
    {
        Dictionary<string, object> entry = TryLedgerEntry(systemId, relative);
        return entry == null ? null : MapField(entry, "shareSource");
    }

    public string EvidenceLocationResult(string systemId, string relative)
    {
        var result = new Dictionary<string, object> { { "opened", true } };
        Dictionary<string, object> entry = TryLedgerEntry(systemId, relative);
        if (entry != null)
            result["movesAtCommit"] = MapField(entry, "destination");
        return json.Serialize(result);
    }

    // Archive of a file whose move waits for Commit: an idempotent hit for an archive, else a chain to the archive
    // name worked out from local knowledge. dropFromRecords: as for a file with no waiting move (QueueCommittedArchive).
    // Null when relative names no waiting move.
    private string ArchiveWaitingShareMove(
        string systemId,
        string relative,
        string requestedFilename,
        bool allowReworkSource,
        bool dropFromRecords
    )
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = FindShareMoveEntry(systemId, records, relative);
        if (entry == null)
            return null;
        if (!allowReworkSource && IsOrganizationReworkEvidencePath(MapField(entry, "destination")))
            throw new InvalidDataException(ArchiveManagedRefusal);
        string destination = null,
            bucket = null;
        if (MapField(entry, "shareMoveAction") != "archive")
            destination = LocalArchiveDestination(
                systemId,
                records,
                MapField(entry, "destination"),
                requestedFilename,
                out bucket
            );
        return json.Serialize(
            new Dictionary<string, object>
            {
                {
                    "archived",
                    QueueShareMove(systemId, relative, destination, "archive", bucket, null, !dropFromRecords)
                },
                { "queued", true },
            }
        );
    }

    private string LocalArchiveDestination(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string sourceRelative,
        string requestedFilename,
        out string bucket
    )
    {
        if (ContainsManagedStorageDirectory(sourceRelative))
            throw new InvalidDataException(
                "Only active evidence files can be moved to an organization Archive folder."
            );
        string root = Root(systemId);
        Tuple<string, string> organization = OrganizationStorageLocation(
            root,
            Path.Combine(root, sourceRelative.Replace('/', Path.DirectorySeparatorChar))
        );
        string filename = SafePart(Path.GetFileName(sourceRelative), 180),
            extension = filename.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase)
                ? ".pdf.zip"
                : Path.GetExtension(filename),
            archiveFilename = String.IsNullOrWhiteSpace(requestedFilename)
                ? filename
                : SafePart(requestedFilename, 180);
        if (
            String.IsNullOrWhiteSpace(extension)
            || !archiveFilename.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("The archive filename must preserve the PDF or ZIP evidence extension.");
        bool permanentSaar = IsSaarFilename(filename);
        bucket =
            permanentSaar ? "Permanent SAAR"
            : EvidenceOlderThanYears(filename, 5) ? "Superseded"
            : DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string directory = permanentSaar
            ? Path.Combine(organization.Item1, SafePart(organization.Item2, 60) + " SAAR Archive")
            : Path.Combine(organization.Item1, SafePart(organization.Item2, 60) + " Archive", bucket);
        return LocallyFreeArchivePath(systemId, records, root, directory, archiveFilename, extension);
    }

    // Only names on this computer count, and those that taken refuses: Commit takes another one when a different file has
    // this name on the system folder, and uses the copy that a stopped Commit left there.
    private string LocallyFreeArchivePath(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string root,
        string directory,
        string archiveFilename,
        string extension,
        Func<string, bool> taken = null
    )
    {
        RequireRoomToCopy(Path.Combine(directory, archiveFilename), CommitMoveNameLength);
        archiveFilename = FitFilenameForDirectory(directory, archiveFilename, extension);
        string folder = Relative(root, directory).Replace(Path.DirectorySeparatorChar, '/') + "/",
            workspace = LocalWorkspaceRoot(systemId);
        HashSet<string> occupied = LocallyOccupiedPaths(systemId, records);
        for (int index = 0; ; index++)
        {
            string destination = folder + ArchiveName(root, workspace, folder, archiveFilename, extension, index);
            if (!IsOccupiedLocally(systemId, destination, occupied) && (taken == null || !taken(destination)))
                return destination;
        }
    }

    // Organize of a file whose move waits for Commit. Null when relative names no waiting move.
    private string OrganizeWaitingShareMove(string systemId, string relative, string folder, bool fullRescanRun)
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = FindShareMoveEntry(systemId, records, relative);
        if (entry == null)
            return null;
        string safeFolder = SafePart(folder, 60),
            key = MapField(entry, "destination");
        if (
            !ArtifactDirectoryNames.Any(item => String.Equals(item, safeFolder, StringComparison.OrdinalIgnoreCase))
            || !String.Equals(safeFolder, folder, StringComparison.Ordinal)
        )
            throw new InvalidDataException("The evidence document-type folder is invalid.");
        if (ContainsManagedStorageDirectory(key) && !IsOrganizationReworkEvidencePath(key))
            throw new InvalidDataException(
                "Only active evidence or corrected REWORK-marked evidence can be organized by document type."
            );
        string organization = key.Split('/')[1],
            canonical =
                "Organizations/"
                + organization
                + "/"
                + OrganizationArtifactStorageFolder(safeFolder, organization)
                + "/"
                + Path.GetFileName(key);
        var result = new Dictionary<string, object>();
        bool idempotent = MapField(entry, "shareMoveAction") == "organize" && !SamePath(relative, key);
        if (SamePath(canonical, key))
            WaitingMoveQueued(result, "alreadyCompleted");
        else if (!idempotent && SamePath(canonical, MapField(entry, "shareSource")))
        {
            // Back to the old name: the move is cancelled, not a clash with itself. Refused for a file no record names
            // while the system folder has it at the new name already (RefuseChangeOfMoveInPlace).
            RefuseRunMoveOfEarlierMove(systemId, entry, fullRescanRun);
            key = QueueShareMove(systemId, relative, canonical, "organize", null, null, true);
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
            ValidateRenamedSource(systemId, entry, canonical, fullRescanRun);
            key = QueueShareMove(systemId, relative, canonical, "organize", null, null, true);
            result["queued"] = true;
        }
        result["organized"] = key;
        if (result.ContainsKey("queued"))
            result["sha256"] = MovedFileHashes(entry, null);
        return json.Serialize(result);
    }

    // An organize refuses an invalid file. A rename or a rework does not check one, so when the waiting move is one of
    // those, of a file with no recorded hash, its bytes are checked here, with one read of the file where it still is.
    private void ValidateRenamedSource(
        string systemId,
        Dictionary<string, object> entry,
        string canonical,
        bool fullRescanRun
    )
    {
        if (
            !IsMoveOnlyEntry(entry)
            || !new[] { "rename", "rework" }.Contains(MapField(entry, "shareMoveAction"), StringComparer.Ordinal)
            || (MapFlag(entry, "shareMoveRecordsNamedSource") && !entry.ContainsKey(ShareMoveTicksField))
        )
            return;
        RefuseMoveOfStoppedCommit(LocalWorkspaceRoot(systemId), entry);
        // Before the read: the old name may have no file any more, and the answer says why.
        RefuseChangeOfMoveInPlace(systemId, entry);
        ShareMoveStamp stamp;
        try
        {
            HashShareMoveSource(systemId, MapField(entry, "shareSource"), canonical, true, out stamp, fullRescanRun);
        }
        catch (FileNotFoundException)
        {
            throw new FileNotFoundException("The selected evidence file no longer exists.");
        }
    }

    // A relabel of a file whose waiting move it cannot chain onto (a restore-saar) refuses a file whose move waits, so
    // it is never moved on the system folder ahead of the ledger. So does Rework of a waiting file that is neither a PDF
    // nor a ZIP; for those two it changes the waiting move (ReworkWaitingShareMove).
    private void RefuseWaitingShareMove(string systemId, string relative)
    {
        if (TryLedgerEntry(systemId, relative) != null)
            throw new InvalidDataException(WaitingShareMoveRefusal);
    }

    private const string WaitingShareMoveRefusal =
        "This file moves at the next Commit. Commit first, then change it again.";

    // The items share-move-review lists (ShareMoveReview in PortableShareMovesRetire.cs).
    private static object[] ShareMoveReviewItems(Dictionary<string, Dictionary<string, object>> records)
    {
        var items = new List<object>();
        foreach (KeyValuePair<string, Dictionary<string, object>> pair in records)
        foreach (Dictionary<string, object> holder in OldCopyHolders(pair.Value))
        {
            if (holder.ContainsKey("shareMoveReview"))
            {
                Dictionary<string, object> review = ObjectDictionary(holder["shareMoveReview"]);
                bool oldCopy = IsOldCopyReview(holder);
                items.Add(
                    new Dictionary<string, object>
                    {
                        { "key", pair.Key },
                        { "kind", oldCopy ? "old-copy" : "move" },
                        { "path", oldCopy ? ReviewedPath(holder, pair.Key) : pair.Key },
                        { "intended", MapField(review, "intended") },
                        { "action", MapField(review, "action") },
                        { "reason", MapField(review, "reason") },
                        { "atUtc", MapField(review, "atUtc") },
                    }
                );
            }
            if (holder.ContainsKey("retireSource"))
                items.Add(
                    new Dictionary<string, object>
                    {
                        { "key", pair.Key },
                        { "kind", "retire-pending" },
                        { "path", MapField(holder, "retireSource") },
                        { "intended", pair.Key },
                        { "action", "retire" },
                        { "reason", "waiting to be removed at the next Commit" },
                        {
                            "attempts",
                            holder.ContainsKey("retireAttempts")
                                ? Convert.ToInt32(holder["retireAttempts"], CultureInfo.InvariantCulture)
                                : 0
                        },
                    }
                );
        }
        return items.Take(5000).ToArray();
    }
}
