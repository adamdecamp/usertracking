using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The one read of a file whose move is queued with no recorded hash (local-first PR 9a): a file no record names, an
// old record with no hash, or records with different hashes; Try Again reads a file no record names once more
// (RetrySha256). A file that has none of its records' different hashes is still queued with a recorded one
// (QueuedSourceSha256). The bytes that are hashed are the bytes that are checked. The file's size and time are kept
// with the move (shareMoveSourceLength, shareMoveSourceTicks), so a Commit that finds both unchanged does not read the
// whole file again, as it trusts a publication receipt; the copy it makes is still verified by hash. They are stored
// only beside a hash of the file itself, never beside a recorded one, which can be that of the PDF inside a ZIP. Also
// the lookup of the new name of a file no record names on the system folder (IsTakenOnSystemFolder), and of the new
// name of its waiting move before that move is changed (IsTakenForWaitingMove, RefuseChangeOfMoveInPlace), and the
// refusal of a move while the local ZIP that Commit stored the file from still waits (RefuseMoveOfWaitingLocalZip). The
// path length of a queued move is checked in PortablePathLength.cs.
internal sealed partial class PortableStorage
{
    private const string ShareMoveLengthField = "shareMoveSourceLength";
    private const string ShareMoveTicksField = "shareMoveSourceTicks";

    private sealed class ShareMoveStamp
    {
        public string Sha256;
        public long Length;
        public long Ticks;

        // The bytes were read from the copy the scan staged, not from the system folder (StagedCopy).
        public bool Staged;
    }

    // Reads source on the system folder once, never writes. validate: refuses a file that is not valid evidence. stamp is
    // null when the file changed while it was read. The new path is measured first, so a refused one costs no read. In a
    // Full Rescan run the copy that the scan staged is read instead, when it is of the file as it is now.
    private string HashShareMoveSource(
        string systemId,
        string source,
        string destination,
        bool validate,
        out ShareMoveStamp stamp,
        bool fullRescanRun = false
    )
    {
        if (destination != null)
            RequireNewDocumentPathFits(systemId, destination, CommitMoveNameLength);
        string path = SafeRelativePath(Root(systemId), source),
            sha256;
        ShareMoveStamp before = StampOf(path);
        byte[] staged = fullRescanRun && before != null ? StagedCopy(systemId, source, path, before, validate) : null;
        if (staged != null)
        {
            before.Staged = true;
            before.Sha256 = Sha256Bytes(staged);
            stamp = before;
            return before.Sha256;
        }
        if (validate)
        {
            byte[] bytes = ReadAllBytesWithRetry(path, EvidenceLimit);
            string error;
            if (!TryValidateEvidenceBytes(bytes, path, out error))
                throw new InvalidDataException(
                    String.IsNullOrWhiteSpace(error) ? "The selected evidence file is invalid." : error
                );
            sha256 = Sha256Bytes(bytes);
        }
        else
            sha256 = FileHashWithRetry(path, EvidenceLimit);
        stamp = StampOf(path);
        if (before == null || stamp == null || before.Length != stamp.Length || before.Ticks != stamp.Ticks)
            stamp = null;
        else
            stamp.Sha256 = sha256;
        return sha256;
    }

    // The hash a move is queued with when no recorded one decides (ArchiveExpectedSha256): that of the file, read once.
    // When the working records name the file (named; false when they cannot be read) and give it different hashes, one
    // of them must be the file's: a ZIP of which a record gives the hash of the PDF inside (the ZIP is opened again for
    // that) is queued with that hash, so the record follows the move. A file that has none of their hashes was changed:
    // its move is queued with a recorded hash, so Commit reads the file and leaves it for review. No size and time are
    // kept beside a recorded hash (SetShareMoveStamp).
    private string QueuedSourceSha256(
        string systemId,
        string source,
        string destination,
        bool validate,
        bool named,
        out ShareMoveStamp stamp,
        bool fullRescanRun = false
    )
    {
        string read = HashShareMoveSource(systemId, source, destination, validate, out stamp, fullRescanRun);
        if (!named)
            return read;
        string[] recorded = ArtifactsAt(ReadLocalWorkspaceDatabase(LocalWorkspaceRoot(systemId)), source)
            .Select(artifact => MapField(artifact, "sha256"))
            .Where(IsSha256)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (recorded.Length == 0 || recorded.Contains(read, StringComparer.OrdinalIgnoreCase))
            return read;
        string path = SafeRelativePath(Root(systemId), source);
        return recorded.FirstOrDefault(sha256 => MatchesExpected(path, read, sha256)) ?? recorded[0];
    }

