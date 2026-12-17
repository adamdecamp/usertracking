using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// The New SAARs handled area, local System\New SAARs Handled\<ORG>. After an action succeeds the file moves here
// (checked against its SHA-256) as <sha8>_<name> with a protected note of the action. It is never deleted by the
// move. Put back moves it to the New SAARs folder again while its action is not in the local record. The listing
// purges an entry only against the last committed record (the local base copy) and the local Commit receipts:
// - its PDF SHA-256 is referenced there (a request copy, a filed artifact or a Commit receipt's pdfSha256), or the
//   committed user holds the filed name it records;
// - its request is closed or cancelled there, or absent there after a Commit completed after the action;
// - it is a clear, and a Commit completed after it.
// Nothing here writes the system folder or a shared audit line; the note is the only record.
internal sealed partial class PortableStorage
{
    private const string NewSaarNoteSuffix = ".note.json";
    private const string NewSaarCommitMarkerName = ".last-commit";

    private static readonly string[] NewSaarRequestActions = { "add-to-request", "start-request" };
    private static readonly string[] NewSaarUserActions = { "file-on-user", "add-user", "disable-user" };
    private static readonly string[] NewSaarClearReasons = { "duplicate", "older-copy", "unreadable", "operator" };

    private static readonly Regex NewSaarRecordId = new Regex(
        "^[A-Za-z0-9][A-Za-z0-9-]{0,99}$",
        RegexOptions.CultureInvariant
    );

