using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

// The New SAARs routes. Every one reads and writes only the local workspace: nothing here touches the system folder,
// appends a shared audit line or marks the local copy changed. Read-Only sessions are refused before they get here,
// because these files are local and uncommitted (LauncherPolicy.ReadOnlyStorageActionAllowed has no entry for them).
internal sealed partial class TrackerContext
{
    // Program.cs sends every new-saar-* action here. Returns the JSON reply, or null when this method has already
    // answered (the file itself, or Not Found).
    private async Task<string> NewSaarRoute(
        NetworkStream stream,
        string systemId,
        string action,
        string method,
        string target,
        byte[] body
    )
    {
        bool get = method == "GET",
            post = method == "POST";
        if (get && action == "new-saar-list")
            return storage.ListNewSaars(systemId, OptionalQueryValue(target, "organization"));
        if (get && action == "new-saar-file")
        {
            byte[] bytes = storage.ReadNewSaarFile(
                systemId,
                QueryValue(target, "organization"),
                QueryValue(target, "file"),
                OptionalQueryValue(target, "sha256")
            );
            await Respond(stream, 200, "application/octet-stream", bytes, false, "no-store");
            return null;
        }
        if (post && action == "new-saar-open")
            return storage.OpenNewSaarsFolder(systemId, body);
        if (post && action == "new-saar-handle")
            return storage.HandleNewSaar(systemId, body);
        if (post && action == "new-saar-restore")
            return storage.RestoreNewSaar(systemId, body);
        if (post && action == "new-saar-move")
            return storage.MoveSyncFileToNewSaars(systemId, body);
        await Respond(stream, 404, "text/plain", Encoding.UTF8.GetBytes("Not Found"), false, "no-store");
        return null;
    }
}

internal sealed partial class PortableStorage
{
    // The listing stops at this many waiting files, and at this many handled entries, across the organizations read.
    internal const int NewSaarListLimit = 200;

    // Files up to this size are hashed by the listing and can be handled. new-saar-file serves at most SaarFormLimit.
    internal const long NewSaarHashLimit = 100L * 1024 * 1024;

    // The build has no long-path support, so a full path this long is refused per file with its own message.
    internal const int NewSaarPathLimit = 260;

    internal const long NewSaarRequestLimit = 4L * 1024;

    // Opens a folder in Explorer. Tests set it so no window opens.
    internal Action<string> NewSaarsFolderOpener { get; set; }