    // The hash Try Again queues a move with: the one it had. For a move that Commit applies with no record, of a file
    // this computer has no receipt for, that hash was read from the file when the move was queued, so the file is read
    // again here, as the queue reads it (an organize refuses one that is not valid evidence): a file left for review
    // because it changed is then moved as it is now. A file that is gone or cannot be read now keeps the hash it had,
    // and Commit says what it finds.
    private string RetrySha256(
        string systemId,
        Dictionary<string, object> entry,
        string source,
        string destination,
        string action,
        bool recordsNamedSource,
        out ShareMoveStamp stamp
    )
    {
        stamp = null;
        string known = MapField(entry, "publishedSha256") ?? MapField(entry, "sha256");
        if (recordsNamedSource || !IsMoveOnlyEntry(entry) || action == "relabel" || action == "restore-saar")
            return known;
        try
        {
            return HashShareMoveSource(systemId, source, destination, action == "organize", out stamp);
        }
        catch (PathTooLongException)
        {
            throw;
        }
        catch (IOException)
        {
            return known;
        }
        catch (UnauthorizedAccessException)
        {
            return known;
        }
    }

    // The queue reads a file no record names on the system folder (HashShareMoveSource), so its new name is looked up
    // there too, by the queue and by Try Again. Another file that has the name is a collision at once, as before
    // PR 9a, and no later request about that file is taken for the waiting move. A file with the bytes of the file to
    // move (sha256) is that file: the copy that a Commit of another computer made before it stopped, or a duplicate.
    // It does not have the name taken, and Commit finishes the move without a copy (ClassifyShareMove). The file at
    // the name is read only when it has the size of the file to move (length; -1 when that is not known), in one
    // attempt, and is never written; one that cannot be read now has the name taken. A name too long to look up is
    // not taken: the queue refuses it.
    private bool IsTakenOnSystemFolder(string systemId, string relative, string sha256, long length)
    {
        NewNameFile found = FileAtNewName(systemId, relative, sha256, length);
        return found == NewNameFile.Other || found == NewNameFile.Unread;
    }

    // The new name of a move chained onto a waiting one: taken by local knowledge, or, for a move that Commit applies
    // with no record, on the system folder. A name the move had before is not taken by its own records
    // (IsOwnEarlierName); it is then looked up on the system folder for every move, as each new name is in a Full Rescan
    // run.
    private bool IsTakenForWaitingMove(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string canonical,
        bool fullRescanRun = false
    )
    {
        long length;
        bool occupied = IsOccupiedLocally(systemId, canonical, LocallyOccupiedPaths(systemId, records)),
            own = occupied && IsOwnEarlierName(systemId, records, entry, canonical);
        return (occupied && !own)
            || (fullRescanRun && IsNameTakenInRun(systemId, canonical))
            || (
                (own || AppliesWithoutRecord(entry))
                && IsTakenOnSystemFolder(
                    systemId,
                    canonical,
                    MapField(entry, "shareMoveSha256"),
                    TryReceiptNumber(entry, ShareMoveLengthField, out length) ? length : -1
                )
            );
    }

    // What the system folder has at a name of a file no record names, whose bytes are sha256: no file (or the name is
    // too long to look up), that file, another file, or a file of its size that cannot be read now.
    private enum NewNameFile
    {
        None,
        Same,
        Other,
        Unread,
    }