    // Moves one waiting file into the handled area after the action named in the request succeeded in the app.
    public string HandleNewSaar(string systemId, byte[] body)
    {
        Dictionary<string, object> request = NewSaarRequestBody(body);
        string organization = NewSaarText(request, "organization"),
            sha256 = (NewSaarText(request, "sha256") ?? "").ToLowerInvariant(),
            action = NewSaarText(request, "action") ?? "",
            requestId = NewSaarText(request, "requestId"),
            userId = NewSaarText(request, "userId"),
            evidence = NewSaarText(request, "evidence"),
            reason = NewSaarText(request, "reason");
        bool requestAction = NewSaarRequestActions.Contains(action),
            userAction = NewSaarUserActions.Contains(action),
            clear = action == "clear";
        if (!IsSha256(sha256))
            throw new InvalidDataException("The New SAARs request needs the file's SHA-256.");
        if (
            !(requestAction || userAction || clear)
            || (requestAction != (requestId != null))
            || (userAction != (userId != null))
            || (clear != (reason != null))
            || (requestId != null && !NewSaarRecordId.IsMatch(requestId))
            || (userId != null && !NewSaarRecordId.IsMatch(userId))
            || (reason != null && !NewSaarClearReasons.Contains(reason))
            || (evidence != null && (!userAction || evidence.Length > 260 || SafePart(evidence, 260) != evidence))
        )
            throw new InvalidDataException("The New SAARs action is invalid.");
        lock (RootLock(systemId))
        {
            string workspace,
                path = NewSaarWaitingPath(systemId, organization, NewSaarText(request, "file"), out workspace),
                clean = ValidOrganizationName(organization),
                name = Path.GetFileName(path);
            long size = new FileInfo(path).Length;
            if (size > NewSaarHashLimit)
                throw new InvalidDataException(
                    "The file is larger than 100 MB. Remove it from the New SAARs folder in Explorer."
                );
            if (!String.Equals(StreamedFileSha256(path), sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The file changed after it was listed. Check again.");
            string directory = LocalNewSaarsHandledDirectory(systemId, clean);
            Directory.CreateDirectory(directory);
            EnsureNewSaarPlainPath(workspace, directory);
            string id = sha256.Substring(0, 8) + "_" + name,
                destination = Path.Combine(directory, id),
                notePath = destination + NewSaarNoteSuffix;
            if (notePath.Length >= NewSaarPathLimit)
                throw new InvalidDataException(
                    "The file name is too long to keep in the handled area. Rename it shorter in the New SAARs folder."
                );
            if (File.Exists(destination) || File.Exists(notePath))
                throw new InvalidDataException(
                    "The same file is already in the handled area. Put that one back first."
                );
            var note = new Dictionary<string, object>
            {
                { "version", 1 },
                { "id", id },
                { "organization", clean },
                { "name", name },
                { "sha256", sha256 },
                { "size", size },
                { "action", action },
                { "handledUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
            };
            if (requestId != null)
                note["requestId"] = requestId;
            if (userId != null)
                note["userId"] = userId;
            if (evidence != null)
                note["evidence"] = evidence;
            if (reason != null)
                note["reason"] = reason;
            // The note is written first, so a moved file always has its note.
            WriteProtectedLocalJson(notePath, "new-saars-handled", json.Serialize(note));
            MoveNewSaarChecked(path, destination, sha256, notePath);
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { "handled", true },
                    { "id", id },
                    { "organization", clean },
                    { "name", name },
                    { "sha256", sha256 },
                }
            );
        }
    }

    // Put back: moves a handled file to its organization's New SAARs folder again, checked against its SHA-256, while
    // its action is not in the local record. A clear can always be put back until it is purged.
    public string RestoreNewSaar(string systemId, byte[] body)
    {
        Dictionary<string, object> request = NewSaarRequestBody(body);
        string sha256 = (NewSaarText(request, "sha256") ?? "").ToLowerInvariant(),
            id = NewSaarText(request, "id") ?? "";
        if (!IsSha256(sha256) || !Regex.IsMatch(id, "^[0-9a-f]{8}_.", RegexOptions.CultureInvariant))
            throw new InvalidDataException("The New SAARs put back request is invalid.");
        ValidNewSaarName(id);
        lock (RootLock(systemId))
        {
            string clean = ValidOrganizationName(NewSaarText(request, "organization")),
                workspace = LocalWorkspaceRoot(systemId),
                source = Path.Combine(LocalNewSaarsHandledDirectory(systemId, clean), id),
                notePath = source + NewSaarNoteSuffix;
            if (notePath.Length >= NewSaarPathLimit || !File.Exists(source))
                throw new FileNotFoundException("That file is no longer in the organization's handled area.");
            EnsureNewSaarPlainPath(workspace, source);
            Dictionary<string, object> note = ReadNewSaarNote(notePath, id);
            if (
                (note != null && !String.Equals(NewSaarText(note, "sha256"), sha256, StringComparison.Ordinal))
                || !String.Equals(StreamedFileSha256(source), sha256, StringComparison.OrdinalIgnoreCase)
            )
                throw new InvalidDataException("The handled file changed after it was listed. Check again.");
            if (note != null && NewSaarActionInRecord(note, ReadNewSaarLocalDatabase(workspace)))
                throw new InvalidDataException(
                    "That action is in the records, so the file cannot be put back. Undo the action first."
                );
            string name = note == null ? id.Substring(9) : NewSaarText(note, "name"),
                target = Path.Combine(LocalNewSaarsDirectory(systemId, clean), ValidNewSaarName(name));
            if (target.Length >= NewSaarPathLimit)
                throw new InvalidDataException("The file name is too long to put back. Move it by hand in Explorer.");
            if (File.Exists(target))
                throw new InvalidDataException(
                    "A file with the same name is already waiting in the New SAARs folder. Rename or remove it first."
                );
            MoveNewSaarChecked(source, target, sha256, null);
            TryDelete(notePath);
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { "restored", true },
                    { "organization", clean },
                    { "name", name },
                    { "sha256", sha256 },
                }
            );
        }
    }

    // Moves a file and checks the moved bytes. On a failure the file goes back where it was and the new note (if
    // any) is removed, so nothing is lost and nothing is left half done.
    private static void MoveNewSaarChecked(string source, string destination, string sha256, string notePath)
    {
        try
        {
            File.Move(source, destination);
        }
        catch
        {
            if (notePath != null)
                TryDelete(notePath);
            throw;
        }
        if (String.Equals(StreamedFileSha256(destination), sha256, StringComparison.OrdinalIgnoreCase))
            return;
        File.Move(destination, source);
        if (notePath != null)
            TryDelete(notePath);
        throw new InvalidDataException("The file changed while it was being moved, so it was left where it was.");
    }

    private Dictionary<string, object> ReadNewSaarNote(string notePath, string id)
    {
        try
        {
            if (!File.Exists(notePath))
                return null;
            Dictionary<string, object> note = ObjectDictionary(
                json.DeserializeObject(ReadProtectedLocalJson(notePath, "new-saars-handled", 64 * 1024))
            );
            return
                String.Equals(NewSaarText(note, "id"), id, StringComparison.Ordinal)
                && IsSha256(NewSaarText(note, "sha256"))
                ? note
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Each organization folder in the handled area (its name is the organization's SafePart, so the organization).
    private string[] HandledNewSaarOrganizations(string workspace)
    {
        string root = Path.Combine(workspace, SystemDirectoryName, NewSaarsHandledDirectoryName);
        if (!Directory.Exists(root))
            return new string[0];
        return Directory
            .EnumerateDirectories(root)
            .Select(path => Path.GetFileName(path))
            .Where(name =>
            {
                try
                {
                    return String.Equals(ValidOrganizationName(name), name, StringComparison.Ordinal);
                }
                catch (InvalidDataException)
                {
                    return false;
                }
            })
            .ToArray();
    }

    // Purges what the committed record no longer needs, then returns the entries whose action is not in the local
    // record (the ones Put back can undo), at most NewSaarListLimit.
    private List<object> ReconcileNewSaarsHandled(
        string systemId,
        string workspace,
        string[] organizations,
        out int purged,
        out bool truncated
    )
    {
        purged = 0;
        truncated = false;
        var entries = new List<object>();
        Dictionary<string, object> local = ReadNewSaarLocalDatabase(workspace),
            committed;
        string ignored;
        bool haveCommitted = TryReadLocalWorkspaceBaseDatabase(workspace, out committed, out ignored);
        var committedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (haveCommitted)
        {
            foreach (Dictionary<string, object> item in NewSaarRequests(committed))
            foreach (Dictionary<string, object> copy in NewSaarList(item, "copies"))
                committedHashes.Add(NewSaarText(copy, "sha256") ?? "");
            foreach (Dictionary<string, object> user in NewSaarList(committed, "users"))
            foreach (Dictionary<string, object> artifact in NewSaarList(user, "artifacts"))
                committedHashes.Add(NewSaarText(artifact, "sha256") ?? "");
            try
            {
                foreach (Dictionary<string, object> receipt in ReadLocalEvidenceMap(systemId).Values)
                    if (
                        receipt.ContainsKey("publishedSha256")
                        && receipt.ContainsKey("pdfSha256")
                        && receipt.ContainsKey("pending")
                        && !Convert.ToBoolean(receipt["pending"], CultureInfo.InvariantCulture)
                    )
                        committedHashes.Add(Convert.ToString(receipt["pdfSha256"], CultureInfo.InvariantCulture));
            }
            catch (InvalidDataException) { }
        }
        DateTime? committedAt = NewSaarsCommittedAt(workspace);
        foreach (string organization in organizations)
        {
            string directory = LocalNewSaarsHandledDirectory(systemId, organization);
            if (!Directory.Exists(directory))
                continue;
            EnsureNewSaarPlainPath(workspace, directory);
            string[] paths = Directory.GetFiles(directory);
            var noted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (
                string notePath in paths.Where(path =>
                    path.EndsWith(NewSaarNoteSuffix, StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                string id = Path.GetFileName(notePath),
                    source = notePath.Substring(0, notePath.Length - NewSaarNoteSuffix.Length);
                id = id.Substring(0, id.Length - NewSaarNoteSuffix.Length);
                Dictionary<string, object> note = ReadNewSaarNote(notePath, id);
                if (note == null)
                    continue;
                noted.Add(source);
                if (!File.Exists(source))
                {
                    TryDelete(notePath);
                    continue;
                }
                if (haveCommitted && NewSaarPurgeable(note, committed, committedHashes, committedAt))
                {
                    TryDelete(source);
                    TryDelete(notePath);
                    if (!File.Exists(source))
                        purged++;
                    continue;
                }
                if (NewSaarActionInRecord(note, local))
                    continue;
                var entry = new Dictionary<string, object>(note);
                entry.Remove("version");
                AddNewSaarHandledEntry(entries, entry, ref truncated);
            }
            // A file without a readable note is never purged; it can always be put back.
            foreach (string path in paths)
            {
                string name = Path.GetFileName(path);
                if (
                    noted.Contains(path)
                    || name.EndsWith(NewSaarNoteSuffix, StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(".", StringComparison.Ordinal)
                    || !Regex.IsMatch(name, "^[0-9a-f]{8}_.", RegexOptions.CultureInvariant)
                )
                    continue;
                long size = new FileInfo(path).Length;
                AddNewSaarHandledEntry(
                    entries,
                    new Dictionary<string, object>
                    {
                        { "id", name },
                        { "organization", organization },
                        { "name", name.Substring(9) },
                        { "sha256", size <= NewSaarHashLimit ? StreamedFileSha256(path) : "" },
                        { "size", size },
                        { "action", "unknown" },
                        { "handledUtc", "" },
                    },
                    ref truncated
                );
            }
        }
        return entries;
    }

    private static void AddNewSaarHandledEntry(
        List<object> entries,
        Dictionary<string, object> entry,
        ref bool truncated
    )
    {
        if (entries.Count >= NewSaarListLimit)
            truncated = true;
        else
            entries.Add(entry);
    }

    private static bool NewSaarPurgeable(
        Dictionary<string, object> note,
        Dictionary<string, object> committed,
        HashSet<string> committedHashes,
        DateTime? committedAt
    )
    {
        if (committedHashes.Contains(NewSaarText(note, "sha256")))
            return true;
        if (NewSaarUserHolds(committed, note))
            return true;
        DateTime handledAt;
        bool committedAfter =
            committedAt.HasValue
            && DateTime.TryParse(
                NewSaarText(note, "handledUtc"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out handledAt
            )
            && committedAt.Value.ToUniversalTime() > handledAt.ToUniversalTime();
        string requestId = NewSaarText(note, "requestId");
        if (requestId != null)
        {
            Dictionary<string, object> request = NewSaarRequests(committed)
                .FirstOrDefault(item => NewSaarText(item, "id") == requestId);
            if (request == null ? committedAfter : NewSaarText(request, "status") != "open")
                return true;
        }
        return NewSaarText(note, "action") == "clear" && committedAfter;
    }

    // Called when a Session Commit has written the shared records (publication phase manifest-committed). Records the
    // time for the clear and absent-request purge rules, only once the handled area exists; never fails the Commit.
    private static void MarkNewSaarsCommitted(string workspaceRoot)
    {
        try
        {
            string root = Path.Combine(workspaceRoot, SystemDirectoryName, NewSaarsHandledDirectoryName);
            if (Directory.Exists(root))
                AtomicWrite(
                    Path.Combine(root, NewSaarCommitMarkerName),
                    Encoding.ASCII.GetBytes(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture))
                );
        }
        catch (Exception) { }
    }

    private static DateTime? NewSaarsCommittedAt(string workspace)
    {
        try
        {
            string path = Path.Combine(
                workspace,
                SystemDirectoryName,
                NewSaarsHandledDirectoryName,
                NewSaarCommitMarkerName
            );
            DateTime value;
            if (
                File.Exists(path)
                && DateTime.TryParse(
                    File.ReadAllText(path, Encoding.ASCII).Trim(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out value
                )
            )
                return value;
        }
        catch (Exception) { }
        return null;
    }
}
