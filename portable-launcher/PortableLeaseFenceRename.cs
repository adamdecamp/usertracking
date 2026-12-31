using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

// Files in the system folder that are put in place by one rename: the finished temporary file takes the file's name, and
// the file server replaces the old file in that one step. On some file servers File.Replace always fails, and AtomicWrite
// then copies the new file over the old one, which takes several times as many requests and can leave a part of a file
// when it is stopped. After a rename, whoever opens the file finds the whole old one or the whole new one.
//
// They are the Full Access record (the fence, PortableLeaseFencing.cs) and, by AtomicReplace, the records file, its
// checksum, the list of catalog copies and the list of added files. When the rename is refused, the write goes on with
// the same temporary file as AtomicWrite always did: File.Replace, then the copy, then its further tries. So a stop can
// then still leave a part of a file, and no wait is added. Windows refuses the rename with error 5 while another program
// has the file open, whatever sharing that program allowed, and when the file is marked read-only. Either way the file is
// read back and compared, as for every write.
//
// A renamed file keeps the temporary file's owner and permissions, which are those its folder gives a new file, as the
// first one of a folder always had. Permissions set by hand on the old file alone are not kept.
internal sealed partial class PortableStorage
{
    private const uint MoveReplaceExisting = 1;

    // Once: the Full Access record, in the first try only and also when none is there yet.
    // EachTry: only onto a file that is there, so that a first one is moved into place and counted as new, as before.
    // Later tries rename too: what refused the first one, such as a virus scanner, may be gone after the wait, and the
    // copy is the way to avoid.
    private enum RenameFirst
    {
        No,
        Once,
        EachTry,
    }

    // As AtomicWrite, with the rename first. journal: the journal of the write of the records that this file is part of.
    private static void AtomicReplace(string path, byte[] bytes, string journal = null)
    {
        CommitFileBegins(path);
        try
        {
            WriteAndVerify(path, bytes, RenameFirst.EachTry, journal);
        }
        finally
        {
            CommitFileEnds();
        }
    }

    private sealed class WriteSettledException : IOException
    {
        public WriteSettledException()
            : base(
                "This write of the records stopped and was not tried again, because another R.A.P.T.O.R. with Full Access has finished or undone it since. Open the information system again to see which records are in the system folder."
            ) { }
    }

    // Asked before anything that a write of the records does late: each try after the first, the copy, and putting the
    // old file back after a copy that failed. The computer may have slept or lost its link since the write began, and
    // another one may have opened the folder with Full Access and saved. A save always removes the journal of a stopped
    // write first, or is refused (RecoverTransactions), so a journal that is gone ends this write at once: going on would
    // put these records over the ones saved since. A folder that cannot be listed counts as a failed try. A write whose
    // rename or File.Replace works in its first try asks nothing.
    // The checksum of the records file (path and bytes are given) is the exception: while the records file is the one it
    // belongs to, it is written without the journal too. The first try of the records file may have put it in place after
    // another launcher removed the journal, and without its checksum nothing could finish or undo that write.
    private static void RequireWriteUnsettled(string journal, string path = null, byte[] bytes = null)
    {
        if (journal == null)
            return;
        bool listed;
        try
        {
            listed = Directory
                .EnumerateFiles(
                    Path.GetDirectoryName(journal),
                    Path.GetFileName(journal),
                    SearchOption.TopDirectoryOnly
                )
                .Any();
            if (!listed && path != null && IsChecksumOfRecordsInPlace(path, bytes))
                return;
        }
        catch (UnauthorizedAccessException error)
        {
            throw new IOException(error.Message, error);
        }
        if (!listed)
            throw new WriteSettledException();
    }

    private static bool IsChecksumOfRecordsInPlace(string path, byte[] bytes)
    {
        if (!path.EndsWith(ManifestFilename + ".sha256", StringComparison.OrdinalIgnoreCase))
            return false;
        string records = path.Substring(0, path.Length - ".sha256".Length),
            hash = Sha256Bytes(ReadAllBytesWithRetry(records, ManifestLimit));
        return Encoding.ASCII.GetBytes(ManifestChecksumText(hash)).SequenceEqual(bytes);
    }

    private static bool MayRenameOver(RenameFirst renameFirst, int attempt, string path)
    {
        return renameFirst == RenameFirst.Once ? attempt == 0 : renameFirst == RenameFirst.EachTry && File.Exists(path);
    }

    // Without MOVEFILE_COPY_ALLOWED Windows never copies in place of the rename. Both names are in one folder and are
    // shorter than the .previous name beside them, so the path limits are those of every other write.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string existingName, string newName, uint flags);

#if RAPTOR_E2E
    // Called in place of the rename, with the temporary file and the file to replace; answers a Windows error, 0 for
    // done.
    internal static Func<string, string, int> FenceRenameForTests;
#endif

    // The rename itself: 0, or the Windows error it was refused with.
    internal static int RenameOver(string temporary, string path)
    {
        return MoveFileExW(temporary, path, MoveReplaceExisting) ? 0 : Marshal.GetLastWin32Error();
    }

    // True when the file is the new one; false when the rename was refused and the temporary file is still to be used.
    private static bool RenamedOver(string temporary, string path, string expectedHash)
    {
        int error;
#if RAPTOR_E2E
        if (FenceRenameForTests != null)
            error = FenceRenameForTests(temporary, path);
        else
#endif
            error = RenameOver(temporary, path);
        if (error == 0)
        {
            FencePlaced("rename");
            return true;
        }
        // The file server may have made the rename although its answer was lost, so the file is read before anything else
        // is done to it. With the bytes of this write in place nothing is left to do.
        string found = null;
        try
        {
            ShareTouchProbe.Record("read", path);
            found = Sha256Bytes(ReadFileBytes(path));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (String.Equals(found, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            FencePlaced("rename");
            return true;
        }
        FenceRenameRefused(error);
        // Nothing can be read and the temporary file is not found: the file may already be the new one. Copying now could
        // only write over it, so the write waits and makes its next try with a new temporary file.
        if (found == null && !File.Exists(temporary))
            throw new IOException(
                Path.GetFileName(path) + " could not be read after its rename failed with Windows error " + error + "."
            );
        return false;
    }
}
