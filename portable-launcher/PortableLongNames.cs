using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

// Names that are too long for this computer's local copy but not for the system folder. The records, the local evidence
// map, the move ledger and the saved move names hold each Document's path on the system folder. Another computer, whose
// local copy has a shorter path, can commit a Document whose path does not fit here. No file of the local copy can have
// such a name, so it only says that this computer has no file there: the name is kept as it is, the Document is read
// from the system folder, and Commit, Sync and other Documents go on (RecordedPathUnder).
//
// Only length is accepted. A path that is rooted, leaves its root or is malformed is refused as unsafe, however long it
// is. A Document is never reported as missing because its path is too long to look at: an action that must read or write
// the file is refused with the message in PortablePathLength.cs.
//
// The names Commit and Archive make themselves (_CONFLICT_, _N, a dated archive folder) are shortened to fit both the
// system folder and the local copy. When the local copy's folder leaves too little room for any name, a conflict or _N
// name fits the system folder only, as another computer's would.
internal sealed partial class PortableStorage
{
    private const int FolderPathLimit = 247;

    // Kept free in a shortened archive name for the _1 to _999 of a name that is taken.
    private const int ArchiveNumberLength = 4;

    // The full path of a recorded name under root, or null when it is only too long for this computer.
    private static string RecordedPathUnder(string root, string relative)
    {
        try
        {
            return SafeRelativePath(root, relative);
        }
        catch (PathTooLongException)
        {
            RequireSafeLongPath(root, relative);
            return null;
        }
    }

    // The checks SafeRelativePath cannot make on a path that is too long: each part must be an ordinary name, so no
    // drive, stream, device or "..", and the folders that do fit must pass its own checks (links and junctions).
    private static void RequireSafeLongPath(string root, string relative)
    {
        RefuseLeavingRoot(relative);
        string normalized = relative.Replace('\\', '/');
        foreach (string part in normalized.Split('/'))
            if (!IsOrdinaryPathPart(part))
                throw new InvalidDataException("The requested file path is invalid.");
        for (int slash = normalized.LastIndexOf('/'); slash > 0; slash = normalized.LastIndexOf('/', slash - 1))
        {
            string folder = normalized.Substring(0, slash);
            if (PathOver(root, folder) > 0)
                continue;
            SafeRelativePath(root, folder);
            return;
        }
    }

