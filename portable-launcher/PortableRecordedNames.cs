using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A file that waits for Commit in the local copy can have the name of another file that is recorded and stored on the
// system folder: the waiting ZIP of a new PDF with a recorded name, which Commit leaves out as long as the recorded file
// is in place (PortableRecordReferences.cs), or the new file of another user with the same name. The routes look a local
// file up by its name alone, so one that is asked for the recorded file would move the waiting one instead. The page then
// gives the record the new name, where its own file is not, and every Commit stops. So archive, rename, organize and
// relabel refuse such a request, in a Full Rescan run too, and change nothing.
//
// Rework is not refused: the page drops the record of a file it marks REWORK, so no record follows the waiting file.
internal sealed partial class PortableStorage
{
    // source: the local file that relative was resolved to. requestSha256: the recorded hash the request carries; without
    // one the saved records with that path decide. A record with no hash cannot be told apart.
    private void RefuseWaitingUnderRecordedName(
        string systemId,
        string relative,
        string source,
        string requestSha256 = null
    )
    {
        string path = (relative ?? "").Replace('\\', '/'),
            workspace = LocalWorkspaceRoot(systemId),
            root = Root(systemId);
        if (
            !ReadLocalEvidenceMap(systemId)
                .Values.Any(item =>
                    MapFlag(item, "pending")
                    && SamePath(RecordedPathUnder(workspace, MapField(item, "localPath")), source)
                )
        )
            return;
        string[] saved = SavedHashesAt(workspace, path);
        string requested = (requestSha256 ?? "").Trim();
        Func<string, bool> isWaiting = hash => LocalPublicationCandidateMatches(source, hash);
        if ((IsSha256(requested) ? new[] { requested } : saved).All(isWaiting))
            return;
        string stored = RecordedPathUnder(root, path);
        if (stored != null && ShareFileExists(root, stored))
            throw new InvalidDataException(WaitingUnderRecordedName(path, saved.Any(isWaiting)));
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
        Dictionary<string, object> database = null;
        try
        {
            database = ReadLocalWorkspaceDatabase(workspace);
        }
        catch (Exception) { }
        return database == null || !database.ContainsKey("users")
            ? new string[0]
            : ArtifactsAt(database, path).Select(artifact => MapField(artifact, "sha256")).Where(IsSha256).ToArray();
    }
}
