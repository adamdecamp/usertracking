using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Session Commit's part in keeping SAAR copies local (PortableSaarCopiesLocal.cs): it publishes the copies of open
/// requests after the records-file conflict check and before the records, fails closed on a different copy under a
/// name the records refer to, quarantines a local copy that differs from the records pulled at a reopen, and tidies
/// the local copies once the records are committed.
/// </summary>
internal sealed partial class PortableStorage
{
    private const int LocalWorkspacePublicationJournalVersion = 2;

    private sealed class SaarCopyPublication
    {
        public string RequestId;
        public string Organization;
        public string Filename;
        public string Sha256;
        public string Source;

        // The local copy is gone: Commit goes on only when the system folder already holds this copy.
        public bool Missing;
    }

    /// <summary>
    /// The copies this Commit publishes or checks: each copy a request open in the requested records refers to that the
    /// last committed records (the starting records saved in the local copy) do not record with the same SHA-256, even
    /// when its local copy is gone, and each committed copy whose local copy has no matching published marker. When the
    /// starting records cannot be read, every copy is checked. Reads only the local copy.
    /// </summary>
    private List<SaarCopyPublication> PlanSaarCopyPublication(
        string systemId,
        string workspaceRoot,
        Dictionary<string, object> requestedDatabase
    )
    {
        var plan = new List<SaarCopyPublication>();
        string root = LocalSaarCopiesRoot(workspaceRoot),
            ignored;
        Dictionary<string, object> baseDatabase;
        if (!TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out baseDatabase, out ignored))
            baseDatabase = null;
        foreach (Dictionary<string, object> request in SaarRequestsOf(requestedDatabase, systemId))
        {
            string id = SaarText(request, "id");
            if (SaarText(request, "status") != "open" || !SaarRequestFolderName(id) || !request.ContainsKey("copies"))
                continue;
            foreach (
                Dictionary<string, object> copy in ObjectArray(request["copies"])
                    .Select(value => value as Dictionary<string, object>)
            )
            {
                string filename = SaarText(copy, "filename"),
                    hash = SaarText(copy, "sha256").ToLowerInvariant(),
                    source = Path.Combine(root, id, filename);
                if (!SaarCopyName(filename))
                    continue;
                bool committed =
                    baseDatabase != null
                    && String.Equals(
                        RecordedSaarCopyHash(baseDatabase, systemId, id, filename),
                        hash,
                        StringComparison.OrdinalIgnoreCase
                    ),
                    missing = !File.Exists(source);
                // A committed copy was published before its records; the marker is trusted only for such a copy.
                if (committed && (missing || PublishedMarkerMatches(source, hash)))
                    continue;
                plan.Add(
                    new SaarCopyPublication
                    {
                        RequestId = id,
                        Organization = request.ContainsKey("person")
                            ? SaarText(request["person"] as Dictionary<string, object>, "organization")
                            : "",
                        Filename = filename,
                        Sha256 = hash,
                        Source = source,
                        Missing = missing,
                    }
                );
            }
        }
        return plan;
    }

    private static bool PublishedMarkerMatches(string source, string hash)
    {
        string published = source + SaarPublishedSuffix;
        return File.Exists(published)
            && String.Equals(
                File.ReadAllText(published, Encoding.ASCII).Trim(),
                hash,
                StringComparison.OrdinalIgnoreCase
            );
    }

    // The publication plan as the Commit journal records it.
    private static object[] SaarPublicationJournal(List<SaarCopyPublication> plan)
    {
        return plan.Select(item =>
                (object)
                    new Dictionary<string, object>
                    {
                        { "request", item.RequestId },
                        { "filename", item.Filename },
                        { "sha256", item.Sha256 },
                    }
            )
            .ToArray();
    }

    /// <summary>
    /// Publishes each planned copy to the system folder. Runs inside Session Commit after the records-file conflict
    /// check and before the records are written. A copy already there with the same SHA-256 is not written again, so an
    /// interrupted Commit can run again. A copy whose local copy is gone counts only when the system folder already
    /// holds it with the same SHA-256. A different file under the same name fails closed when the starting records
    /// cannot be read or when they or the records now in the system folder refer to that name, and is replaced only
    /// when neither does. Every failure is queued in the Recovery Center and stops the Commit before the records
    /// change. Returns how many were written.
    /// </summary>
    private int PublishSaarCopiesAtCommit(
        string systemId,
        string sharedRoot,
        string workspaceRoot,
        string targetStateHash,
        List<SaarCopyPublication> plan
    )
    {
        if (plan.Count == 0)
            return 0;
        int written = 0,
            done = 0;
        var failures = new List<string>();
        Dictionary<string, object> baseDatabase = null,
            currentDatabase = null;
        bool referencesRead = false;
        // Why the name may not be replaced, or null when no record refers to it. Read once; a failed read is retried.
        Func<SaarCopyPublication, string> referencedBy = item =>
        {
            if (!referencesRead)
            {
                string ignored,
                    current = ReadManifest(systemId);
                currentDatabase = current == null ? new Dictionary<string, object>() : ValidateDatabase(current);
                if (!TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out baseDatabase, out ignored))
                    baseDatabase = null;
                referencesRead = true;
            }
            if (baseDatabase == null)
                return "the starting records saved in the local copy could not be read, so RAPTOR cannot show that no committed record names it";
            return
                RecordedSaarCopyHash(baseDatabase, systemId, item.RequestId, item.Filename) != null
                    || RecordedSaarCopyHash(currentDatabase, systemId, item.RequestId, item.Filename) != null
                ? "a committed record names that file"
                : null;
        };
        foreach (SaarCopyPublication item in plan)
        {
            bool published = false;
            try
            {
                if (PublishSaarCopy(sharedRoot, workspaceRoot, item, referencedBy))
                    written++;
                published = true;
            }
            catch (Exception error)
            {
                string detail =
                    "SAAR request " + item.RequestId + " copy " + item.Filename + " — " + CleanLine(error.Message, 400);
                failures.Add(detail);
                QueueRecoveryRetry(
                    systemId,
                    "",
                    "saar-copy-publish",
                    Sha256("saar-copy-publish-v1\n" + item.RequestId + "\n" + item.Filename + "\n" + item.Sha256),
                    item.Organization,
                    detail
                );
            }
            if (published)
            {
                AppendPublicationProgress(workspaceRoot, "saar-copy", targetStateHash, ++done);
                FailAfter("commit-saar-copy-published");
            }
        }
        if (failures.Count > 0)
            throw new IOException(
                failures.Count.ToString(CultureInfo.InvariantCulture)
                    + " SAAR cop"
                    + (failures.Count == 1 ? "y" : "ies")
                    + " could not be published, so the records were not committed. Each is listed in the Recovery Center as Publishing a SAAR copy at Commit: "
                    + String.Join("; ", failures.Take(20))
            );
        return written;
    }

    // Returns true when the copy was written, false when the system folder already had it.
    private bool PublishSaarCopy(
        string sharedRoot,
        string workspaceRoot,
        SaarCopyPublication item,
        Func<SaarCopyPublication, string> referencedBy
    )
    {
        string directory = Path.Combine(SupportDirectory(sharedRoot, SaarInProgressDirectoryName), item.RequestId),
            destination = Path.Combine(directory, item.Filename);
        if (item.Missing)
        {
            if (
                !File.Exists(destination)
                || !String.Equals(
                    FileHashWithRetry(destination, SaarFormLimit),
                    item.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new FileNotFoundException(
                    "the copy the records name is in neither the local copy nor the system folder, so the records were not committed. If the original file is found (RAPTOR keeps any copy it set aside in "
                        + SaarQuarantineDirectoryName
                        + "\\"
                        + item.RequestId
                        + " in the local copy), put it back as "
                        + SaarInProgressDirectoryName
                        + "\\"
                        + item.RequestId
                        + "\\"
                        + item.Filename
                        + " in the local copy, or cancel the request, then Commit again."
                );
            WriteSaarSidecarIfChanged(destination, item, false);
            return false;
        }
        byte[] bytes = File.ReadAllBytes(item.Source);
        if (!String.Equals(Sha256Bytes(bytes), item.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            string moved = QuarantineSaarCopy(workspaceRoot, item.RequestId, item.Source);
            throw new InvalidDataException(
                "the local copy no longer matches the SHA-256 its request recorded. It was set aside in the local copy as "
                    + SaarQuarantineDirectoryName
                    + "\\"
                    + moved
                    + " and was not published."
            );
        }
        EnsureDirectory(directory);
        bool write = true;
        if (File.Exists(destination))
        {
            string reason;
            if (
                String.Equals(
                    FileHashWithRetry(destination, SaarFormLimit),
                    item.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                write = false;
            else if ((reason = referencedBy(item)) != null)
                throw new InvalidDataException(
                    "the system folder already holds a different "
                        + item.Filename
                        + " and "
                        + reason
                        + ", so it was not replaced. This copy stays in the local copy. To Commit the other changes, cancel the request and start it again."
                );
        }
        if (write)
            AtomicWrite(destination, bytes);
        WriteSaarSidecarIfChanged(destination, item, write);
        File.WriteAllText(item.Source + SaarPublishedSuffix, item.Sha256, Encoding.ASCII);
        TryDelete(item.Source + SaarHeldSuffix);
        return write;
    }

    private void WriteSaarSidecarIfChanged(string destination, SaarCopyPublication item, bool written)
    {
        string sidecar = destination + ".sha256",
            sidecarText = item.Sha256 + "  " + item.Filename + "\n";
        if (
            written
            || !File.Exists(sidecar)
            || !String.Equals(
                Encoding.ASCII.GetString(ReadAllBytesWithRetry(sidecar, 4096)),
                sidecarText,
                StringComparison.Ordinal
            )
        )
            AtomicWrite(sidecar, Encoding.ASCII.GetBytes(sidecarText));
    }

    // Moves a local copy (with its SHA-256 file and markers) to the quarantine folder; returns its new relative name.
    private static string QuarantineSaarCopy(string workspaceRoot, string requestId, string source)
    {
        string directory = Path.Combine(workspaceRoot, SystemDirectoryName, SaarQuarantineDirectoryName, requestId),
            target =
                Path.GetFileNameWithoutExtension(source)
                + "-"
                + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture)
                + ".pdf";
        Directory.CreateDirectory(directory);
        File.Move(source, Path.Combine(directory, target));
        if (File.Exists(source + ".sha256"))
            File.Move(source + ".sha256", Path.Combine(directory, target + ".sha256"));
        TryDelete(source + SaarPublishedSuffix);
        TryDelete(source + SaarHeldSuffix);
        return requestId + "\\" + target;
    }

    /// <summary>
    /// After a reopen or reconcile: a local copy whose SHA-256 differs from the copy of the same name in the records now
    /// open (for example a copy 03 another computer committed first) is moved to System\SAAR In Progress Quarantine in
    /// the local copy and listed in the Recovery Center. It is never served or published. Best effort; reads only the
    /// local copy.
    /// </summary>
    private void QuarantineMismatchedSaarCopies(
        string systemId,
        string workspaceRoot,
        Dictionary<string, object> database
    )
    {
        try
        {
            foreach (Tuple<string, string, string> copy in MismatchedSaarCopies(systemId, workspaceRoot, database))
                try
                {
                    string id = copy.Item1,
                        name = Path.GetFileName(copy.Item2),
                        moved = QuarantineSaarCopy(workspaceRoot, id, copy.Item2);
                    QueueRecoveryRetry(
                        systemId,
                        "",
                        "saar-copy-quarantine",
                        Sha256("saar-copy-quarantine-v1\n" + id + "\n" + name + "\n" + copy.Item3),
                        "",
                        "The local SAAR copy "
                            + id
                            + "\\"
                            + name
                            + " differs from the copy of that name in the records in the system folder, so it was set aside as "
                            + SaarQuarantineDirectoryName
                            + "\\"
                            + moved
                            + " in the local copy. RAPTOR will not use or publish it."
                    );
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // The local copies with another SHA-256 than the records give for that name: request, file and recorded SHA-256.
    private static IEnumerable<Tuple<string, string, string>> MismatchedSaarCopies(
        string systemId,
        string workspaceRoot,
        Dictionary<string, object> database
    )
    {
        string root = LocalSaarCopiesRoot(workspaceRoot);
        if (!Directory.Exists(root))
            yield break;
        foreach (string directory in Directory.EnumerateDirectories(root).ToArray())
        {
            string id = Path.GetFileName(directory);
            if (!SaarRequestFolderName(id))
                continue;
            foreach (
                string file in Directory.EnumerateFiles(directory, "*.pdf", SearchOption.TopDirectoryOnly).ToArray()
            )
            {
                string name = Path.GetFileName(file),
                    recorded = SaarCopyName(name) ? RecordedSaarCopyHash(database, systemId, id, name) : null;
                if (
                    recorded != null
                    && !String.Equals(LocalSaarSidecarHash(file), recorded, StringComparison.OrdinalIgnoreCase)
                )
                    yield return Tuple.Create(id, file, recorded);
            }
        }
    }

    /// <summary>
    /// After a Commit, in the local copy only: removes the copies of requests the published records end (including
    /// requests that started and ended in this session, which were never published), marks a copy no record refers to as
    /// no longer waiting once it is an hour old, and removes a request folder no record refers to once nothing in it has
    /// changed for 14 days. A failure is returned as a Commit warning.
    /// </summary>
    private void CleanLocalSaarCopiesAfterCommit(
        string systemId,
        Dictionary<string, object> database,
        List<string> warnings
    )
    {
        string root = LocalSaarCopiesRoot(LocalWorkspaceRoot(systemId));
        if (!Directory.Exists(root))
            return;
        Dictionary<string, Dictionary<string, object>> requests = SaarRequestsOf(database, systemId)
            .GroupBy(request => SaarText(request, "id"), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        DateTime now = DateTime.UtcNow;
        foreach (string directory in Directory.EnumerateDirectories(root).ToArray())
        {
            string id = Path.GetFileName(directory);
            if (!SaarRequestFolderName(id))
                continue;
            try
            {
                Dictionary<string, object> request;
                string[] files = Directory.GetFiles(directory);
                if (
                    requests.TryGetValue(id, out request)
                        ? SaarText(request, "status") != "open"
                        : files.All(file => File.GetLastWriteTimeUtc(file) < now - SaarOrphanGrace)
                )
                {
                    Directory.Delete(directory, true);
                    continue;
                }
                foreach (string file in files.Where(file => SaarCopyName(Path.GetFileName(file))))
                    if (
                        !File.Exists(file + SaarPublishedSuffix)
                        && !File.Exists(file + SaarHeldSuffix)
                        && RecordedSaarCopyHash(database, systemId, id, Path.GetFileName(file)) == null
                        && File.GetLastWriteTimeUtc(file) < now - SaarCopyCleanupGrace
                    )
                        File.WriteAllText(file + SaarHeldSuffix, LocalSaarSidecarHash(file), Encoding.ASCII);
            }
            catch (Exception error)
            {
                warnings.Add(
                    "The local copies of SAAR request "
                        + id
                        + " could not be tidied; RAPTOR tries again at the next Commit. "
                        + CleanLine(error.Message, 200)
                );
            }
        }
    }
}