    private NewNameFile FileAtNewName(string systemId, string relative, string sha256, long length)
    {
        try
        {
            string path = SafeRelativePath(Root(systemId), relative);
            var info = new FileInfo(path);
            if (!info.Exists)
                return NewNameFile.None;
            if (length < 0 ? info.Length > EvidenceLimit : info.Length != length)
                return NewNameFile.Other;
            ShareTouchProbe.Record("hash", path);
            using (Stream input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                return SamePath(Sha256Stream(input), sha256) ? NewNameFile.Same : NewNameFile.Other;
        }
        catch (PathTooLongException)
        {
            return NewNameFile.None;
        }
        catch (IOException)
        {
            return NewNameFile.Unread;
        }
        catch (UnauthorizedAccessException)
        {
            return NewNameFile.Unread;
        }
    }

    // Before a waiting move that Commit applies with no record is chained or cancelled (QueueHashedShareMove). While
    // the system folder already has the file at the move's new name (the same move committed by another operator,
    // the copy that another computer's Commit made before it stopped, or a duplicate), the move stays as it is,
    // and the next Commit finishes it there. Chained to another name, the move would leave that file behind with
    // nothing listing it; cancelled, the answer would say that the file is still at its old name, where it may not
    // be. Not refused for the copy that a Commit of this computer made before it stopped, while the old file is
    // still there: the journal of that Commit lists the copy, and the next Commit removes it (IsRedundantCopy).
    // Decided from the files and that journal each time, with the one read the queue makes of such a name; a file
    // of the same size that cannot be read now counts as that file. Never a write.
    private void RefuseChangeOfMoveInPlace(string systemId, Dictionary<string, object> entry)
    {
        if (!AppliesWithoutRecord(entry))
            return;
        long length;
        string key = MapField(entry, "destination");
        NewNameFile found = FileAtNewName(
            systemId,
            key,
            MapField(entry, "shareMoveSha256"),
            TryReceiptNumber(entry, ShareMoveLengthField, out length) ? length : -1
        );
        if (found != NewNameFile.Same && found != NewNameFile.Unread)
            return;
        if (
            MovesOfStoppedCommit(LocalWorkspaceRoot(systemId))
                .Exists(move =>
                    MapField(move, "moveId") == MapField(entry, "shareMoveId")
                    && SamePath(MapField(move, "destination"), key)
                ) && File.Exists(SafeRelativePath(Root(systemId), MapField(entry, "shareSource")))
        )
            return;
        throw new InvalidDataException(
            "A file is already at "
                + key
                + " on the system folder, where this file moves at the next Commit. Commit first, then change it again."
        );
    }

    // The size a file had when the queue or Try Again read it for the hash its move has (SetShareMoveStamp), else -1.
    private static long QueuedLength(ShareMoveStamp stamp, string sha256)
    {
        return stamp != null && SamePath(stamp.Sha256, sha256) ? stamp.Length : -1;
    }

    private static ShareMoveStamp StampOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new ShareMoveStamp { Length = info.Length, Ticks = info.LastWriteTimeUtc.Ticks } : null;
    }

    // expected: the hash the move is queued with.
    private static void SetShareMoveStamp(Dictionary<string, object> entry, ShareMoveStamp stamp, string expected)
    {
        entry.Remove(ShareMoveLengthField);
        entry.Remove(ShareMoveTicksField);
        if (stamp == null || !SamePath(stamp.Sha256, expected))
            return;
        entry[ShareMoveLengthField] = stamp.Length;
        entry[ShareMoveTicksField] = stamp.Ticks;
    }

    // True when the file still has the size and time the publication receipt gives.
    private static bool SameAsReceipt(Dictionary<string, object> entry, FileInfo info)
    {
        return HasSizeAndTime(entry, "sharedLength", "sharedLastWriteUtcTicks", info);
    }

    // True when the file still has the size and time it had when the queue code hashed it.
    private static bool SameAsQueued(Dictionary<string, object> entry, FileInfo info)
    {
        return HasSizeAndTime(entry, ShareMoveLengthField, ShareMoveTicksField, info);
    }

    private static bool HasSizeAndTime(
        Dictionary<string, object> entry,
        string lengthField,
        string ticksField,
        FileInfo info
    )
    {
        long length,
            ticks;
        return TryReceiptNumber(entry, lengthField, out length)
            && TryReceiptNumber(entry, ticksField, out ticks)
            && length == info.Length
            && ticks == info.LastWriteTimeUtc.Ticks;
    }

    // For ValidateShareMoveEntry. An older release that turns a move back leaves the two fields it does not know on an
    // entry with no waiting move; they are dropped there instead of refusing the map. On a waiting move both are whole
    // numbers, or both are absent.
    private static void ValidateShareMoveStamp(Dictionary<string, object> item, bool waiting)
    {
        if (!waiting)
        {
            item.Remove(ShareMoveLengthField);
            item.Remove(ShareMoveTicksField);
            return;
        }
        if (item.ContainsKey(ShareMoveLengthField) != item.ContainsKey(ShareMoveTicksField))
            throw InvalidShareMove("file move");
        foreach (string field in new[] { ShareMoveLengthField, ShareMoveTicksField })
            if (
                item.ContainsKey(field)
                && !(item[field] is int && (int)item[field] >= 0)
                && !(item[field] is long && (long)item[field] >= 0)
            )
                throw InvalidShareMove("file move");
    }

