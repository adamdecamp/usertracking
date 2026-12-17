using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// The "<ORG> New SAARs" folder holds SAARs that came back but are not processed yet. It exists only in the local
// workspace and only once something asks for it. It is never created at Map or on the system folder, never
// published, never a Commit source, never scanned by Sync, and never renamed, marked REWORK, archived or organized.
// The name ends in no document type, so it is never read as a SAAR document folder.
internal sealed partial class PortableStorage
{
    private const string NewSaarsSuffix = " New SAARs";
    private const string NewSaarsHandledDirectoryName = "New SAARs Handled";

    // True for "New SAARs" and for any name that ends in " New SAARs".
    private static bool IsNewSaarsDirectory(string name)
    {
        string value = (name ?? "").Trim();
        return String.Equals(value, NewSaarsSuffix.Trim(), StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(NewSaarsSuffix, StringComparison.OrdinalIgnoreCase);
    }

    // An organization may not be named like the folder, so "<ORG> New SAARs" is never an organization folder.
    // Mirrors validOrganizationFolderName in app/document-renamer-utils.ts for ASCII names: the name with only its
    // letters and digits is "NEWSAARS", or the name with each run of other characters read as one space ends in
    // " NEW SAARS" (so "GOV-New-SAARs" is reserved on both sides).
    private static bool ReservedNewSaarsOrganizationName(string comparable, string upper)
    {
        string spaced = Regex.Replace(upper ?? "", "[^A-Z0-9+]+", " ").Trim();
        return String.Equals(comparable, "NEWSAARS", StringComparison.Ordinal)
            || spaced.EndsWith(NewSaarsSuffix.ToUpperInvariant(), StringComparison.Ordinal);
    }

    // The error for a refused organization name. Reserving the New SAARs name is new, so an organization that
    // already has such a name gets a message that names it and says what to do, in place of the generic refusal.
    // Session Commit and the Organizations list validate every user's organization, so they stop with this message.
    private static InvalidDataException OrganizationNameError(string raw)
    {
        string name = raw ?? "";
        if (
            name.Length <= 80
            && String.Equals(name, SafePart(name, 80), StringComparison.Ordinal)
            && ReservedNewSaarsOrganizationName(ComparableStorageName(name), name.Trim().ToUpperInvariant())
        )
            return new InvalidDataException(
                "The organization name \""
                    + name
                    + "\" is now reserved for the New SAARs folder. Rename that organization, and the organization of"
                    + " each of its users, before you continue."
            );
        return new InvalidDataException("The organization name is invalid or reserved for application storage.");
    }

    // A record or map entry that names a New SAARs file never makes it a Commit source: null in that case.
    private static string OutsideNewSaars(string root, string path)
    {
        return path == null || HasNewSaarsSegment(PathSegments(root, path)) ? null : path;
    }

    // True when any segment is a New SAARs folder. The last segment counts too, because an event or path can name
    // the folder itself.
    private static bool HasNewSaarsSegment(string[] parts)
    {
        return parts != null && parts.Any(IsNewSaarsDirectory);
    }

    private static string[] PathSegments(string root, string path)
    {
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            full = Path.GetFullPath(path);
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            return new string[0];
        return full.Substring(fullRoot.Length)
            .Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries
            );
    }