    private static bool IsOrdinaryPathPart(string part)
    {
        if (part.Trim('.', ' ').Length == 0 || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        // Windows resolves a device name (CON, NUL) to a path outside the folder.
        const string folder = @"C:\";
        return part.Length > 255
            || Path.GetFullPath(folder + part).StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }

    // The local copy's folder of the organization in source, a recorded path under Organizations/.
    private static string LocalOrganizationFolder(string localRoot, string source)
    {
        string[] parts = source.Split('/');
        string path =
            RecordedPathUnder(localRoot, source)
            ?? SafeRelativePath(localRoot, parts[0] + "/" + parts[1] + "/" + "Document.zip");
        return OrganizationStorageLocation(localRoot, path).Item1;
    }

    // An organization's folder in the local copy with its Complete folder. An organization another computer added can
    // have a name too long for a Complete folder here; that folder is then left out, and everything else goes on.
    private static void EnsureLocalOrganizationFolder(string directory, string organization)
    {
        Directory.CreateDirectory(directory);
        if (CompleteFolderFits(directory, organization))
            Directory.CreateDirectory(LocalCompleteFolder(directory, organization));
    }

    private static string LocalCompleteFolder(string directory, string organization)
    {
        return Path.Combine(directory, SafePart(organization, 80) + " Complete");
    }

    private static bool CompleteFolderFits(string directory, string organization)
    {
        return LocalCompleteFolder(directory, organization).Length <= FolderPathLimit;
    }

    // Create Organization: a name too long for its folders here is refused before a folder is made. One that is already
    // here is accepted.
    private static void RequireOrganizationFolderFits(string directory, string organization)
    {
        if (!Directory.Exists(directory) && !CompleteFolderFits(directory, organization))
            throw new PathTooLongException();
    }

    // Commit found a loose local copy of a recorded Document whose name, as a ZIP, is too long here. When the Document is
    // already on the system folder at its recorded path, it stays as recorded and the loose copy stays where it is.
    private bool StaysAsRecorded(string systemId, string recorded, string zipRelative, bool waiting = false)
    {
        if (waiting || String.IsNullOrWhiteSpace(recorded) || PathOver(LocalWorkspaceRoot(systemId), zipRelative) <= 0)
            return false;
        string path = RecordedPathUnder(Root(systemId), recorded);
        return path != null && ShareFileExists(Root(systemId), path);
    }

    // fitted is a name that fits the system folder; the result also fits localDirectory. filename is the name fitted was
    // made from. fitted itself when localDirectory leaves too little room for a name.
    private static string FitLocalName(string localDirectory, string filename, string extension, string fitted)
    {
        int room = FilePathLimit - localDirectory.Length - 1;
        return fitted.Length <= room ? fitted : ShortenFilename(filename, extension, room) ?? fitted;
    }

    // The _CONFLICT_ name for item beside relative. A stopped Commit of an earlier release may have copied the same
    // Document under the name that fits the system folder only; that copy is used again instead of a second one.
    private static string ConflictFilename(
        string sharedDirectory,
        string workspaceRoot,
        string relative,
        string filename,
        string extension,
        PublicationEvidence item,
        PublicationHashCache hashCache
    )
    {
        string shared = FitFilenameForDirectory(sharedDirectory, filename, extension, true),
            local = FitLocalName(
                Path.Combine(workspaceRoot, FolderOf(relative.Replace('\\', '/')).TrimEnd('/')),
                filename,
                extension,
                shared
            ),
            earlier = Path.Combine(sharedDirectory, shared),
            error;
        return
            shared != local
            && File.Exists(earlier)
            && TryValidateEvidenceFile(earlier, out error)
            && SamePath(hashCache.Pdf(earlier), item.PdfSha256)
            ? shared
            : local;
    }

    // An archive name for folder ("Organizations/.../") that fits both sides, with _N after it when index is not 0.
    // zipped: how much longer the name is when Commit stores it (a PDF is stored as its ZIP).
    private static string ArchiveName(
        string sharedRoot,
        string workspaceRoot,
        string folder,
        string filename,
        string extension,
        int index,
        int zipped = 0
    )
    {
        string suffix = index == 0 ? "" : "_" + index.ToString(CultureInfo.InvariantCulture);
        int room = ArchiveNameRoom(sharedRoot, workspaceRoot, folder) - zipped;
        if (filename.Length + suffix.Length > room)
            filename = ShortenFilename(filename, extension, room - ArchiveNumberLength) ?? filename;
        return filename.Substring(0, filename.Length - extension.Length) + suffix + extension;
    }

    // The archive name relative without its extension, as _N is added to it (ArchiveName).
    private static string NumberedArchiveStart(
        string sharedRoot,
        string workspaceRoot,
        string relative,
        string extension
    )
    {
        string folder = FolderOf(relative),
            name = ArchiveName(sharedRoot, workspaceRoot, folder, relative.Substring(folder.Length), extension, 1);
        return folder + name.Substring(0, name.Length - extension.Length - "_1".Length);
    }

    // True when entry has the free _N name Commit gave the archive name relative (ReserveArchiveName).
    private static bool IsGivenUpName(
        string sharedRoot,
        string workspaceRoot,
        string relative,
        Dictionary<string, object> entry
    )
    {
        string extension = ArchiveExtension(relative),
            candidate = MapField(entry, "destination");
        return IsGivenUpName(relative, candidate)
            || IsGivenUpName(
                NumberedArchiveStart(sharedRoot, workspaceRoot, relative, extension) + extension,
                candidate
            );
    }

    private static string ArchiveExtension(string name)
    {
        return name.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase) ? ".pdf.zip" : Path.GetExtension(name);
    }

    // The first free archive path in directory, whose place on the system folder is folder.
    private static string FreeArchivePath(
        string sharedRoot,
        string workspaceRoot,
        string directory,
        string folder,
        string filename,
        int zipped = 0
    )
    {
        for (int index = 0; ; index++)
        {
            string path = Path.Combine(
                directory,
                ArchiveName(sharedRoot, workspaceRoot, folder, filename, ArchiveExtension(filename), index, zipped)
            );
            if (!File.Exists(path))
                return path;
        }
    }

    // UniqueDestination's name in directory when it fits both sides in folder, else a shortened one.
    private static string UniqueArchivePath(
        string sharedRoot,
        string workspaceRoot,
        string directory,
        string folder,
        string filename
    )
    {
        folder = folder.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/') + "/";
        // Commit stores a PDF as its ZIP.
        int zipped = filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? ".zip".Length : 0,
            room = ArchiveNameRoom(sharedRoot, workspaceRoot, folder) - zipped;
        string plain = UniqueDestination(directory, filename);
        return Path.GetFileName(plain).Length <= room
            ? plain
            : FreeArchivePath(sharedRoot, workspaceRoot, directory, folder, filename, zipped);
    }

    // How long a file name in folder can be on both sides.
    private static int ArchiveNameRoom(string sharedRoot, string workspaceRoot, string folder)
    {
        return -Math.Max(PathOver(sharedRoot, folder), PathOver(workspaceRoot, folder));
    }
}
