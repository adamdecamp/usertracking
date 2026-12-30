using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

// Writes entries at the end of a daily audit file, or an anchor at the end of the anchor log, with up to three tries.
//
// A try can fail after some or all of its bytes are in the file: the disk is full, the network share drops, or closing
// the file fails. Writing them again after that would leave half a line, or the same entries twice, and either breaks
// the chain for every computer. So the caller gives the length the file had when its content was verified under the audit
// lock (0 when there was no file), and each try, the first too, compares what follows it with the bytes to write:
// - nothing follows: they are written;
// - all of them follow, and nothing else: they are in the file, and the append is done;
// - a first part of them follows, and nothing else: the file is cut back to its earlier length and they are written;
// - anything else, or a file that is shorter now: the append stops with an error and the file is not changed.
// After the last failed try the same comparison takes out a part that was left. Verify and the Audit Log viewer read the
// files without the audit lock and keep a writer out meanwhile, so that clean-up is tried again for a few seconds.
//
// Every caller holds audit-chain.lock. A dropped share can lose it, so the comparison, the cut and the write use one
// open file that lets no other program write to it meanwhile.
internal sealed partial class PortableStorage
{
    private const int AuditAppendTries = 3;

    // How long the clean-up is tried again. Another computer waits about 10 seconds for the audit lock.
    private const int AuditSettleMilliseconds = 5000;

    // Called with "open" before the file is opened, "write" before the bytes are written and "written" after, with the
    // open file (null for "open") and the bytes, so a test can make any of them fail.
    internal static Action<string, FileStream, byte[]> AuditAppendStepForTests { get; set; }

    private static void AuditAppendStep(string step, FileStream stream, byte[] bytes)
    {
        if (AuditAppendStepForTests != null)
            AuditAppendStepForTests(step, stream, bytes);
    }

    // The length as the server gives it to a file that is opened now. Windows can answer a question about a file on a
    // share by its name from a memory that is some seconds old, and then an entry another computer has just added is
    // missing from the length. otherwise is the answer when the file cannot be opened; the append compares the length
    // with the file again before it writes.
    private static long OpenedAuditFileLength(string path, long otherwise)
    {
        try
        {
            using (
                var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    1
                )
            )
                return stream.Length;
        }
        catch (IOException)
        {
            return otherwise;
        }
        catch (UnauthorizedAccessException)
        {
            return otherwise;
        }
    }

    // start is the file's length as it was verified under the audit lock, 0 when there was no file.
    private static void AppendAuditBytes(string path, byte[] bytes, long start)
    {
        // True once the file may hold something of this append: a new file, or a write that was begun.
        bool touched = false;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                WriteAuditTail(path, bytes, start, ref touched);
                return;
            }
            catch (IOException)
            {
                if (attempt >= AuditAppendTries)
                {
                    if (touched && SettleAuditTail(path, bytes, start))
                        return;
                    throw;
                }
            }
            catch (UnauthorizedAccessException)
            {
                if (touched && SettleAuditTail(path, bytes, start))
                    return;
                throw;
            }
            Thread.Sleep(75 * attempt);
        }
    }

    // One try. No buffer: a write that failed must not be made again when the file is closed.
    private static void WriteAuditTail(string path, byte[] bytes, long start, ref bool touched)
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
            touched |= start == 0;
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
            touched = true;
            AuditAppendStep("write", stream, bytes);
            stream.Write(bytes, 0, bytes.Length);
            FlushCompatible(stream);
            AuditAppendStep("written", stream, bytes);
        }
    }

    // After the last failed try: true when the file has all the bytes after all. A part of them is taken out, and a file
    // that is then empty, because it was made for them, is removed: an empty audit file is refused by every check. When
    // the file holds anything else, or cannot be opened for AuditSettleMilliseconds, it stays as it is.
    private static bool SettleAuditTail(string path, byte[] bytes, long start)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return AuditTailComplete(path, bytes, start);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (waited.ElapsedMilliseconds >= AuditSettleMilliseconds)
                return false;
            Thread.Sleep(250);
        }
    }

    private static bool AuditTailComplete(string path, byte[] bytes, long start)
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
            return false;
        }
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
