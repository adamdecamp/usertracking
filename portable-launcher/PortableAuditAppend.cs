using System;
using System.IO;
using System.Threading;

// Writes entries at the end of a daily audit file, or an anchor at the end of the anchor log, with up to three tries.
//
// A try can fail after some or all of its bytes are in the file: the disk is full, the network share drops, or closing
// the file fails. Writing them again after that would leave half a line, or the same entries twice, and either breaks
// the chain for every computer. So the length the file had before the first try is kept, and each try first compares
// what follows it with the bytes to write:
// - nothing follows: they are written;
// - all of them follow, and nothing else: they are in the file, and the append is done;
// - a first part of them follows, and nothing else: the file is cut back to its earlier length and they are written;
// - anything else, or a file that is shorter now: the append stops with an error and the file is not changed.
// After the last failed try the same comparison takes out a part that was left.
//
// Every caller holds audit-chain.lock. A dropped share can lose it, so the comparison, the cut and the write use one
// open file that lets no other program write to it meanwhile.
internal sealed partial class PortableStorage
{
    private const int AuditAppendTries = 3;

    // Called with "open" before the file is opened, "write" before the bytes are written and "written" after, with the
    // open file (null for "open") and the bytes, so a test can make any of them fail.
    internal static Action<string, FileStream, byte[]> AuditAppendStepForTests { get; set; }

    private static void AuditAppendStep(string step, FileStream stream, byte[] bytes)
    {
        if (AuditAppendStepForTests != null)
            AuditAppendStepForTests(step, stream, bytes);
    }

    private static void AppendAuditBytes(string path, byte[] bytes)
    {
        AppendAuditBytes(path, bytes, -1);
    }

    // knownLength is the file's length as it was verified under the audit lock, or -1 to take it when the file is first
    // opened.
    private static void AppendAuditBytes(string path, byte[] bytes, long knownLength)
    {
        long start = knownLength;
        bool opened = false;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                WriteAuditTail(path, bytes, ref start, ref opened);
                return;
            }
            catch (IOException)
            {
                // A file that was never opened has nothing of ours, and may be on a share that cannot be reached.
                if (attempt >= AuditAppendTries)
                {
                    if (opened && SettleAuditTail(path, bytes, start))
                        return;
                    throw;
                }
            }
            catch (UnauthorizedAccessException)
            {
                if (opened && SettleAuditTail(path, bytes, start))
                    return;
                throw;
            }
            Thread.Sleep(75 * attempt);
        }
    }

    // One try. No buffer: a write that failed must not be made again when the file is closed.
    private static void WriteAuditTail(string path, byte[] bytes, ref long start, ref bool opened)
    {
        AuditAppendStep("open", null, bytes);
        using (
            var stream = OpenCompatibleFileStream(
                path,
                start > 0 ? FileMode.Open : FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read,
                1
            )
        )
        {
            if (start < 0)
                start = stream.Length;
            opened = true;
            int found = OwnAuditTail(stream, start, bytes);
            if (found < 0)
                throw new InvalidDataException(
                    Path.GetFileName(path)
                        + " was changed while an audit entry was being written to it, so the entry could not be"
                        + " confirmed. Nothing was removed from the file. Verify the audit log before you try again."
                );
            if (found == bytes.Length)
                return;
            if (start + bytes.Length > AuditFileLimit)
                throw new InvalidDataException(Path.GetFileName(path) + " exceeds the audit-log size limit.");
            if (found > 0)
                stream.SetLength(start);
            stream.Seek(start, SeekOrigin.Begin);
            AuditAppendStep("write", stream, bytes);
            stream.Write(bytes, 0, bytes.Length);
            FlushCompatible(stream);
            AuditAppendStep("written", stream, bytes);
        }
    }

    // After the last failed try: true when the file has all the bytes after all. A part of them is taken out, and a file
    // that is then empty, because it was made for them, is removed: an empty audit file is refused by every check. When
    // the file cannot be opened now, or holds anything else, it stays as it is.
    private static bool SettleAuditTail(string path, byte[] bytes, long start)
    {
        try
        {
            AuditAppendStep("open", null, bytes);
            using (
                var stream = OpenCompatibleFileStream(
                    path,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.Read | FileShare.Delete,
                    1
                )
            )
            {
                int found = OwnAuditTail(stream, start, bytes);
                if (found == bytes.Length)
                    return true;
                if (found > 0)
                    stream.SetLength(start);
                // Removed while it is still open here, so no other computer can have written to it since the comparison.
                if (found >= 0 && start == 0)
                    File.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    // How many of the first bytes are what follows start in the file, to its end; -1 when something else follows, or
    // when the file is shorter than start.
    private static int OwnAuditTail(FileStream stream, long start, byte[] bytes)
    {
        long length = stream.Length - start;
        if (length < 0 || length > bytes.Length)
            return -1;
        var tail = new byte[length];
        stream.Seek(start, SeekOrigin.Begin);
        for (int read = 0; read < tail.Length; )
        {
            int got = stream.Read(tail, read, tail.Length - read);
            if (got <= 0)
                throw new EndOfStreamException("The end of an audit file could not be read back.");
            read += got;
        }
        for (int index = 0; index < tail.Length; index++)
            if (tail[index] != bytes[index])
                return -1;
        return tail.Length;
    }
}
