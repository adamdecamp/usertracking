using System;
using System.Collections.Generic;
using System.IO;

// The one read of a file whose move is queued with no recorded hash (local-first PR 9a): a file no record names, or an
// old record with no hash; Try Again reads a file no record names once more (RetrySha256). The bytes that are hashed
// are the bytes that are checked. The file's size and time are kept
// with the move (shareMoveSourceLength, shareMoveSourceTicks), so a Commit that finds both unchanged does not read the
// whole file again, as it trusts a publication receipt; the copy it makes is still verified by hash. They are stored
// only beside a hash of the file itself, never beside a recorded one, which can be that of the PDF inside a ZIP. The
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
    }

    // Reads source on the system folder once, never writes. validate: refuses a file that is not valid evidence. stamp is
    // null when the file changed while it was read. The new path is measured first, so a refused one costs no read.
    private string HashShareMoveSource(
        string systemId,
        string source,
        string destination,
        bool validate,
        out ShareMoveStamp stamp
    )
    {
        if (destination != null)
            RequireNewDocumentPathFits(systemId, destination, CommitMoveNameLength);
        string path = SafeRelativePath(Root(systemId), source),
            sha256;
        ShareMoveStamp before = StampOf(path);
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