    // True when a workspace watcher event says nothing about evidence work, so it must not mark the local copy
    // changed:
    // - a path inside a New SAARs folder, or the folder itself;
    // - for a rename, only when both the old and the new path are inside New SAARs, so moving a file out of the
    //   folder by renaming it still counts;
    // - a Changed event on a folder, which only reports that an entry in it changed. That entry raises its own
    //   event, and creating a New SAARs folder must not mark its organization folder changed.
    private static bool IgnoredLocalWorkspaceEvent(
        string organizations,
        WatcherChangeTypes kind,
        string path,
        string old
    )
    {
        try
        {
            if (old != null)
                return HasNewSaarsSegment(PathSegments(organizations, old))
                    && HasNewSaarsSegment(PathSegments(organizations, path));
            if (HasNewSaarsSegment(PathSegments(organizations, path)))
                return true;
            return kind == WatcherChangeTypes.Changed && Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    // The organization's New SAARs folder in the local workspace, created on demand. It attaches the workspace
    // watcher without marking the local copy changed, so opening the folder keeps the Commit fast path while edits
    // elsewhere in the workspace are still caught. It touches nothing on the system folder.
    public string LocalNewSaarsDirectory(string systemId, string organization)
    {
        lock (RootLock(systemId))
        {
            string clean = ValidOrganizationName(organization),
                workspace = LocalWorkspaceRoot(systemId),
                organizationRoot = Path.Combine(workspace, "Organizations", clean),
                directory = Path.Combine(organizationRoot, SafePart(clean, 80) + NewSaarsSuffix);
            if (!Directory.Exists(organizationRoot))
                throw new DirectoryNotFoundException(
                    "The organization has no folder in the local copy. Open the Organizations list and try again."
                );
            EnsureReparseSafePath(workspace, organizationRoot);
            WatchLocalWorkspace(systemId, workspace, false);
            Directory.CreateDirectory(directory);
            EnsureReparseSafePath(workspace, directory);
            return directory;
        }
    }

    // Sync review's "Move to New SAARs folder": moves one PDF that belongs to an open SAAR request from directly in its
    // organization folder in the local copy into that organization's New SAARs folder. REWORK markers are dropped,
    // because the file is not REWORK. The move is checked against the file's SHA-256 (and the one Sync listed, when
    // given). It never overwrites or deletes: a different file with the same name gets the next free " (N)" name, and
    // the same bytes already waiting leave this file where it is. A file that is not in the local copy, or that is
    // recorded for the next Session Commit, is refused. Nothing here touches the system folder or writes an audit line.
    public string MoveSyncFileToNewSaars(string systemId, byte[] body)
    {
        Dictionary<string, object> request = NewSaarRequestBody(body);
        string relative = (NewSaarText(request, "path") ?? "").Replace('\\', '/'),
            listed = NewSaarText(request, "sha256");
        if (listed != null && !IsSha256(listed = listed.ToLowerInvariant()))
            throw new InvalidDataException("The New SAARs request has an invalid SHA-256.");
        string[] parts = relative.Split('/');
        if (parts.Length != 3 || !String.Equals(parts[0], "Organizations", StringComparison.Ordinal))
            throw new InvalidDataException(
                "Only a file directly in an organization folder can be moved to its New SAARs folder."
            );
        lock (RootLock(systemId))
        {
            string clean = ValidOrganizationName(parts[1]),
                name = ValidNewSaarName(parts[2]),
                workspace = LocalWorkspaceRoot(systemId),
                source = Path.Combine(workspace, "Organizations", clean, name);
            if (!String.Equals(clean, parts[1], StringComparison.Ordinal) || !name.EndsWith(".pdf", Ignore))
                throw new InvalidDataException("Only a PDF in an organization folder can be moved to New SAARs.");
            if (source.Length >= NewSaarPathLimit || !File.Exists(source))
                throw new FileNotFoundException(
                    "That file is not in the organization folder on this computer, so it was not moved. Run Sync again."
                );
            EnsureNewSaarPlainPath(workspace, source);
            if (
                ReadLocalEvidenceMap(systemId)
                    .Any(pair =>
                        String.Equals(pair.Key, relative, Ignore)
                        || String.Equals(
                            Convert.ToString(pair.Value["localPath"], CultureInfo.InvariantCulture),
                            relative,
                            Ignore
                        )
                    )
            )
                throw new InvalidDataException(
                    "RAPTOR has recorded that file for the next Session Commit, so it was not moved."
                );
            if (new FileInfo(source).Length > NewSaarHashLimit)
                throw new InvalidDataException("The file is larger than 100 MB, so it was not moved.");
            string sha256 = StreamedFileSha256(source);
            if (listed != null && !String.Equals(listed, sha256, Ignore))
                throw new InvalidDataException(
                    "The file changed after Sync listed it, so it was not moved. Run Sync again."
                );
            string folder = LocalNewSaarsDirectory(systemId, clean);
            RefuseNewSaarAlreadyWaiting(folder, sha256);
            string target = FreeNewSaarTarget(folder, name, sha256);
            MoveNewSaarChecked(source, target, sha256, null);
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { "moved", true },
                    { "organization", clean },
                    { "name", Path.GetFileName(target) },
                    { "sha256", sha256 },
                }
            );
        }
    }

    private const StringComparison Ignore = StringComparison.OrdinalIgnoreCase;

