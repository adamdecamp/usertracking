using System;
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