    // The waiting files (name, size, time, SHA-256) of one organization, or of every organization with a New SAARs
    // folder, at most NewSaarListLimit in all; a file whose path is too long, or that is a link, is listed with an
    // error and no hash. Runs the handled-area reconcile first and returns the entries that can still be put back.
    public string ListNewSaars(string systemId, string organization)
    {
        lock (RootLock(systemId))
        {
            string workspace = LocalWorkspaceRoot(systemId),
                organizations = Path.Combine(workspace, "Organizations");
            bool one = !String.IsNullOrEmpty(organization);
            string[] names = one
                ? new[] { ValidOrganizationName(organization) }
                : LocalNewSaarOrganizations(organizations);
            int purged;
            bool handledTruncated;
            List<object> handled = ReconcileNewSaarsHandled(
                systemId,
                workspace,
                one ? names : HandledNewSaarOrganizations(workspace),
                out purged,
                out handledTruncated
            );
            var files = new List<object>();
            bool truncated = false;
            foreach (string name in names)
            {
                string directory = Path.Combine(organizations, name, SafePart(name, 80) + NewSaarsSuffix);
                if (truncated || !Directory.Exists(directory))
                    continue;
                try
                {
                    EnsureNewSaarPlainPath(workspace, directory);
                }
                catch (UnauthorizedAccessException)
                {
                    if (one)
                        throw;
                    continue;
                }
                using (IEnumerator<string> found = Directory.EnumerateFiles(directory).GetEnumerator())
                    while (true)
                    {
                        string path;
                        try
                        {
                            if (!found.MoveNext())
                                break;
                            path = found.Current;
                        }
                        catch (PathTooLongException)
                        {
                            truncated = true;
                            break;
                        }
                        Dictionary<string, object> entry = NewSaarFileEntry(workspace, name, path);
                        if (entry == null)
                            continue;
                        if (files.Count >= NewSaarListLimit)
                        {
                            truncated = true;
                            break;
                        }
                        files.Add(entry);
                    }
            }
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { "files", files },
                    { "truncated", truncated },
                    { "handled", handled },
                    { "handledTruncated", handledTruncated },
                    { "purged", purged },
                }
            );
        }
    }

    // One waiting file: null for a temporary, hidden or system file; otherwise its name and organization with either
    // size, time and SHA-256 or an error (path-too-long, link, unreadable).
    private Dictionary<string, object> NewSaarFileEntry(string workspace, string organization, string path)
    {
        string name = path.Substring(path.LastIndexOfAny(new[] { '\\', '/' }) + 1);
        if (name.StartsWith(".isut-", StringComparison.Ordinal))
            return null;
        var entry = new Dictionary<string, object> { { "organization", organization }, { "name", name } };
        try
        {
            if (path.Length >= NewSaarPathLimit)
                throw new PathTooLongException();
            var info = new FileInfo(path);
            if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                return null;
            try
            {
                EnsureNewSaarPlainPath(workspace, path);
            }
            catch (UnauthorizedAccessException)
            {
                entry["error"] = "link";
                return entry;
            }
            entry["size"] = info.Length;
            entry["modifiedUtc"] = info.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture);
            entry["tooLarge"] = info.Length > SaarFormLimit;
            if (info.Length <= NewSaarHashLimit)
                entry["sha256"] = CachedNewSaarSha256(path, info);
        }
        catch (PathTooLongException)
        {
            entry.Remove("size");
            entry.Remove("modifiedUtc");
            entry.Remove("tooLarge");
            entry["error"] = "path-too-long";
        }
        catch (Exception error)
        {
            if (!(error is IOException) && !(error is UnauthorizedAccessException))
                throw;
            entry.Remove("size");
            entry.Remove("modifiedUtc");
            entry.Remove("tooLarge");
            entry["error"] = "unreadable";
        }
        return entry;
    }

    // Listing hashes by full path, size and last write time, so a refresh re-reads only new or changed files. Every
    // action still hashes the bytes it moves or serves; a handle that finds other bytes drops the cached hash.
    private readonly Dictionary<string, Tuple<long, DateTime, string>> newSaarHashes = new Dictionary<
        string,
        Tuple<long, DateTime, string>
    >(StringComparer.OrdinalIgnoreCase);

    private string CachedNewSaarSha256(string path, FileInfo info)
    {
        long size = info.Length;
        DateTime written = info.LastWriteTimeUtc;
        Tuple<long, DateTime, string> cached;
        lock (newSaarHashes)
            if (newSaarHashes.TryGetValue(path, out cached) && cached.Item1 == size && cached.Item2 == written)
                return cached.Item3;
        string sha256 = StreamedFileSha256(path);
        lock (newSaarHashes)
        {
            if (newSaarHashes.Count >= 4 * NewSaarListLimit)
                newSaarHashes.Clear();
            newSaarHashes[path] = Tuple.Create(size, written, sha256);
        }
        return sha256;
    }

    private void ForgetNewSaarSha256(string path)
    {
        lock (newSaarHashes)
            newSaarHashes.Remove(path);
    }

    // Refuses a path that is, or passes through, any link: a symbolic link or junction that could leave the workspace
    // (EnsureReparseSafePath), and any other reparse point on the path itself.
    private static void EnsureNewSaarPlainPath(string workspace, string path)
    {
        EnsureReparseSafePath(workspace, path);
        if (
            (File.Exists(path) || Directory.Exists(path))
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        )
            throw new UnauthorizedAccessException("The requested path is a link and is not allowed.");
    }

    // Each local organization folder whose name is a valid organization and which has a New SAARs folder.
    private static string[] LocalNewSaarOrganizations(string organizations)
    {
        if (!Directory.Exists(organizations))
            return new string[0];
        return Directory
            .EnumerateDirectories(organizations)
            .Select(path => Path.GetFileName(path))
            .Where(name =>
            {
                try
                {
                    return String.Equals(ValidOrganizationName(name), name, StringComparison.Ordinal)
                        && Directory.Exists(Path.Combine(organizations, name, SafePart(name, 80) + NewSaarsSuffix));
                }
                catch (InvalidDataException)
                {
                    return false;
                }
            })
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // A waiting file's name as the operator saved it: one plain file name, no folder part, nothing SafePart changes.
    private static string ValidNewSaarName(string name)
    {
        if (
            String.IsNullOrEmpty(name)
            || name.Length > 255
            || !String.Equals(SafePart(name, 255), name, StringComparison.Ordinal)
            || name.StartsWith(".isut-", StringComparison.Ordinal)
            || name.EndsWith(NewSaarNoteSuffix, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("The New SAARs file name is invalid.");
        return name;
    }

    // The checked path of one waiting file in the organization's New SAARs folder. A name from another organization,
    // a folder part, a link or a path too long for this build is refused; nothing is created.
    private string NewSaarWaitingPath(string systemId, string organization, string file, out string workspace)
    {
        string clean = ValidOrganizationName(organization),
            name = ValidNewSaarName(file);
        workspace = LocalWorkspaceRoot(systemId);
        string path = Path.Combine(workspace, "Organizations", clean, SafePart(clean, 80) + NewSaarsSuffix, name);
        if (path.Length >= NewSaarPathLimit)
            throw new InvalidDataException(
                "The file name is too long for RAPTOR to read. Rename it shorter in the New SAARs folder and check again."
            );
        if (!File.Exists(path))
            throw new FileNotFoundException("That file is no longer in the organization's New SAARs folder.");
        EnsureNewSaarPlainPath(workspace, path);
        return path;
    }

    // Reads one waiting file, at most SaarFormLimit, after checking it is still the version listed when a SHA-256 is
    // given.
    public byte[] ReadNewSaarFile(string systemId, string organization, string file, string sha256)
    {
        lock (RootLock(systemId))
        {
            string workspace,
                path = NewSaarWaitingPath(systemId, organization, file, out workspace);
            if (new FileInfo(path).Length > SaarFormLimit)
                throw new InvalidDataException("The file is larger than the 25 MB limit for a SAAR.");
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.LongLength > SaarFormLimit)
                throw new InvalidDataException("The file is larger than the 25 MB limit for a SAAR.");
            if (
                !String.IsNullOrEmpty(sha256)
                && !String.Equals(Sha256Bytes(bytes), sha256, StringComparison.OrdinalIgnoreCase)
            )
                throw new InvalidDataException("The file changed after it was listed. Check again.");
            return bytes;
        }
    }

    // Creates the organization's New SAARs folder on demand, without marking the local copy changed, and opens it in
    // Explorer.
    public string OpenNewSaarsFolder(string systemId, byte[] body)
    {
        Dictionary<string, object> request = NewSaarRequestBody(body);
        string directory = LocalNewSaarsDirectory(systemId, NewSaarText(request, "organization"));
        if (NewSaarsFolderOpener != null)
            NewSaarsFolderOpener(directory);
        else
            Process.Start(
                new ProcessStartInfo("explorer.exe", "\"" + directory.Replace("\"", "") + "\"")
                {
                    UseShellExecute = true,
                }
            );
        return json.Serialize(new Dictionary<string, object> { { "opened", true } });
    }

    private Dictionary<string, object> NewSaarRequestBody(byte[] body)
    {
        if (body == null || body.LongLength == 0 || body.LongLength > NewSaarRequestLimit)
            throw new InvalidDataException("The New SAARs request is empty or exceeds its size limit.");
        try
        {
            return ObjectDictionary(json.DeserializeObject(Encoding.UTF8.GetString(body)));
        }
        catch (Exception)
        {
            throw new InvalidDataException("The New SAARs request is invalid JSON.");
        }
    }

    private static string NewSaarText(Dictionary<string, object> request, string key)
    {
        object value;
        return request.TryGetValue(key, out value) ? value as string : null;
    }

    // The local record, or null when there is none or it cannot be read.
    private Dictionary<string, object> ReadNewSaarLocalDatabase(string workspace)
    {
        try
        {
            return File.Exists(LocalWorkspaceManifestPath(workspace)) ? ReadLocalWorkspaceDatabase(workspace) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // True when the record holds the note's action: the request has a copy with the file's SHA-256, or the user has an
    // artifact with that SHA-256 or with the SHA-256 of the artifact it was filed as. Never by name: filed names can
    // repeat. A clear is never in the record.
    private static bool NewSaarActionInRecord(Dictionary<string, object> note, Dictionary<string, object> database)
    {
        if (database == null)
            return false;
        string requestId = NewSaarText(note, "requestId"),
            userId = NewSaarText(note, "userId"),
            sha256 = NewSaarText(note, "sha256"),
            filed = NewSaarText(note, "evidenceSha256");
        if (requestId != null)
            return NewSaarRequests(database)
                .Where(item => NewSaarText(item, "id") == requestId)
                .SelectMany(item => NewSaarList(item, "copies"))
                .Any(copy => String.Equals(NewSaarText(copy, "sha256"), sha256, StringComparison.OrdinalIgnoreCase));
        return userId != null
            && NewSaarUserArtifacts(database, userId)
                .Select(artifact => NewSaarText(artifact, "sha256"))
                .Any(held =>
                    String.Equals(held, sha256, StringComparison.OrdinalIgnoreCase)
                    || (filed != null && String.Equals(held, filed, StringComparison.OrdinalIgnoreCase))
                );
    }

    // The SHA-256 of the one artifact filed under this name on the user in the local record that the committed record
    // does not already hold (an older artifact with the same name), or null when there is not exactly one.
    private string NewSaarFiledSha256(string workspace, string userId, string evidence)
    {
        Dictionary<string, object> committed;
        string ignored;
        var older = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (TryReadLocalWorkspaceBaseDatabase(workspace, out committed, out ignored))
            foreach (Dictionary<string, object> artifact in NewSaarUserArtifacts(committed, userId))
                older.Add(NewSaarText(artifact, "sha256") ?? "");
        string[] filed = NewSaarUserArtifacts(ReadNewSaarLocalDatabase(workspace), userId)
            .Where(artifact =>
                String.Equals(NewSaarText(artifact, "filename"), evidence, StringComparison.OrdinalIgnoreCase)
            )
            .Select(artifact => (NewSaarText(artifact, "sha256") ?? "").ToLowerInvariant())
            .Where(sha256 => IsSha256(sha256) && !older.Contains(sha256))
            .Distinct()
            .ToArray();
        return filed.Length == 1 ? filed[0] : null;
    }

    private static IEnumerable<Dictionary<string, object>> NewSaarUserArtifacts(
        Dictionary<string, object> database,
        string userId
    )
    {
        return NewSaarList(database, "users")
            .Where(user => NewSaarText(user, "id") == userId)
            .SelectMany(user => NewSaarList(user, "artifacts"));
    }

    private static IEnumerable<Dictionary<string, object>> NewSaarRequests(Dictionary<string, object> database)
    {
        return NewSaarList(database, "systems").SelectMany(system => NewSaarList(system, "saarRequests"));
    }

    private static IEnumerable<Dictionary<string, object>> NewSaarList(Dictionary<string, object> item, string key)
    {
        object value;
        object[] list = item != null && item.TryGetValue(key, out value) ? value as object[] : null;
        return list == null
            ? Enumerable.Empty<Dictionary<string, object>>()
            : list.OfType<Dictionary<string, object>>();
    }
}
