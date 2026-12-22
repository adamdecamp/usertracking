using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

// Path length. The launcher runs under the Windows path limits of 259 characters for a file and 247 for a folder; it has
// no support for longer paths. A Document's path on the system folder is also checked, with the same folders and name,
// under this computer's local copy, whose own folder is often the longer of the two, so either side can be the one that
// is too long.
//
// An action that gives a Document a new name or place asks here first, before it changes a file or the local evidence
// map, so a refusal leaves both as they were. Only new names are measured; a Document already stored is never refused
// for its present name. A path that leaves its root is refused as unsafe, however long it is.
//
// The file's name is kept beside the error (Exception.Data), not in its text: names of Documents hold people's names,
// and the text also goes to error reports and the Recovery Center. PathLengthMessage puts the name in front for the
// operator, and app/error-utils.ts leaves it out of the audit lines and error reports the page writes.
internal sealed partial class PortableStorage
{
    internal const int FilePathLimit = 259;

    // The temporary names Commit writes beside a Document on the system folder: .isut-<32>.tmp.zip for a new one
    // (TransferPublicationEvidence) and .isut-move-<32>.tmp for a waiting move (PortableShareMovesStage.cs).
    private const int CommitCopyNameLength = 46;
    private const int CommitMoveNameLength = 47;
    private const string PathLengthFileKey = "raptor-path-length-file";
    private const string PathLengthLocalKey = "raptor-path-length-local";
    private const string PathLengthOverKey = "raptor-path-length-over";
    private const string ShorterSystemPath =
        ", or reach the system folder by a shorter path, such as a drive letter; that starts a new local copy without your uncommitted changes.";
    private const string PathLengthFallback =
        "A file or folder path is too long for Windows (the limit is 259 characters for a file and 247 for a folder). Use a shorter file name or organization name. If the system folder is the long side, a shorter path to it, such as a drive letter, also helps.";