    // Refuses a move or Rework of source while a local ZIP that no record names waits for Commit and is that file: it
    // holds the same PDF, under the name that source has or was made of (IsConflictNameOf). A Commit stored it from a
    // folder such as the organization folder and failed to move the local file to Complete. The next Commit finds the
    // ZIP's place by the record of the stored file (CommitPlaceOfWaitingZip) and finishes it; once that record has
    // another name, or the ledger holds the place, no Commit can. A new file of that name has a record of its own or
    // another PDF. Without a record of source there is none to keep, and "Commit first" would not help: Commit refuses
    // the ZIP by itself then. The system folder is read only for a ZIP of that name without the expected hash.
    private void RefuseMoveOfWaitingLocalZip(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string source,
        string expected
    )
    {
        string workspace = LocalWorkspaceRoot(systemId),
            organization = String.Join("/", source.Split('/').Take(2)) + "/";
        string[] waiting = records
            .Values.Where(item => MapFlag(item, "pending"))
            .Select(item => MapField(item, "destination"))
            .Where(name =>
                name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && name.StartsWith(organization, StringComparison.OrdinalIgnoreCase)
                && !IsArchiveEvidencePath(name)
                && IsConflictNameOf(Path.GetFileName(source), Path.GetFileName(name))
            )
            .ToArray();
        if (waiting.Length == 0)
            return;
        Dictionary<string, object> database;
        try
        {
            database = ReadLocalWorkspaceDatabase(workspace);
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException)
                throw;
            // Without readable working records, the ZIP is not told from a new file with a record.
            return;
        }
        if (
            NamesWithZip(WithoutZip(source)).Any(path => ArtifactsAt(database, path).Any())
            && waiting.Any(name =>
                !NamesWithZip(WithoutZip(name)).Any(path => ArtifactsAt(database, path).Any())
                && IsStoredAs(
                    Root(systemId),
                    source,
                    expected,
                    RecordedPathUnder(workspace, MapField(records[name], "localPath"))
                )
            )
        )
            throw new InvalidDataException(
                "A local copy of this file still waits for Commit. Commit first, then change it again."
            );
    }

    // True when the ZIP at local is the file that expected is the hash of, or holds the PDF of the one at source on the
    // system folder: Commit keeps a ZIP that is there already with the same PDF, so its hash can be another. Also for a
    // local ZIP that cannot be read now, such as one another program has open: it may be that file.
    private static bool IsStoredAs(string sharedRoot, string source, string expected, string local)
    {
        string validationError;
        bool readable;
        if (local == null || !File.Exists(local))
            return false;
        if (!TryValidateEvidenceFile(local, out validationError, out readable))
            return !readable;
        if (LocalPublicationCandidateMatches(local, expected))
            return true;
        string stored = RecordedPathUnder(sharedRoot, source);
        return stored != null
            && ShareFileExists(sharedRoot, stored)
            && MatchesExpected(stored, null, EvidencePdfSha256(local));
    }

    // One move that cannot be planned or copied is left for review instead of stopping the first Commit: the file is
    // locked, denied or invalid, or a path is too long (a move queued before the path was measured, or while the system
    // folder had a shorter path). A path that may be too long only through the UNC path that stands in for a mapped
    // drive still pauses the background Commit (PathLengthEndsCommitJob).
    private bool IsShareMoveReviewError(string systemId, Exception error)
    {
        var tooLong = error as PathTooLongException;
        return tooLong != null
            ? !StandInMayBeTooLong(systemId, tooLong)
            : IsPerFileShareError(error) || error is InvalidDataException;
    }

    // What the review of such a move says. A path that is too long keeps its whole text: the end warns what a shorter
    // path to the system folder costs. With the words in front it fits a review's reason (ShareMoveReviewReasonLimit).
    private static string ShareMoveErrorText(Exception error)
    {
        return CleanLine(error.Message, error is PathTooLongException ? 400 : 200);
    }
}