    // The same bytes already waiting in the New SAARs folder under any name leave the file where it is, as Check
    // Outlook's duplicate check does. Reads the folder's first OutlookWaitingNewSaarsFileLimit PDFs through the listing
    // hash cache and re-reads a match; a file that cannot be read cannot prove a duplicate.
    private void RefuseNewSaarAlreadyWaiting(string directory, string sha256)
    {
        if (!Directory.Exists(directory))
            return;
        foreach (string path in Directory.EnumerateFiles(directory, "*.pdf").Take(OutlookWaitingNewSaarsFileLimit))
        {
            bool same = false;
            try
            {
                var info = new FileInfo(path);
                same =
                    path.Length < NewSaarPathLimit
                    && !info.Name.StartsWith(".isut-", StringComparison.Ordinal)
                    && info.Length <= NewSaarHashLimit
                    && String.Equals(CachedNewSaarSha256(path, info), sha256, Ignore)
                    && String.Equals(StreamedFileSha256(path), sha256, Ignore);
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException))
                    throw;
            }
            if (same)
                throw new InvalidDataException(
                    "The same file is already waiting in the New SAARs folder as " + Path.GetFileName(path)
                        + ", so this copy was left where it is."
                );
        }
    }

    // The file's name in the New SAARs folder: without its REWORK markers, and with " (2)" to " (20)" before ".pdf"
    // when a different file already has that name.
    private static string FreeNewSaarTarget(string directory, string name, string sha256)
    {
        while (HasReworkMarker(name))
            name = name.TrimStart().Substring(ReworkMarker.Length).TrimStart();
        name = ValidNewSaarName(name);
        string stem = name.Substring(0, name.Length - 4);
        for (int number = 1; number <= 20; number++)
        {
            string target = Path.Combine(
                directory,
                number == 1 ? name : stem + " (" + number.ToString(CultureInfo.InvariantCulture) + ").pdf"
            );
            if (target.Length >= NewSaarPathLimit)
                throw new InvalidDataException(
                    "The file name is too long for the New SAARs folder, so it was not moved."
                );
            if (!File.Exists(target))
                return target;
            if (String.Equals(StreamedFileSha256(target), sha256, Ignore))
                throw new InvalidDataException(
                    "The same file is already waiting in the New SAARs folder, so this copy was left where it is."
                );
        }
        throw new InvalidDataException("Too many files with that name are waiting in the New SAARs folder.");
    }

    // Where processed New SAARs files are kept until they are purged: local System\New SAARs Handled\<ORG>. It is
    // outside Organizations, so it raises no watcher event and is never scanned or published. Path only; nothing is
    // created here.
    internal string LocalNewSaarsHandledDirectory(string systemId, string organization)
    {
        string clean = ValidOrganizationName(organization);
        return Path.Combine(
            LocalWorkspaceRoot(systemId),
            SystemDirectoryName,
            NewSaarsHandledDirectoryName,
            SafePart(clean, 80)
        );
    }

    private const string NewSaarCommitMarkerName = ".last-commit";

    // Called when a Session Commit has written the shared records (publication phase manifest-committed). Counts the
    // Commit in the handled area's .last-commit marker for the clear purge rule, only once the handled area exists;
    // never fails the Commit. A counter, not a clock, so a clock set back can never make a later clear look committed.
    private static void MarkNewSaarsCommitted(string workspaceRoot)
    {
        try
        {
            string root = Path.Combine(workspaceRoot, SystemDirectoryName, NewSaarsHandledDirectoryName);
            if (Directory.Exists(root))
                AtomicWrite(
                    Path.Combine(root, NewSaarCommitMarkerName),
                    Encoding.ASCII.GetBytes(
                        (NewSaarsCommitSequence(workspaceRoot) + 1).ToString(CultureInfo.InvariantCulture)
                    )
                );
        }
        catch (Exception) { }
    }

    // The number of Commits counted so far; 0 when there is no marker or it cannot be read (so nothing purges early).
    private static long NewSaarsCommitSequence(string workspace)
    {
        try
        {
            string path = Path.Combine(
                workspace,
                SystemDirectoryName,
                NewSaarsHandledDirectoryName,
                NewSaarCommitMarkerName
            );
            long value;
            if (
                File.Exists(path)
                && Int64.TryParse(
                    File.ReadAllText(path, Encoding.ASCII).Trim(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out value
                )
            )
                return value;
        }
        catch (Exception) { }
        return 0;
    }
}