    // The folder names LocalWorkspaceFolder gives a local copy: the one it has, and the older one of a copy that could
    // not be moved yet (PortableLocalCopyPlace.cs).
    private static readonly Regex LocalCopyFolder = new Regex(
        @"\\(W\\[0-9a-f]{16}|Local Workspaces\\[0-9a-f]{24})(\\|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // For SafeRelativePath: the full path of relative under root. A path too long for Windows is refused before Windows
    // can say where it leads, so its parts are checked here: one that leaves the root is refused as unsafe.
    private static string FullPathUnder(string root, string relative)
    {
        try
        {
            return Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (PathTooLongException)
        {
            RefuseLeavingRoot(relative);
            throw PathLengthError(root, relative);
        }
    }

    // For Relative: the full form of path, which must be under prefix (the root with its separator).
    private static string FullScannedPath(string root, string prefix, string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (PathTooLongException)
        {
            string typed = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                start = path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? prefix
                : path.StartsWith(typed, StringComparison.OrdinalIgnoreCase) ? typed
                : null;
            if (start == null || LeavesRoot(path.Substring(start.Length)))
                throw new UnauthorizedAccessException("A scanned file is outside the mapped folder.");
            throw PathLengthError(root, path.Substring(start.Length));
        }
    }

    private static void RefuseLeavingRoot(string relative)
    {
        if (LeavesRoot(relative))
            throw new UnauthorizedAccessException("The requested file is outside the mapped system folder.");
    }

    // True when the parts of relative climb above where they start. Windows drops spaces after "..", and any other part
    // of dots only is counted as a climb too, so a doubtful path is refused.
    private static bool LeavesRoot(string relative)
    {
        int depth = 0;
        foreach (string part in relative.Split('/', '\\'))
        {
            string name = part.TrimEnd(' ');
            if (name.Length == 0 || name == ".")
                continue;
            depth += name.Trim('.', ' ').Length == 0 ? -1 : 1;
            if (depth < 0)
                return true;
        }
        return false;
    }

    // How many characters the full path of relative under root is over the limit; zero or less when it fits.
    private static int PathOver(string root, string relative)
    {
        return Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar).Length + 1 + relative.Length - FilePathLimit;
    }

    // A new name in one folder tree.
    private static void RequirePathFits(string root, string relative)
    {
        RefuseLeavingRoot(relative);
        if (PathOver(root, relative) > 0)
            throw PathLengthError(root, relative);
    }

    // A Document's new path on the system folder: it must fit there and under the local copy, and its folder on the
    // system folder must leave room for Commit's temporary name. When both sides are too long, the longer one is named.
    private void RequireNewDocumentPathFits(string systemId, string relative, int temporaryName = CommitCopyNameLength)
    {
        string local = LocalWorkspaceRoot(systemId),
            shared = Root(systemId);
        RefuseLeavingRoot(relative);
        int folder = FolderOver(shared, relative, temporaryName);
        if (folder > 0)
            throw PathLengthError(false, folder, true, relative);
        RequirePathFits(PathOver(local, relative) >= PathOver(shared, relative) ? local : shared, relative);
    }

    // How many characters the full path of name, a name of that length beside relative, is over the limit.
    private static int FolderOver(string root, string relative, int name)
    {
        return PathOver(root, relative.Substring(0, relative.Replace('\\', '/').LastIndexOf('/') + 1)) + name;
    }

    // The new path of a file an action moves in place. waiting: the file waits in the local copy for Commit, which will
    // write it at destination on the system folder, a PDF as its ZIP; otherwise it only moves under root.
    private void RequireDestinationFits(string systemId, string root, bool waiting, string destination, string previous)
    {
        if (SamePath(destination, previous))
            return;
        if (waiting)
            RequireNewDocumentPathFits(
                systemId,
                destination.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? destination + ".zip" : destination
            );
        else
            RequirePathFits(root, destination);
    }

    // Commit asks this before it replaces the PDF at source with the ZIP it stores as relative, so a Commit refused for
    // that ZIP's length leaves the PDF and the map as they were. A ZIP with the same PDF that is already there needs no
    // copy, so its folder needs no room for one. A PDF in a Complete folder is not published.
    private void RequireCommitZipFits(
        string systemId,
        string source,
        string relative,
        string pdfSha256,
        PublicationHashCache hashCache
    )
    {
        string local = LocalWorkspaceRoot(systemId),
            shared = Root(systemId);
        if (IsFinalCompleteLocalEvidencePath(local, source))
        {
            RequirePathFits(local, relative);
            return;
        }
        RefuseLeavingRoot(relative);
        bool stored = false;
        if (FolderOver(shared, relative, CommitCopyNameLength) > 0 && PathOver(shared, relative) <= 0)
        {
            string zip = SafeRelativePath(shared, relative),
                error;
            stored =
                File.Exists(zip) && TryValidateEvidenceFile(zip, out error) && SamePath(hashCache.Pdf(zip), pdfSha256);
        }
        RequireNewDocumentPathFits(systemId, relative, stored ? 0 : CommitCopyNameLength);
    }

    // A file about to be written at path, under root. noteLength is the length of what the name of the note kept beside
    // an unarchived PDF adds to the PDF's own name (PortableUnarchiveLocal.cs); 0 when no note is written.
    private static void RequireExtractedPdfFits(string root, string path, int noteLength)
    {
        int over = path.Length + noteLength - FilePathLimit;
        if (over <= 0)
            return;
        if (noteLength == 0)
            throw PathLengthError(LocalCopyFolder.IsMatch(root), over, false, path);
        throw PathLengthError(
            "The file's path in this computer's local copy is "
                + Characters(over)
                + " too long for the PDF and the note kept beside it (the limit is 259). The ZIP was not changed; its PDF can be copied out of it with File Explorer. Another drive letter does not help.",
            true,
            over,
            path
        );
    }

    // Commit asks this before it writes a temporary name beside destination, a full path on the system folder.
    private static void RequireRoomToCopy(string destination, int temporaryName)
    {
        int over = destination.LastIndexOf(Path.DirectorySeparatorChar) + 1 + temporaryName - FilePathLimit;
        if (over > 0)
            throw PathLengthError(false, over, true, destination);
    }

    // For FitFilenameForDirectory: directory has room for a name of room characters, too few for a shortened name.
    // besideOther: the file needs a name beside a different file that has its own name on the system folder. Commit's
    // temporary name does not fit there either, so no name can be written.
    private static PathTooLongException FolderRoomError(
        string directory,
        string filename,
        int room,
        int extension,
        bool besideOther
    )
    {
        bool local = LocalCopyFolder.IsMatch(directory);
        if (besideOther)
            return PathLengthError(local, directory.Length + 1 + CommitCopyNameLength - FilePathLimit, true, filename);
        if (room <= extension)
            return PathLengthError(local, extension + 1 - room, true, filename);
        return PathLengthError(
            "The file's path in "
                + Side(local)
                + " is "
                + Characters(filename.Length - room)
                + " too long: its folder leaves room for a file name of "
                + Characters(room)
                + ", ending included. Use a shorter file name or a shorter organization name"
                + (local ? ". Another drive letter does not help." : ShorterSystemPath),
            local,
            filename.Length - room,
            filename
        );
    }

    private static string Side(bool local)
    {
        return local ? "this computer's local copy" : "the system folder";
    }

    private static string Characters(int count)
    {
        return count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " character" : " characters");
    }

