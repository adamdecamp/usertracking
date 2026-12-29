using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Rework of a file on the system folder (local-first PR 9b; in a Full Rescan run too since PR 9e). Nothing on the system
// folder changes when a file is marked REWORK:
// - a PDF gets a move in the ledger (PortableShareMoves.cs), action "rework", to the REWORK name in its organization's
//   folder, which Commit applies. The page drops the file from the records, so the move is queued as one of a file
//   that no record names (shareMoveRecordsNamedSource false), and Commit applies it when the records name neither path;
// - a ZIP is extracted into the local copy, and the ZIP stays (PortableReworkLocal.cs);
// - a file whose move waits is reworked too, whatever that move was: a PDF's move goes on to the REWORK name, and a
//   ZIP's keeps its new name. Either way it is a rework from then on: Commit applies it with no record, also when it
//   was a relabel or a restored SAAR, which it would otherwise leave for review.
//
// The page can stop before it has saved that it dropped the record. The records then name the old path still, and
// Commit cancels the move; or they give a name the waiting move had, and Commit points them at the new one. Either way
// they name the file, also when Commit leaves the move for review (KeepReviewedRecordsAtSource). A file reworked back to
// the name it has on the system folder has no waiting move any more, so the names the records may still give it are kept
// for the next Commit (KeepNamesOfCancelledRework).
//
// A move left for review is answered in the Recovery Center first. A name of a waiting move at which the local copy has
// a file of its own is refused, and so is a PDF over the evidence limit, which Commit could not copy. Files outside
// Organizations/ (older layouts), and ones in a folder there whose name is not an organization's, are reworked at once
// as before; a PDF in such a folder that a record names is refused, because the records that Read-Only reads would give
// a path with no file until the next Commit. Only a Full Rescan run reworks that one, at once
// (PortableShareMovesRun.cs).
internal sealed partial class PortableStorage
{
    private const string ReworkMissing = "The selected correction evidence no longer exists.";
    private const string ReservedFolderReworkRefusal =
        "A record names this file, and its folder under Organizations is not an organization's folder. Mark it REWORK in"
        + " a Full Rescan.";
    private const int ReworkNumberLimit = 1000;
    private const string ReworkTooLargeRefusal =
        "The file exceeds the 100 MB evidence limit, so a Commit cannot move it.";

