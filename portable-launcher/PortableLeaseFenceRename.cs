using System;
using System.IO;
using System.Runtime.InteropServices;

// The Full Access record in the system folder (the fence, PortableLeaseFencing.cs) is put in place by one rename: the
// finished temporary file takes the record's name, and the file server replaces the old record in that one step. No
// other file is written this way. On some file servers File.Replace always fails, and AtomicWrite then copies the new
// record over the old one, which takes several times as many requests and can leave a part of a record when it is
// stopped. After a rename, whoever opens the record finds the whole old one or the whole new one.
//
// It is tried once for each fence write. When it is refused, AtomicWrite goes on with the same temporary file as it
// always did: File.Replace, then the copy, then its further tries. Windows refuses it with error 5 while another
// program has the record open, whatever sharing that program allowed, and when the record is marked read-only. Either
// way AtomicWrite reads the record back and compares it, as for every write.
//
// A renamed record keeps the temporary file's owner and permissions, which are those the System folder gives a new
// file, as the first record of a folder always had. Permissions set by hand on the old record alone are not kept.
internal sealed partial class PortableStorage
{
    private const uint MoveReplaceExisting = 1;

    // Without MOVEFILE_COPY_ALLOWED Windows never copies in place of the rename. Both names are in one folder and are
    // shorter than the .previous name beside them, so the path limits are those of every other write.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string existingName, string newName, uint flags);

#if RAPTOR_E2E
    // Called in place of the rename, with the temporary file and the record; answers a Windows error, 0 for done.
    internal static Func<string, string, int> FenceRenameForTests;
#endif

    // The rename itself: 0, or the Windows error it was refused with.
    internal static int RenameOver(string temporary, string path)
    {
        return MoveFileExW(temporary, path, MoveReplaceExisting) ? 0 : Marshal.GetLastWin32Error();
    }

    // True when the record is the new one; false when the rename was refused and the temporary file is still to be used.
    private static bool FenceRenamed(string temporary, string path, string expectedHash)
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
        // The file server may have made the rename although its answer was lost, so the record is read before anything
        // else is done to it. It names this session and its own generation, so the same bytes can only be this write's.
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
        // Nothing can be read and the temporary file is not found: the record may already be the new one. Copying now
        // could only write over it, so AtomicWrite waits and makes its next try with a new temporary file.
        if (found == null && !File.Exists(temporary))
            throw new IOException(
                "The Full Access record could not be read after its rename failed with Windows error " + error + "."
            );
        return false;
    }
}
