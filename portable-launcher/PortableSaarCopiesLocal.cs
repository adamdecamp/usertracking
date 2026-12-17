using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// SAAR copies are kept in the protected local copy (System\SAAR In Progress\&lt;request id&gt;\ beneath it) and Session
/// Commit publishes them to the system folder. Storing a copy touches nothing in the system folder. Commit publishes
/// only copies of requests still open in the records it commits, after the records-file conflict check, so a refused
/// Commit writes no copy; copies of a request that started and ended in the same session are never published. A Full
/// Access read uses the local copy only when it matches the SHA-256 the request recorded, otherwise the system folder;
/// Read-Only reads only committed copies from the system folder.
/// </summary>
internal sealed partial class PortableStorage
{
    internal const string SaarQuarantineDirectoryName = "SAAR In Progress Quarantine";

    /// <summary>How long a local copy no record refers to is kept before a Commit removes it.</summary>
    internal static readonly TimeSpan SaarOrphanGrace = TimeSpan.FromDays(14);

    // Beside a local copy: the system folder holds it (written after its publication was verified), or no record
    // referred to it at a Commit, so it no longer counts as waiting. Each holds the copy's SHA-256.
    private const string SaarPublishedSuffix = ".published";
    private const string SaarHeldSuffix = ".held";

    private static string LocalSaarCopiesRoot(string workspaceRoot)
    {
        return Path.Combine(workspaceRoot, SystemDirectoryName, SaarInProgressDirectoryName);
    }