    // Null when the local copy holds the file or the route's own branch reworks it (see the header).
    private string ReworkAtCommit(string systemId, string relative, bool fullRescanRun)
    {
        string source = (relative ?? "").Replace('\\', '/'),
            root;
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = WaitingMoveAt(systemId, records, source);
        if (entry != null)
            return ReworkWaitingShareMove(systemId, records, entry, source);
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
            || !IsPdfOrZip(source)
        )
            return null;
        entry = CommittedMapEntry(records, source);
        // An old name (alias) of a committed entry is trusted only while the system folder has no file at that name:
        // another computer may have put a file there, and then that file is the one to rework (a read only).
        if (entry != null && !records.ContainsKey(source) && File.Exists(SafeRelativePath(Root(systemId), source)))
            entry = null;
        if (entry != null)
            source = MapField(entry, "destination");
        if (ContainsManagedStorageDirectory(source))
            throw new InvalidDataException(ReworkManagedRefusal);
        // Answered in the Recovery Center first: Rework drops the file from the records.
        Dictionary<string, object> keyed;
        RefuseMoveLeftForReview(records.TryGetValue(source, out keyed) ? keyed : null);
        bool zip = source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (!IsInOrganizationFolder(source))
        {
            if (entry == null && !RecordsMayName(systemId, source))
                return null;
            if (!zip && fullRescanRun)
                return null;
            if (!zip)
                throw new InvalidDataException(ReservedFolderReworkRefusal);
        }
        return zip
            ? ReworkZipLocally(systemId, records, entry, source)
            : QueueRework(systemId, records, entry, source, fullRescanRun);
    }

    // True when the working or the last committed records name the file, or cannot be read.
    private bool RecordsMayName(string systemId, string source)
    {
        string workspace = LocalWorkspaceRoot(systemId);
        bool named,
            unreadable;
        ArchiveExpectedSha256(workspace, null, source, null, out named, out unreadable);
        return named || unreadable || LastCommittedRecordsMayName(workspace, source, out named);
    }

    // The move of a PDF that only the system folder holds. Rework is for a file that needs correcting, which may not
    // hold the bytes the records give, so the file is read once here whatever they say, and moved as it is now. One
    // that is not a valid PDF is accepted, as before. One over the evidence limit is refused, because Commit reads and
    // copies no such file.
    private string QueueRework(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string source,
        bool fullRescanRun
    )
    {
        string marked = ReworkPath(source, 0),
            workspace = LocalWorkspaceRoot(systemId),
            sha256;
        // Asked first: the read below tries a file that is not there several times.
        var info = new FileInfo(SafeRelativePath(Root(systemId), source));
        if (!info.Exists)
            throw new FileNotFoundException(ReworkMissing);
        if (SamePath(marked, source))
            return ReworkAnswer(source, "alreadyCompleted");
        if (info.Length > EvidenceLimit)
            throw new InvalidDataException(ReworkTooLargeRefusal);
        ShareMoveStamp stamp;
        try
        {
            // The first name is measured before the read, so a refused one costs none.
            sha256 = HashShareMoveSource(systemId, source, marked, false, out stamp, fullRescanRun);
        }
        catch (FileNotFoundException)
        {
            throw new FileNotFoundException(ReworkMissing);
        }
        HashSet<string> occupied = LocallyOccupiedPaths(systemId, records);
        string destination = FreeReworkPath(
            systemId,
            source,
            name =>
                IsOccupiedLocally(systemId, name, occupied)
                || IsTakenOnSystemFolder(systemId, name, sha256, QueuedLength(stamp, sha256))
        );
        bool named,
            recorded = SamePath(ArchiveExpectedSha256(workspace, entry, source, null, out named), sha256);
        destination = QueueHashedShareMove(systemId, source, destination, "rework", null, sha256, false, stamp);
        if (!recorded && !(stamp != null && stamp.Staged))
            KeepLegacyHashLine(workspace, source, "rework");
        return ReworkAnswer(destination, "queued");
    }

    // Rework of a file whose move waits, by its new name, its old one or a name in between (see the header).
    private string ReworkWaitingShareMove(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string relative
    )
    {
        string key = MapField(entry, "destination"),
            shareSource = MapField(entry, "shareSource");
        // The local copy may have a file of its own at any of these names (a new one, which daily Sync lists there),
        // and the system folder one at a name in between that is still the waiting file's (IsNameOfAnotherFile). That
        // file is then the one that was asked for, and the name is the waiting move's until the next Commit.
        string other =
            SamePath(relative, key) || SamePath(relative, shareSource)
                ? null
                : RecordedPathUnder(Root(systemId), relative);
        if (HasNewLocalFile(systemId, records, relative) || (other != null && File.Exists(other)))
            throw new InvalidDataException(WaitingShareMoveRefusal);
        if (ContainsManagedStorageDirectory(key))
            throw new InvalidDataException(ReworkManagedRefusal);
        if (!IsPdfOrZip(key))
            return null;
        // From here on as the queue will have it, so that the checks below are those of a move that Commit applies with
        // no record. Nothing is written before MarkShareMoveReworked or QueueShareMove.
        SetReworkAction(entry);
        RefuseMoveOfStoppedCommit(LocalWorkspaceRoot(systemId), entry);
        if (key.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // The PDF first: a ZIP that cannot be extracted keeps the move it has.
            string extracted = ReworkZipLocally(systemId, records, entry, key);
            MarkShareMoveReworked(systemId, key);
            return extracted;
        }
        if (SamePath(ReworkPath(key, 0), key))
        {
            // Asked again, or another move already gives the file its REWORK name.
            MarkShareMoveReworked(systemId, key);
            return ReworkAnswer(key, "queued", "alreadyCompleted");
        }
        string destination = FreeReworkPath(
            systemId,
            key,
            name => !SamePath(name, shareSource) && IsTakenForWaitingMove(systemId, records, entry, name)
        );
        bool back = SamePath(destination, shareSource);
        // The file never left its REWORK name on the system folder: the waiting move is cancelled.
        if (back)
            KeepNamesOfCancelledRework(systemId, entry, key, shareSource);
        destination = QueueShareMove(systemId, key, destination, "rework", null, null, false);
        return back ? ReworkAnswer(destination, "queued", "cancelled") : ReworkAnswer(destination, "queued");
    }

    // The local copy has a file that no Commit has published yet and that relative stands for: it is there, or it waits
    // for Commit and had that name before, as the routes look a local file up (ResolveLocalEvidencePathFromMap). The
    // local copy of a committed Document, which is asked for by the Document's name, does not count.
    private bool HasNewLocalFile(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string relative
    )
    {
        relative = relative.Replace('\\', '/');
        string root = LocalWorkspaceRoot(systemId),
            path = RecordedPathUnder(root, relative);
        return (
                path != null
                && File.Exists(path)
                && !records.Values.Any(item =>
                    !IsMoveOnlyEntry(item)
                    && !MapFlag(item, "pending")
                    && SamePath(MapField(item, "localPath"), relative)
                )
            )
            || records.Values.Any(item =>
                MapFlag(item, "pending")
                && HasAlias(item, relative)
                && File.Exists(RecordedPathUnder(root, MapField(item, "localPath")))
            );
    }

    // Registers a file of the local copy that had previousDestination there. The ledger may hold that name as well
    // (HasNewLocalFile): its entry is another Document's and stays, and the file keeps the name as an alias.
    private static void RegisterNewLocalEvidence(
        Dictionary<string, Dictionary<string, object>> records,
        string root,
        string physicalPath,
        string destination,
        string previousDestination,
        string hash
    )
    {
        string previous = (previousDestination ?? "").Replace('\\', '/');
        Dictionary<string, object> held;
        bool own = !records.TryGetValue(previous, out held) || !HasShareLedgerFields(held);
        RegisterLocalEvidenceInMap(records, root, physicalPath, destination, own ? previousDestination : null, hash);
        if (!own)
            SetAliases(records[destination.Replace('\\', '/')], new[] { previous });
    }

    // The REWORK name of a file in its organization's folder, with _1, _2 and so on for index 1 and up, as the route's
    // own branch names it.
    private static string ReworkPath(string source, int index)
    {
        string[] parts = source.Split('/');
        string filename = WithReworkMarker(parts[parts.Length - 1]),
            extension = Path.GetExtension(filename);
        return parts[0]
            + "/"
            + parts[1]
            + "/"
            + filename.Substring(0, filename.Length - extension.Length)
            + (index == 0 ? "" : "_" + index.ToString(CultureInfo.InvariantCulture))
            + extension;
    }

    // The first REWORK name that is not taken. A name also counts as taken when the system folder cannot be read
    // (FileAtNewName), as every name then does, so the folder is looked at again before the next number: Rework ends with
    // that error, and nothing is queued. Only a file that is there but cannot be read now has the name.
    private string FreeReworkPath(string systemId, string source, Func<string, bool> taken)
    {
        string root = Root(systemId);
        for (int index = 0; index < ReworkNumberLimit; index++)
        {
            string name = ReworkPath(source, index);
            if (!taken(name))
                return name;
            string path = RecordedPathUnder(root, name);
            if (path != null)
                ShareFileExists(root, path);
        }
        throw new InvalidDataException(
            "Too many files are already named " + Path.GetFileName(ReworkPath(source, 0)) + " with a number."
        );
    }

    // Rework drops the file from the records on purpose, so from here on its move needs none, and no review holds it.
    private static void SetReworkAction(Dictionary<string, object> entry)
    {
        SetShareMoveAction(entry, "rework", null);
        entry["shareMoveRecordsNamedSource"] = false;
        entry.Remove(ShareMoveHeldField);
    }

    // A waiting move that keeps its new name becomes a rework.
    private void MarkShareMoveReworked(string systemId, string key)
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry;
        if (
            !records.TryGetValue(key, out entry)
            || !HasPendingShareMove(entry)
            || (MapField(entry, "shareMoveAction") == "rework" && AppliesWithoutRecord(entry))
        )
            return;
        SetReworkAction(entry);
        WriteLocalEvidenceMap(systemId, records);
    }

    // The working records may give the file a name its waiting move had, until the page saves them without the file.
    // Such names are kept like that of a dismissed review (DismissShareMove), before the map write that drops the move:
    // a Commit whose records still have one points them back at source, where the file is. None is kept that the
    // working records, when they can be read, do not have.
    private void KeepNamesOfCancelledRework(
        string systemId,
        Dictionary<string, object> entry,
        string key,
        string source
    )
    {
        string workspace = LocalWorkspaceRoot(systemId),
            committedHash;
        Dictionary<string, object> committed,
            database = null;
        TryReadLocalWorkspaceBaseDatabase(workspace, out committed, out committedHash);
        HashSet<string> identity = ShareMoveIdentity(entry, committed, source);
        try
        {
            database = ReadLocalWorkspaceDatabase(workspace);
        }
        catch (Exception)
        {
            // Without readable working records every name is kept.
        }
        string[] given = Aliases(entry)
            .Concat(new[] { key })
            .Where(name => !SamePath(name, source) && (database == null || NamesOwnFile(database, name, identity)))
            .ToArray();
        if (given.Length == 0)
            return;
        List<ShareMoveName> names = ReadShareMoveNames(workspace);
        names.RemoveAll(name =>
            given.Contains(name.From, StringComparer.OrdinalIgnoreCase) && name.Identity.Any(identity.Contains)
        );
        names.AddRange(
            given.Select(from => new ShareMoveName
            {
                From = from,
                To = source,
                Identity = identity.ToArray(),
            })
        );
        WriteShareMoveNames(workspace, names);
    }

    // queued: only the local copy changed, and Commit does the rest. cancelled and alreadyCompleted as for a rename.
    private string ReworkAnswer(string path, params string[] flags)
    {
        var answer = new Dictionary<string, object>
        {
            { "reworked", path },
            { "extracted", false },
            { "sourceRemoved", false },
        };
        foreach (string flag in flags)
            answer[flag] = true;
        return json.Serialize(answer);
    }
}
