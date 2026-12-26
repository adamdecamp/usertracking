using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A file that waits for Commit in the local copy can have the name of another file that is recorded and stored on the
// system folder: the waiting ZIP of a new PDF with a recorded name, which Commit leaves out as long as the recorded file
// is in place (PortableRecordReferences.cs), or the new file of another user with the same name. A file can also be put
// at the recorded place in the local copy by hand; the local evidence map does not have it then. The routes look a local
// file up by its name alone, so one that is asked for the recorded file would move the other one instead. The page then
// gives the record the new name, where its own file is not: every Commit stops, or one publishes a record with no file.
// So archive, rename, organize and relabel refuse such a request, in a Full Rescan run too, and change nothing. An
// archive or a relabel that gives the hash of the file in the local copy means that file, and is done.
//
// Rework is not refused: the page drops the record of a file it marks REWORK, so no record follows the file in the local copy.
internal sealed partial class PortableStorage
{
    // The hashes that one version of the saved records gives for each path. A Sync moves its new files one by one, so the
    // records are not read again for each of them.
    private sealed class SavedHashes
    {
        public string Version;
        public ILookup<string, string> ByPath;
    }

    private volatile SavedHashes lastSavedHashes;

    // source: the local file that relative was resolved to. requestSha256: the hash of the file that the request means;
    // without one the saved records with that path decide. A record with no hash cannot be told apart.
    private void RefuseWaitingUnderRecordedName(
        string systemId,
        string relative,
        string source,
        string requestSha256 = null
    )
    {
        string path = (relative ?? "").Replace('\\', '/'),
            root = Root(systemId);
        string[] saved = SavedHashesAt(LocalWorkspaceRoot(systemId), path);
        string requested = (requestSha256 ?? "").Trim();
        Func<string, bool> isLocal = hash => LocalPublicationCandidateMatches(source, hash);
        if ((IsSha256(requested) ? new[] { requested } : saved).All(isLocal))
            return;
        string stored = RecordedPathUnder(root, path);
        if (stored != null && ShareFileExists(root, stored))
            throw new InvalidDataException(WaitingUnderRecordedName(path, saved.Any(isLocal)));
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

    // The hashes that the saved records give for path. None when the records cannot be read.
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
                        .Where(artifact => IsSha256(MapField(artifact, "sha256")))
                        .ToLookup(
                            artifact => (MapField(artifact, "path") ?? "").Replace('\\', '/'),
                            artifact => MapField(artifact, "sha256"),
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
}
