using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// A file that waits for Commit in the local copy can have the name of another file that is recorded and stored on the
// system folder: the waiting ZIP of a new PDF with a recorded name, which Commit leaves out as long as the recorded file
// is in place (PortableRecordReferences.cs), or the new file of another user with the same name. A file can also be put
// at the recorded place in the local copy by hand; the local evidence map does not have it then. The routes look a local
// file up by its name alone, so one that is asked for the recorded file would move the other one instead. The page then
// gives the record the new name, where its own file is not: every Commit stops, or one publishes a record with no file.
// So archive, rename, organize and relabel refuse such a request, in a Full Rescan run too, and change nothing. An
// archive or a relabel that gives the hash of the file in the local copy means that file, and is done. For a record with
// no hash the two files are compared, unless this computer has a receipt for the local one.
//
// Rework is not refused: the page drops the record of a file it marks REWORK, so no record follows the file in the local copy.
internal sealed partial class PortableStorage
{
    // The hashes that one version of the saved records gives for each path, "" for a record with none. A Sync moves its new
    // files one by one, so the records are not read again for each of them.
    private sealed class SavedHashes
    {
        public string Version;
        public ILookup<string, string> ByPath;
    }

    private volatile SavedHashes lastSavedHashes;

    // source: the local file that relative was resolved to. requestSha256: the hash of the file that the request means;
    // without one the saved records with that path decide.
    private void RefuseWaitingUnderRecordedName(
        string systemId,
        string relative,
        string source,
        string requestSha256 = null
    )
    {
        string path = (relative ?? "").Replace('\\', '/'),
            root = Root(systemId);
        string[] recorded = SavedHashesAt(LocalWorkspaceRoot(systemId), path),
            saved = recorded.Where(IsSha256).ToArray();
        string requested = (requestSha256 ?? "").Trim();
        Func<string, bool> isLocal = hash => LocalPublicationCandidateMatches(source, hash);
        if ((IsSha256(requested) ? new[] { requested } : saved).All(isLocal))
        {
            if (IsSha256(requested) || recorded.Length == saved.Length || !HidesFileWithoutHash(systemId, path, source))
                return;
        }
        else
        {
            string stored = RecordedPathUnder(root, path);
            if (stored == null || !ShareFileExists(root, stored))
                return;
        }
        throw new InvalidDataException(WaitingUnderRecordedName(path, saved.Any(isLocal)));
    }

    // For a record with no hash at path: true when the system folder has a file with its name, or one that gets it at
    // Commit (StoredFilesNamed), and source is neither that Document nor the copy of a committed file.
    private bool HidesFileWithoutHash(string systemId, string path, string source)
    {
        var records = ReadLocalEvidenceMap(systemId);
        Dictionary<string, object> entry = EntryOfFile(records, LocalWorkspaceRoot(systemId), source);
        if (entry != null && !MapFlag(entry, "pending"))
            return false;
        string[] stored = StoredFilesNamed(Root(systemId), records, path);
        return stored.Length > 0 && !stored.Any(file => HoldsSameDocument(file, source, new PublicationHashCache()));
    }

    // recorded: a saved record names the waiting file. The next Commit then stores it under a name of its own.
    internal static string WaitingUnderRecordedName(string path, bool recorded)
    {
        return CleanLine(Path.GetFileName(path), 180)
            + ": another file with this name waits in the local copy, so the recorded file was not changed. "
            + (
                recorded
                    ? "Commit first, then try again."
                    : "Check the waiting file. To record it, open the user's record, choose it for the document and store it."
            );
    }

    // What the saved records at path give for a hash (SavedHashes). None when the records cannot be read.
    private string[] SavedHashesAt(string workspace, string path)
    {
        try
        {
            // The checksum file changes with the records (WriteLocalWorkspaceDatabase).
            string manifest = LocalWorkspaceManifestPath(workspace),
                version = manifest + "|" + ReadText(manifest + ".sha256", 1024).Trim();
            SavedHashes saved = lastSavedHashes;
            if (saved == null || saved.Version != version)
                lastSavedHashes = saved = new SavedHashes
                {
                    Version = version,
                    ByPath = ObjectArray(ReadLocalWorkspaceDatabase(workspace)["users"])
                        .SelectMany(user => ObjectArray(ObjectDictionary(user)["artifacts"]))
                        .Select(ObjectDictionary)
                        .ToLookup(
                            artifact => (MapField(artifact, "path") ?? "").Replace('\\', '/'),
                            artifact => MapField(artifact, "sha256") ?? "",
                            StringComparer.OrdinalIgnoreCase
                        ),
                };
            return saved.ByPath[path].ToArray();
        }
        catch (Exception)
        {
            return new string[0];
        }
    }

    // The entries by the place of their local file. A move-only entry has none.
    private Dictionary<string, Dictionary<string, object>> LocalEvidenceAliases(string systemId)
    {
        return ReadLocalEvidenceMap(systemId)
            .Values.Where(item => !IsMoveOnlyEntry(item))
            .ToDictionary(
                item => Convert.ToString(item["localPath"], CultureInfo.InvariantCulture),
                item => item,
                StringComparer.OrdinalIgnoreCase
            );
    }

    // The name that a local file is known by: that of its entry, else its place.
    private string LocalPublicEvidencePath(string systemId, string physicalPath)
    {
        string relative = Relative(LocalWorkspaceRoot(systemId), physicalPath)
            .Replace(Path.DirectorySeparatorChar, '/');
        Dictionary<string, object> item;
        return LocalEvidenceAliases(systemId).TryGetValue(relative, out item)
            ? Convert.ToString(item["destination"], CultureInfo.InvariantCulture)
            : relative;
    }
}
