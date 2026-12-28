using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// Names that are too long for this computer's local copy but not for the system folder. The records, the local evidence
// map, the move ledger and the saved move names hold each Document's path on the system folder. Another computer, whose
// local copy has a shorter path, can commit a Document whose path does not fit here. No file of the local copy can have
// such a name, so it only says that this computer has no file there: the name is kept as it is, the Document is read
// from the system folder, and Commit, Sync and other Documents go on (RecordedPathUnder).
//
// Only length is accepted. A path that is rooted, leaves its root or is malformed is refused as unsafe, however long it
// is. A Document is never reported as missing because its path is too long to open: its folder is listed, and when a file
// of that name may be there, Commit leaves the Document waiting with a warning. An action that must read or write the
// file is refused with the message in PortablePathLength.cs.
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

    // Commit found source, a loose local file of a Document recorded at recorded, whose ZIP has a name that is too long
    // here. True when nothing is to be stored: the Document is already at its recorded path on the system folder, or the
    // records do not say which version they mean and the file there is a different one, which gets the warning for a
    // changed file. False: the records mean the local file, so Commit stores it or says why it cannot.
    private bool StaysAsRecorded(
        string systemId,
        Dictionary<string, object> artifact,
        string recorded,
        string zipRelative,
        string source,
        PublicationHashCache hashCache,
        ChangedEvidenceSkips skips
    )
    {
        string stored = StoredLongName(systemId, recorded, zipRelative),
            expected = MapField(artifact, "sha256");
        if (stored == null)
            return false;
        if (HoldsSameDocument(stored, source, hashCache))
        {
            skips.Kept.Add(recorded);
            // The records can hold the SHA-256 of the local ZIP, another ZIP of the same PDF.
            if (IsSha256(expected) && !MatchesExpected(stored, hashCache.Container(stored), expected))
                artifact["sha256"] = hashCache.Container(stored);
            return true;
        }
        if (IsSha256(expected))
            return false;
        SkipLongNameSource(recorded, source, skips);
        return true;
    }

    // The same for a ZIP that is not in the local evidence map, found by the first Commit.
    private bool IsLeftAsRecorded(
        string systemId,
        Dictionary<string, object> database,
        string relative,
        string source,
        PublicationHashCache hashCache,
        ChangedEvidenceSkips skips
    )
    {
        string stored = StoredLongName(systemId, relative, relative);
        if (stored == null)
            return false;
        if (skips.Sources.Contains(Path.GetFullPath(source)) || HoldsSameDocument(stored, source, hashCache))
            return true;
        string hash = hashCache.Container(source);
        if (ArtifactsAt(database, relative).Any(artifact => SamePath(MapField(artifact, "sha256"), hash)))
            return false;
        SkipLongNameSource(relative, source, skips);
        return true;
    }

    private static void SkipLongNameSource(string recorded, string source, ChangedEvidenceSkips skips)
    {
        SkipChangedRecordedEvidence(
            recorded.Split('/')[1],
            Path.GetFileName(recorded),
            new LocalPublicationSource(),
            source,
            skips
        );
    }

    // The file at recorded on the system folder when zipRelative is too long for the local copy; else null.
    private string StoredLongName(string systemId, string recorded, string zipRelative)
    {
        if (String.IsNullOrWhiteSpace(recorded) || PathOver(LocalWorkspaceRoot(systemId), zipRelative) <= 0)
            return null;
        string path = RecordedPathUnder(Root(systemId), recorded);
        return path != null && ShareFileExists(Root(systemId), path) ? path : null;
    }

    // True when the two files are the same file or hold the same PDF.
    private static bool HoldsSameDocument(string stored, string source, PublicationHashCache hashCache)
    {
        string storedHash = hashCache.Container(stored);
        if (!IsSha256(storedHash))
            throw new IOException("The system folder could not be read to check " + Path.GetFileName(stored) + ".");
        if (SamePath(storedHash, hashCache.Container(source)))
            return true;
        string storedPdf = PdfHashOf(stored, hashCache);
        return IsSha256(storedPdf) && SamePath(storedPdf, PdfHashOf(source, hashCache));
    }

    private static string PdfHashOf(string path, PublicationHashCache hashCache)
    {
        string error;
        return !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? hashCache.Container(path)
            : TryValidateEvidenceFile(path, out error) ? hashCache.Pdf(path)
            : null;
    }

    // The warning for a waiting Document, key, that Commit did not find, when one of its names has a path in root that is
    // too long to open and a file may be there. Null when there is none, which its folder's listing shows.
    private static string UnreadEvidence(string root, Dictionary<string, object> item, string key, bool shared)
    {
        foreach (string value in EvidenceEntryRelativePaths(item))
        {
            bool zip = value.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            // Commit stores ZIPs only; the local copy can have the PDF or its ZIP.
            foreach (string relative in zip ? new[] { value } : new[] { value + ".zip", shared ? null : value })
                if (relative != null && RecordedPathUnder(root, relative) == null && MayHoldLongName(root, relative))
                    return UnreadEvidenceWarning(Path.GetFileName(key), PathLengthError(root, relative));
        }
        return null;
    }

    // True when the folder of relative lists a file of that name, or is itself too long to be listed.
    private static bool MayHoldLongName(string root, string relative)
    {
        string folder = FolderOf(relative.Replace('\\', '/')).TrimEnd('/'),
            name = relative.Substring(folder.Length + 1);
        if (PathOver(root, folder) > FolderPathLimit - FilePathLimit)
            return true;
        string directory = SafeRelativePath(root, folder);
        if (Directory.Exists(directory))
            return EnumerateDirectoryEntries(root, directory)
                .Any(entry => SamePath(entry.Path.Substring(entry.Path.LastIndexOf('\\') + 1), name));
        if (!Directory.Exists(root))
            throw new IOException("The folder could not be read to check " + CleanLine(name, 120) + ".");
        return false;
    }

    // withoutPathLengthFile in app/error-utils.ts, for the audit line of the background Commit.
    private static string WithoutPathLengthFile(string value)
    {
        return Regex.Replace(value, "File \"[^\"\r\n]{1,255}\": (?=The file's )", "");
    }

    // At most 500 characters, which is what the page accepts. Audit lines leave both names out (WithoutPathLengthFile).
    private static string UnreadEvidenceWarning(string filename, PathTooLongException unread)
    {
        bool local = (bool)unread.Data[PathLengthLocalKey];
        string place = CleanLine((string)unread.Data[PathLengthFileKey], 80);
        filename = CleanLine(filename, 80);
        return "File \""
            + filename
            + "\": The file's local copy was not found, so it was not committed; its record was not changed. It may be a file that cannot be opened here. "
            + (place == filename ? "" : "File \"" + place + "\": ")
            + "The file's path in "
            + Side(local)
            + " is "
            + Characters((int)unread.Data[PathLengthOverKey])
            + " too long (the limit is 259)."
            + (local ? "" : " A shorter path to the system folder, such as a drive letter, helps.");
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
        // Any number takes the same room, so that all numbered names start alike (NumberedArchiveStart).
        if (filename.Length + (index == 0 ? 0 : ArchiveNumberLength) > room)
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

    // True when entry has the free _N name Commit gave the archive name relative (ReserveArchiveName), also one given
    // while the local copy was at its older, longer place (PortableLocalCopyPlace.cs).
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
            || new[] { workspaceRoot, AsLongAsOlderPlace(workspaceRoot) }.Any(root =>
                IsGivenUpName(NumberedArchiveStart(sharedRoot, root, relative, extension) + extension, candidate)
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
        int zipped = 0,
        Func<string, bool> held = null
    )
    {
        for (int index = 0; ; index++)
        {
            string path = Path.Combine(
                directory,
                ArchiveName(sharedRoot, workspaceRoot, folder, filename, ArchiveExtension(filename), index, zipped)
            );
            if (!File.Exists(path) && (held == null || !held(path)))
                return path;
        }
    }

    // UniqueDestination's name in directory when it fits both sides in folder, else a shortened one.
    private static string UniqueArchivePath(
        string sharedRoot,
        string workspaceRoot,
        string directory,
        string folder,
        string filename,
        Func<string, bool> held = null
    )
    {
        folder = folder.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/') + "/";
        // Commit stores a PDF as its ZIP.
        int zipped = filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? ".zip".Length : 0,
            room = ArchiveNameRoom(sharedRoot, workspaceRoot, folder) - zipped;
        string plain = UniqueDestination(directory, filename, held);
        return Path.GetFileName(plain).Length <= room
            ? plain
            : FreeArchivePath(sharedRoot, workspaceRoot, directory, folder, filename, zipped, held);
    }

    // The path in the Complete folder for source, a committed local file of the organization folder directory: source
    // itself when it is there already, else a free path. The Complete folder's name is longer than the document-type
    // folder's, so a name that does not fit is shortened. An organization's name can leave no room for that; the file
    // then goes to a folder named only "Complete", with a number for a name if need be. Null when that has no room
    // either: the file stays where it is. The local evidence map keeps the path the file gets.
    private static string CompletedPath(string directory, string organization, string source, string filename)
    {
        string[] folders = { LocalCompleteFolder(directory, organization), Path.Combine(directory, "Complete") };
        if (folders.Contains(Path.GetDirectoryName(source), StringComparer.OrdinalIgnoreCase))
            return source;
        string extension = ArchiveExtension(filename);
        foreach (string folder in folders.Where(folder => folder.Length <= FolderPathLimit))
        {
            int room = FilePathLimit - folder.Length - 1;
            string path = UniqueDestination(folder, filename),
                fitted = ShortenFilename(filename, extension, room - ArchiveNumberLength);
            if (path.Length <= FilePathLimit)
                return path;
            if (fitted != null)
                return UniqueDestination(folder, fitted);
        }
        for (int index = 1; folders[1].Length <= FolderPathLimit; index++)
        {
            string path = Path.Combine(folders[1], index.ToString(CultureInfo.InvariantCulture) + extension);
            if (path.Length > FilePathLimit)
                break;
            if (!File.Exists(path))
                return path;
        }
        return null;
    }

    // True when CompletedPath can have given name the path in folder: with _N, or another name where name has no room. A
    // Commit that stopped before the map had that path finds the file by it; the caller compares the contents.
    private static bool MayBeCompletedAs(string folder, string name, string path)
    {
        string extension = Path.GetExtension(name);
        return path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && (
                folder.Length + 1 + name.Length + ArchiveNumberLength > FilePathLimit
                || Path.GetFileName(path)
                    .StartsWith(Path.GetFileNameWithoutExtension(name) + "_", StringComparison.OrdinalIgnoreCase)
            );
    }

    // How long a file name in folder can be on both sides.
    private static int ArchiveNameRoom(string sharedRoot, string workspaceRoot, string folder)
    {
        return -Math.Max(PathOver(sharedRoot, folder), PathOver(workspaceRoot, folder));
    }
}