    private static PathTooLongException PathLengthError(string root, string relative)
    {
        return PathLengthError(LocalCopyFolder.IsMatch(root), Math.Max(1, PathOver(root, relative)), false, relative);
    }

    // folder: the folder alone is too long for the names written in it, so a shorter file name cannot help.
    private static PathTooLongException PathLengthError(bool local, int over, bool folder, string path)
    {
        return PathLengthError(
            folder
                ? "The file's folder in "
                    + Side(local)
                    + " is "
                    + Characters(over)
                    + " too long to write the file there. A shorter file name does not help. Use a shorter organization name"
                    + (local ? ". Another drive letter does not help." : ShorterSystemPath)
                : "The file's path in "
                    + Side(local)
                    + " is "
                    + Characters(over)
                    + " too long (the limit is 259). Use a shorter file name"
                    + (
                        local
                            ? "; the organization's name is part of the path too. Another drive letter does not help. A file from another computer can be renamed there."
                            : ShorterSystemPath
                    ),
            local,
            over,
            path
        );
    }

    // Every message starts "The file's ", which app/error-utils.ts looks for to leave out the name in front of it.
    private static PathTooLongException PathLengthError(string message, bool local, int over, string path)
    {
        var error = new PathTooLongException(message);
        error.Data[PathLengthFileKey] = CleanLine(path.Substring(path.LastIndexOfAny(new[] { '/', '\\' }) + 1), 180);
        error.Data[PathLengthLocalKey] = local;
        error.Data[PathLengthOverKey] = over;
        return error;
    }

    private static PathTooLongException FindPathTooLong(Exception error)
    {
        for (Exception current = error; current != null; current = current.InnerException)
            if (current is PathTooLongException)
                return (PathTooLongException)current;
        return null;
    }

    // What the operator reads for a path that is too long: the file, the side, by how much and what helps. Null when
    // the error, and every error inside it, is something else. An error that sums up others (a Commit whose files
    // failed) keeps its own text, which already names its files.
    internal static string PathLengthMessage(Exception error)
    {
        PathTooLongException tooLong = FindPathTooLong(error);
        if (tooLong == null)
            return null;
        string file = tooLong.Data[PathLengthFileKey] as string,
            text = file == null ? PathLengthFallback : "File \"" + file + "\": " + tooLong.Message;
        if (ReferenceEquals(tooLong, error))
            return text;
        string outer = CleanLine(error.Message, 1000);
        return file != null && outer.Contains(tooLong.Message) ? outer : outer + " " + text;
    }

    // For CommitJobFailure: true when a path that is too long ends the job, because no later run can do better. The job
    // pauses instead while its records may already be on the system folder, and while it reaches the system folder by a
    // UNC path that stands in for a mapped drive and only that longer path may be the reason
    // (PortableCommitJobShare.cs). message becomes the text for the operator either way.
    private bool PathLengthEndsCommitJob(CommitJob job, Exception error, ref string message)
    {
        PathTooLongException tooLong = FindPathTooLong(error);
        if (tooLong == null)
            return false;
        message = CleanLine(PathLengthMessage(error), 1400);
        return !CommitJobRecordsMayBeCommitted(job) && !StandInMayBeTooLong(job.SystemId, tooLong);
    }

    private bool StandInMayBeTooLong(string systemId, PathTooLongException tooLong)
    {
        string root = Root(systemId),
            stored = LocalWorkspaceKeyRoot(systemId);
        if (String.Equals(root, stored, StringComparison.OrdinalIgnoreCase))
            return false;
        object local = tooLong.Data[PathLengthLocalKey];
        // An error that does not say which side is too long may be about the stand-in.
        return local == null
            || (
                !(bool)local
                && (int)tooLong.Data[PathLengthOverKey] <= root.TrimEnd('\\').Length - stored.TrimEnd('\\').Length
            );
    }
}