    private static bool SaarRequestFolderName(string name)
    {
        return name != null && Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9-]{0,99}$", RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Stores the next copy of a request's form in the local copy and returns its filename, SHA-256 and size. The number
    /// follows both the copies the request records (recordedCopies, the highest copy number on the request) and the
    /// copies already in the local folder; the system folder is never listed.
    /// </summary>
    public string StoreSaarCopy(
        string systemId,
        string requestId,
        string expectedSha256,
        byte[] bytes,
        string recordedCopies
    )
    {
        if (bytes == null || bytes.Length == 0 || bytes.LongLength > SaarFormLimit)
            throw new InvalidDataException("The SAAR copy is empty or exceeds the 25 MB limit.");
        int recorded;
        if (
            recordedCopies == null
            || !Regex.IsMatch(recordedCopies, "^[0-9]{1,2}$", RegexOptions.CultureInvariant)
            || (recorded = Int32.Parse(recordedCopies, CultureInfo.InvariantCulture)) > SaarCopyLimit
        )
            throw new InvalidDataException("The SAAR copy request does not say how many copies the request records.");
        string hash = Sha256Bytes(bytes);
        if (!String.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The SAAR copy changed in transit. Try again.");
        using (var memory = new MemoryStream(bytes, false))
            ValidatePdfStream(memory, "SAAR copy.pdf", bytes.Length);
        lock (RootLock(systemId))
        {
            string directory = Path.Combine(
                LocalSaarCopiesRoot(LocalWorkspaceRoot(systemId)),
                ValidSaarRequestId(requestId)
            );
            Directory.CreateDirectory(directory);
            int next =
                Math.Max(
                    recorded,
                    Directory
                        .EnumerateFiles(directory, "*.pdf", SearchOption.TopDirectoryOnly)
                        .Select(Path.GetFileName)
                        .Where(SaarCopyName)
                        .Select(name => Int32.Parse(name.Substring(0, 2), CultureInfo.InvariantCulture))
                        .DefaultIfEmpty(0)
                        .Max()
                ) + 1;
            if (next > SaarCopyLimit)
                throw new InvalidDataException(
                    "A SAAR request keeps at most " + SaarCopyLimit.ToString(CultureInfo.InvariantCulture) + " copies."
                );
            string filename = next.ToString("00", CultureInfo.InvariantCulture) + ".pdf",
                path = Path.Combine(directory, filename);
            WriteLocalSaarFile(path, bytes);
            try
            {
                WriteLocalSaarFile(path + ".sha256", Encoding.ASCII.GetBytes(hash + "  " + filename + "\n"));
            }
            catch
            {
                TryDelete(path);
                throw;
            }
            return json.Serialize(
                new Dictionary<string, object>
                {
                    { "filename", filename },
                    { "sha256", hash },
                    { "size", bytes.Length },
                    { "publishAtCommit", true },
                }
            );
        }
    }

    // A local write: a temporary file renamed into place. The hash was checked in memory, so nothing is read back.
    private static void WriteLocalSaarFile(string path, byte[] bytes)
    {
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.Move(temporary, path);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    /// <summary>
    /// Reads one of the system's blank DD 2875 forms (no request; filename is then the form id, empty for the default)
    /// or one copy of a request. In Full Access the local copy is used when it matches its SHA-256 file and the SHA-256
    /// the request recorded (expectedSha256, when given); otherwise, and always in Read-Only, the system folder's copy
    /// is read and checked against the SHA-256 recorded when it was stored. With a request id the copy branch always
    /// runs, so a form id is never read as a copy name or the other way round.
    /// </summary>
    public byte[] ReadSaarFile(string systemId, string requestId, string filename, string expectedSha256 = null)
    {
        lock (RootLock(systemId))
        {
            if (String.IsNullOrEmpty(requestId))
            {
                string formName;
                return ReadSaarTemplateBytes(systemId, String.IsNullOrEmpty(filename) ? null : filename, out formName);
            }
            ValidSaarRequestId(requestId);
            if (!SaarCopyName(filename))
                throw new InvalidDataException("The SAAR copy name is invalid.");
            if (!String.IsNullOrEmpty(expectedSha256) && !IsSha256(expectedSha256))
                throw new InvalidDataException("The SAAR copy SHA-256 is invalid.");
            byte[] local = HoldsFullAccess(systemId)
                ? LocalSaarCopy(systemId, requestId, filename, expectedSha256)
                : null;
            if (local != null)
                return local;
            string path = Path.Combine(SaarRequestDirectory(systemId, requestId), filename),
                sidecar = path + ".sha256";
            if (!File.Exists(path) || !File.Exists(sidecar))
                throw new FileNotFoundException("That SAAR copy is no longer in " + SaarInProgressDirectoryName + ".");
            byte[] bytes = ReadAllBytesWithRetry(path, SaarFormLimit);
            string recorded = Encoding.ASCII.GetString(ReadAllBytesWithRetry(sidecar, 4096)).Split(' ')[0].Trim(),
                actual = Sha256Bytes(bytes);
            if (
                !String.Equals(actual, recorded, StringComparison.OrdinalIgnoreCase)
                || (
                    !String.IsNullOrEmpty(expectedSha256)
                    && !String.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)
                )
            )
                throw new InvalidDataException(
                    "The SAAR copy "
                        + requestId
                        + "\\"
                        + filename
                        + " changed after it was stored, so RAPTOR will not use it."
                );
            return bytes;
        }
    }

    // The local copy when it exists and matches its SHA-256 file and the expected SHA-256; otherwise null.
    private byte[] LocalSaarCopy(string systemId, string requestId, string filename, string expectedSha256)
    {
        try
        {
            string path = Path.Combine(LocalSaarCopiesRoot(LocalWorkspaceRoot(systemId)), requestId, filename),
                sidecar = path + ".sha256";
            if (!File.Exists(path) || !File.Exists(sidecar) || new FileInfo(path).Length > SaarFormLimit)
                return null;
            byte[] bytes = File.ReadAllBytes(path);
            string actual = Sha256Bytes(bytes);
            return
                String.Equals(actual, LocalSaarSidecarHash(path), StringComparison.OrdinalIgnoreCase)
                && (
                    String.IsNullOrEmpty(expectedSha256)
                    || String.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)
                )
                ? bytes
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string LocalSaarSidecarHash(string path)
    {
        string sidecar = path + ".sha256";
        return File.Exists(sidecar) ? File.ReadAllText(sidecar, Encoding.ASCII).Split(' ')[0].Trim() : "";
    }

    /// <summary>Local SAAR copies the next Session Commit still has to publish or settle. Reads only the local copy.</summary>
    private static int PendingSaarCopyCount(string workspaceRoot)
    {
        string root = LocalSaarCopiesRoot(workspaceRoot);
        if (!Directory.Exists(root))
            return 0;
        return Directory
            .EnumerateDirectories(root)
            .Where(directory => SaarRequestFolderName(Path.GetFileName(directory)))
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.pdf", SearchOption.TopDirectoryOnly))
            .Count(file =>
                SaarCopyName(Path.GetFileName(file))
                && !File.Exists(file + SaarPublishedSuffix)
                && !File.Exists(file + SaarHeldSuffix)
            );
    }

    // The SAAR requests of one system in a database, or none.
    private static IEnumerable<Dictionary<string, object>> SaarRequestsOf(
        Dictionary<string, object> database,
        string systemId
    )
    {
        if (database == null || !database.ContainsKey("systems"))
            return Enumerable.Empty<Dictionary<string, object>>();
        Dictionary<string, object> system = ObjectArray(database["systems"])
            .Select(value => value as Dictionary<string, object>)
            .FirstOrDefault(value =>
                value != null
                && String.Equals(
                    Convert.ToString(value["id"], CultureInfo.InvariantCulture),
                    systemId,
                    StringComparison.Ordinal
                )
            );
        if (system == null || !system.ContainsKey("saarRequests"))
            return Enumerable.Empty<Dictionary<string, object>>();
        return ObjectArray(system["saarRequests"])
            .Select(value => value as Dictionary<string, object>)
            .Where(value => value != null);
    }

    private static string SaarText(Dictionary<string, object> item, string key)
    {
        return item != null && item.ContainsKey(key)
            ? Convert.ToString(item[key], CultureInfo.InvariantCulture) ?? ""
            : "";
    }

    // The SHA-256 a database records for one copy of one request, or null when it records no such copy.
    private static string RecordedSaarCopyHash(
        Dictionary<string, object> database,
        string systemId,
        string requestId,
        string filename
    )
    {
        foreach (Dictionary<string, object> request in SaarRequestsOf(database, systemId))
            if (
                String.Equals(SaarText(request, "id"), requestId, StringComparison.Ordinal)
                && request.ContainsKey("copies")
            )
                foreach (object copy in ObjectArray(request["copies"]))
                    if (
                        String.Equals(
                            SaarText(copy as Dictionary<string, object>, "filename"),
                            filename,
                            StringComparison.Ordinal
                        )
                    )
                        return SaarText(copy as Dictionary<string, object>, "sha256").ToLowerInvariant();
        return null;
    }
}

internal sealed partial class TrackerContext
{
    // POST saar-copy: stores a SAAR copy in the local copy. "after" is the highest copy number the request records.
    private string SaarCopyRoute(string systemId, string target, byte[] body)
    {
        return storage.StoreSaarCopy(
            systemId,
            QueryValue(target, "request"),
            QueryValue(target, "sha256"),
            body,
            OptionalQueryValue(target, "after")
        );
    }
}
