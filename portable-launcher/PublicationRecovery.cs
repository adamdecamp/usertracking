using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed partial class PortableStorage
{
    private int MoveEquivalentCommittedIntakeCopies(
        string workspaceRoot,
        string organization,
        string filename,
        string expectedPdfSha256,
        string completeDirectory
    )
    {
        if (!IsSha256(expectedPdfSha256))
            return 0;
        string organizationRoot = Path.Combine(workspaceRoot, "Organizations", organization),
            pendingUpload = Path.Combine(completeDirectory, PendingUploadDirectoryName);
        int moved = 0;
        foreach (
            string candidate in new[]
            {
                Path.Combine(organizationRoot, filename),
                Path.Combine(pendingUpload, filename),
            }
        )
        {
            if (!File.Exists(candidate))
                continue;
            string validationError;
            if (
                !TryValidateEvidenceFile(candidate, out validationError)
                || !String.Equals(EvidencePdfSha256(candidate), expectedPdfSha256, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            string destination = UniqueDestination(completeDirectory, filename);
            File.Move(candidate, destination);
            if (
                File.Exists(candidate)
                || !File.Exists(destination)
                || !String.Equals(EvidencePdfSha256(destination), expectedPdfSha256, StringComparison.OrdinalIgnoreCase)
            )
                throw new IOException(
                    "An equivalent committed intake copy did not complete its verified move to Complete."
                );
            moved++;
        }
        // The unzipped PDF a committed .pdf.zip was made from is redundant once the
        // ZIP is verified on the share and in Complete; remove only an exact match.
        string loosePdf = filename.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(organizationRoot, filename.Substring(0, filename.Length - 4))
            : null;
        if (
            loosePdf != null
            && File.Exists(loosePdf)
            && String.Equals(EvidencePdfSha256(loosePdf), expectedPdfSha256, StringComparison.OrdinalIgnoreCase)
        )
        {
            File.Delete(loosePdf);
            if (File.Exists(loosePdf))
                throw new IOException(
                    "The unzipped copy of a committed PDF could not be removed from the organization folder."
                );
            moved++;
        }
        return moved;
    }

    private long TransferPublicationEvidence(PublicationEvidence item, PublicationHashCache hashCache)
    {
        long transferred = 0L;
        if (!File.Exists(item.Destination))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(item.Destination));
            string temporary = Path.Combine(
                Path.GetDirectoryName(item.Destination),
                ".isut-" + Guid.NewGuid().ToString("N") + ".tmp.zip"
            );
            try
            {
                long copiedBytes;
                string streamedHash = StreamVerifiedEvidenceCopy(item.Source, temporary, out copiedBytes);
                if (copiedBytes > EvidenceLimit)
                    throw new InvalidDataException("A staged evidence file exceeds the publication size limit.");
                if (!String.Equals(streamedHash, item.SourceSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        "A locally prepared evidence file changed before transfer. The local session was preserved."
                    );
                try
                {
                    File.Move(temporary, item.Destination);
                }
                catch (IOException)
                {
                    if (!File.Exists(item.Destination))
                        throw;
                }
                transferred = copiedBytes;
                hashCache.Invalidate(item.Destination);
            }
            finally
            {
                TryDelete(temporary);
            }
        }
        if (!String.Equals(hashCache.Container(item.Destination), item.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException(
                "An evidence copy in the system folder failed SHA-256 verification after transfer. The records file was not changed."
            );
        return transferred;
    }

    private static bool HasUnindexedAssociatedLocalEvidence(string workspaceRoot, Dictionary<string, object> database)
    {
        var filenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (object userValue in ObjectArray(database["users"]))
        {
            Dictionary<string, object> user = ObjectDictionary(userValue);
            foreach (object artifactValue in ObjectArray(user["artifacts"]))
            {
                Dictionary<string, object> artifact = ObjectDictionary(artifactValue);
                string filename = Convert.ToString(artifact["filename"], CultureInfo.InvariantCulture);
                if (!String.IsNullOrWhiteSpace(filename))
                {
                    filenames.Add(filename);
                    if (filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        filenames.Add(filename + ".zip");
                }
            }
        }
        if (filenames.Count == 0)
            return false;
        string organizations = Path.Combine(workspaceRoot, "Organizations");
        if (!Directory.Exists(organizations))
            return false;
        foreach (
            DirectoryScanEntry organizationEntry in EnumerateDirectoryEntries(workspaceRoot, organizations)
                .Where(entry => entry.IsDirectory && !entry.IsReparsePoint)
        )
        {
            string organizationDirectory = organizationEntry.Path;
            foreach (DirectoryScanEntry entry in EnumerateDirectoryEntries(workspaceRoot, organizationDirectory))
                if (!entry.IsDirectory && filenames.Contains(Path.GetFileName(entry.Path)))
                    return true;
            string organization = Path.GetFileName(organizationDirectory),
                incoming = Path.Combine(organizationDirectory, organization + " Incoming");
            if (Directory.Exists(incoming))
            {
                EnsureReparseSafePath(workspaceRoot, incoming);
                foreach (DirectoryScanEntry entry in EnumerateDirectoryEntries(workspaceRoot, incoming))
                    if (!entry.IsDirectory && filenames.Contains(Path.GetFileName(entry.Path)))
                        return true;
            }
        }
        return false;
    }

    // A publication map is durable recovery state. Files can still be moved by a
    // completed retry, cleanup, or operator action before the next commit reads
    // that map. Reconcile those stale references by content hash before treating
    // the evidence as absent.
    private void ReconcileMissingPendingLocalEvidence(
        string systemId,
        Dictionary<string, object> database,
        Dictionary<string, Dictionary<string, object>> records,
        string workspaceRoot,
        PublicationHashCache hashCache,
        List<string> warnings,
        HashSet<string> isolatedEvidenceFilenames
    )
    {
        string sharedRoot = Root(systemId);
        bool changed = false;
        foreach (
            KeyValuePair<string, Dictionary<string, object>> pair in records
                .Where(value => Convert.ToBoolean(value.Value["pending"], CultureInfo.InvariantCulture))
                .ToArray()
        )
        {
            Dictionary<string, object> item = pair.Value;
            string localRelative = Convert.ToString(item["localPath"], CultureInfo.InvariantCulture).Replace('\\', '/'),
                expectedLocal = SafeRelativePath(workspaceRoot, localRelative);
            if (File.Exists(expectedLocal) && !IsFinalCompleteLocalEvidencePath(workspaceRoot, expectedLocal))
                continue;

            string recoveredComplete = FindVerifiedMovedLocalEvidence(workspaceRoot, item, hashCache, true);
            string recoveredShared = FindVerifiedSharedEvidence(sharedRoot, item, hashCache, recoveredComplete);
            if (!String.IsNullOrWhiteSpace(recoveredShared))
            {
                string relative = Relative(sharedRoot, recoveredShared).Replace(Path.DirectorySeparatorChar, '/'),
                    sharedHash = hashCache.Container(recoveredShared),
                    pdfHash = hashCache.Pdf(recoveredShared);
                var receipt = new Dictionary<string, object>
                {
                    { "destination", relative },
                    { "localPath", localRelative },
                    { "sha256", Convert.ToString(item["sha256"], CultureInfo.InvariantCulture) },
                    { "publishedSha256", sharedHash },
                    { "pdfSha256", pdfHash },
                    { "publicationSourceDestination", pair.Key },
                    { "pending", false },
                };
                var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (item.ContainsKey("aliases"))
                    foreach (object value in ObjectArray(item["aliases"]))
                        aliases.Add(Convert.ToString(value, CultureInfo.InvariantCulture).Replace('\\', '/'));
                if (!String.Equals(pair.Key, relative, StringComparison.OrdinalIgnoreCase))
                    aliases.Add(pair.Key);
                if (aliases.Count > 0)
                    receipt["aliases"] = aliases
                        .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                        .Cast<object>()
                        .ToArray();
                records.Remove(pair.Key);
                records[relative] = receipt;
                changed = true;
                continue;
            }

            string recoveredLocal = FindVerifiedMovedLocalEvidence(workspaceRoot, item, hashCache, false);
            if (!String.IsNullOrWhiteSpace(recoveredLocal))
            {
                string destination = Convert
                    .ToString(item["destination"], CultureInfo.InvariantCulture)
                    .Replace('\\', '/');
                if (
                    recoveredLocal.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && destination.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                )
                    destination += ".zip";
                RegisterLocalEvidenceInMap(
                    records,
                    workspaceRoot,
                    recoveredLocal,
                    destination,
                    pair.Key,
                    hashCache.Container(recoveredLocal)
                );
                changed = true;
                continue;
            }

            int removedReferences = RemoveMissingDatabaseEvidence(database, item, isolatedEvidenceFilenames);
            records.Remove(pair.Key);
            changed = true;
            string filename = Path.GetFileName(pair.Key),
                expectedShared = Convert.ToString(item["destination"], CultureInfo.InvariantCulture).Replace('\\', '/');
            warnings.Add(
                removedReferences > 0
                    ? filename
                        + (
                            String.IsNullOrWhiteSpace(recoveredComplete)
                                ? ": the pending local evidence was absent at " + localRelative
                                : ": a final local Complete copy was retained but was not resubmitted"
                        )
                        + " and no verified copy existed in the system folder at "
                        + expectedShared
                        + ". "
                        + removedReferences.ToString(CultureInfo.InvariantCulture)
                        + " user-record reference(s) were isolated as Missing; unrelated publication work continued."
                    : filename
                        + ": a stale unreferenced publication entry was removed because no file existed at "
                        + localRelative
                        + " or the expected system folder location "
                        + expectedShared
                        + "."
            );
        }
        if (changed)
            WriteLocalEvidenceMap(systemId, records);
    }

    private string FindVerifiedMovedLocalEvidence(
        string workspaceRoot,
        Dictionary<string, object> item,
        PublicationHashCache hashCache,
        bool finalCompleteOnly
    )
    {
        string expected = Convert.ToString(item["sha256"], CultureInfo.InvariantCulture);
        var relativeCandidates = EvidenceEntryRelativePaths(item);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in relativeCandidates)
        {
            names.Add(Path.GetFileName(relative));
            if (relative.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                names.Add(Path.GetFileName(relative) + ".zip");
            try
            {
                string exact = SafeRelativePath(workspaceRoot, relative);
                if (
                    File.Exists(exact)
                    && IsFinalCompleteLocalEvidencePath(workspaceRoot, exact) == finalCompleteOnly
                    && EvidenceHashMatches(exact, expected, hashCache)
                )
                    return exact;
                if (
                    relative.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(exact + ".zip")
                    && IsFinalCompleteLocalEvidencePath(workspaceRoot, exact + ".zip") == finalCompleteOnly
                    && EvidenceHashMatches(exact + ".zip", expected, hashCache)
                )
                    return exact + ".zip";
            }
            catch (ArgumentException) { }
        }
        string organization = EvidenceEntryOrganization(item),
            organizationRoot = String.IsNullOrWhiteSpace(organization)
                ? null
                : Path.Combine(workspaceRoot, "Organizations", organization);
        if (String.IsNullOrWhiteSpace(organizationRoot) || !Directory.Exists(organizationRoot))
            return null;
        var queue = new Queue<string>();
        var matches = new List<string>();
        queue.Enqueue(organizationRoot);
        int visitedDirectories = 0,
            visitedEntries = 0;
        while (queue.Count > 0 && visitedDirectories < 10000 && visitedEntries < 100000)
        {
            string directory = queue.Dequeue();
            visitedDirectories++;
            DirectoryScanEntry[] entries;
            try
            {
                entries = EnumerateDirectoryEntries(workspaceRoot, directory);
            }
            catch
            {
                continue;
            }
            foreach (DirectoryScanEntry entry in entries)
            {
                if (++visitedEntries > 100000)
                    break;
                if (entry.IsDirectory)
                {
                    if (!entry.IsReparsePoint)
                        queue.Enqueue(entry.Path);
                    continue;
                }
                if (!names.Contains(Path.GetFileName(entry.Path)))
                    continue;
                try
                {
                    EnsureReparseSafePath(workspaceRoot, entry.Path);
                    if (
                        IsFinalCompleteLocalEvidencePath(workspaceRoot, entry.Path) == finalCompleteOnly
                        && EvidenceHashMatches(entry.Path, expected, hashCache)
                    )
                        matches.Add(entry.Path);
                }
                catch { }
            }
        }
        return matches
            .OrderBy(LocalEvidenceRecoveryPriority)
            .ThenBy(value => value, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private string FindVerifiedSharedEvidence(
        string sharedRoot,
        Dictionary<string, object> item,
        PublicationHashCache hashCache,
        string completedLocal
    )
    {
        string expected = Convert.ToString(item["sha256"], CultureInfo.InvariantCulture);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relativeValue in EvidenceEntryRelativePaths(item))
        {
            string relative = relativeValue.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                ? relativeValue + ".zip"
                : relativeValue;
            if (!relative.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !seen.Add(relative))
                continue;
            try
            {
                string candidate = SafeRelativePath(sharedRoot, relative);
                if (!File.Exists(candidate))
                    continue;
                if (EvidenceHashMatches(candidate, expected, hashCache))
                    return candidate;
                if (
                    !String.IsNullOrWhiteSpace(completedLocal)
                    && String.Equals(
                        hashCache.Pdf(candidate),
                        hashCache.Pdf(completedLocal),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    private static List<string> EvidenceEntryRelativePaths(Dictionary<string, object> item)
    {
        var result = new List<string>();
        foreach (string key in new[] { "destination", "localPath", "publicationSourceDestination" })
            if (item.ContainsKey(key))
                AddEvidenceRelativePath(result, Convert.ToString(item[key], CultureInfo.InvariantCulture));
        if (item.ContainsKey("aliases"))
            foreach (object value in ObjectArray(item["aliases"]))
                AddEvidenceRelativePath(result, Convert.ToString(value, CultureInfo.InvariantCulture));
        return result;
    }

    private static void AddEvidenceRelativePath(List<string> paths, string value)
    {
        string normalized = (value ?? "").Replace('\\', '/');
        if (
            normalized.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase)
            && !paths.Contains(normalized, StringComparer.OrdinalIgnoreCase)
        )
            paths.Add(normalized);
    }

    private static string EvidenceEntryOrganization(Dictionary<string, object> item)
    {
        foreach (string relative in EvidenceEntryRelativePaths(item))
        {
            string[] parts = relative.Split('/');
            if (parts.Length >= 3 && String.Equals(parts[0], "Organizations", StringComparison.OrdinalIgnoreCase))
                return parts[1];
        }
        return "";
    }

    private static int LocalEvidenceRecoveryPriority(string path)
    {
        string normalized = path.Replace('\\', '/');
        if (
            normalized.Split('/').Any(IsCompleteStorageDirectory)
            && normalized.IndexOf("/" + PendingUploadDirectoryName + "/", StringComparison.OrdinalIgnoreCase) < 0
        )
            return 0;
        if (normalized.IndexOf("/" + PendingUploadDirectoryName + "/", StringComparison.OrdinalIgnoreCase) >= 0)
            return 1;
        if (normalized.IndexOf(" Incoming/", StringComparison.OrdinalIgnoreCase) >= 0)
            return 2;
        if (normalized.IndexOf(" Rework/", StringComparison.OrdinalIgnoreCase) >= 0)
            return 3;
        return 4;
    }

    private static bool IsFinalCompleteLocalEvidencePath(string workspaceRoot, string path)
    {
        string relative;
        try
        {
            string root =
                    Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar,
                full = Path.GetFullPath(path);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return false;
            relative = full.Substring(root.Length);
        }
        catch
        {
            return false;
        }
        string[] parts = relative.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries
        );
        return parts.Any(IsCompleteStorageDirectory)
            && !parts.Any(part => String.Equals(part, PendingUploadDirectoryName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool EvidenceHashMatches(string path, string expected, PublicationHashCache hashCache)
    {
        try
        {
            string validationError;
            if (!TryValidateEvidenceFile(path, out validationError))
                return false;
            if (String.Equals(hashCache.Container(path), expected, StringComparison.OrdinalIgnoreCase))
                return true;
            return path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && String.Equals(hashCache.Pdf(path), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static int RemoveMissingDatabaseEvidence(
        Dictionary<string, object> database,
        Dictionary<string, object> item,
        HashSet<string> isolatedEvidenceFilenames
    )
    {
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string value in EvidenceEntryRelativePaths(item))
            AddEvidenceReferenceVariants(references, value);
        string expected = Convert.ToString(item["sha256"], CultureInfo.InvariantCulture),
            entryOrganization = EvidenceEntryOrganization(item);
        int removed = 0;
        foreach (object userValue in ObjectArray(database["users"]))
        {
            Dictionary<string, object> user = ObjectDictionary(userValue);
            string organization = Convert.ToString(user["organization"], CultureInfo.InvariantCulture),
                safeOrganization = ValidOrganizationName(organization);
            var retained = new List<object>();
            foreach (object artifactValue in ObjectArray(user["artifacts"]))
            {
                Dictionary<string, object> artifact = ObjectDictionary(artifactValue);
                string filename = Convert.ToString(artifact["filename"], CultureInfo.InvariantCulture),
                    path = artifact.ContainsKey("path")
                        ? Convert.ToString(artifact["path"], CultureInfo.InvariantCulture).Replace('\\', '/')
                        : "";
                if (String.IsNullOrWhiteSpace(path))
                    path = Path.Combine(
                            "Organizations",
                            safeOrganization,
                            OrganizationArtifactStorageFolder(
                                ArtifactStorageFolder(Convert.ToString(artifact["kind"], CultureInfo.InvariantCulture)),
                                organization
                            ),
                            filename
                        )
                        .Replace(Path.DirectorySeparatorChar, '/');
                var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                AddEvidenceReferenceVariants(variants, path);
                bool pathMatch = variants.Any(references.Contains),
                    filenameHashMatch =
                        String.Equals(safeOrganization, entryOrganization, StringComparison.OrdinalIgnoreCase)
                        && EvidenceEntryRelativePaths(item)
                            .Any(value =>
                                String.Equals(Path.GetFileName(value), filename, StringComparison.OrdinalIgnoreCase)
                            )
                        && artifact.ContainsKey("sha256")
                        && String.Equals(
                            Convert.ToString(artifact["sha256"], CultureInfo.InvariantCulture),
                            expected,
                            StringComparison.OrdinalIgnoreCase
                        );
                if (pathMatch || filenameHashMatch)
                {
                    isolatedEvidenceFilenames.Add(organization + "\0" + filename);
                    removed++;
                    continue;
                }
                retained.Add(artifactValue);
            }
            user["artifacts"] = retained.ToArray();
        }
        return removed;
    }

    private static void AddEvidenceReferenceVariants(HashSet<string> references, string value)
    {
        string normalized = (value ?? "").Replace('\\', '/');
        if (!normalized.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase))
            return;
        references.Add(normalized);
        if (normalized.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase))
            references.Add(normalized.Substring(0, normalized.Length - 4));
        else if (normalized.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            references.Add(normalized + ".zip");
    }

    private static string CanonicalPublicationRelative(
        Dictionary<string, object> database,
        string relative,
        string filename
    )
    {
        string normalized = (relative ?? "").Replace('\\', '/');
        string[] parts = normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !String.Equals(parts[0], "Organizations", StringComparison.OrdinalIgnoreCase))
            return normalized;
        // Archive destinations are intentional retention locations and must not be
        // promoted back into an active document-type folder merely because a
        // disabled or historical user record still references the filename.
        if (IsArchiveEvidencePath(normalized))
            return normalized;
        string organization = ValidOrganizationName(parts[1]),
            stagedFilename = Path.GetFileName(filename ?? parts[2]);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (object userValue in ObjectArray(database["users"]))
        {
            Dictionary<string, object> user = ObjectDictionary(userValue);
            string userOrganization = user.ContainsKey("organization")
                ? Convert.ToString(user["organization"], CultureInfo.InvariantCulture)
                : "";
            if (!String.Equals(userOrganization, organization, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (object artifactValue in ObjectArray(user["artifacts"]))
            {
                Dictionary<string, object> artifact = ObjectDictionary(artifactValue);
                string recordedFilename = artifact.ContainsKey("filename")
                    ? Path.GetFileName(Convert.ToString(artifact["filename"], CultureInfo.InvariantCulture))
                    : "";
                bool same =
                    String.Equals(recordedFilename, stagedFilename, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(recordedFilename + ".zip", stagedFilename, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(recordedFilename, stagedFilename + ".zip", StringComparison.OrdinalIgnoreCase);
                if (!same)
                    continue;
                string folder = ArtifactStorageFolder(Convert.ToString(artifact["kind"], CultureInfo.InvariantCulture));
                candidates.Add(
                    Path.Combine(
                            "Organizations",
                            organization,
                            OrganizationArtifactStorageFolder(folder, organization),
                            stagedFilename
                        )
                        .Replace(Path.DirectorySeparatorChar, '/')
                );
            }
        }
        if (candidates.Count == 1)
            return candidates.Single();
        if (candidates.Count > 1)
            throw new InvalidDataException(
                "The staged ZIP matches more than one Document in the user records. Resolve which Document it belongs to before the next Commit."
            );
        if (parts.Length == 4 && IsArtifactStorageDirectory(parts[2]))
            return normalized;
        throw new InvalidDataException(
            "The staged ZIP "
                + stagedFilename
                + " is not associated with a Document in the user records. It was kept on this computer for Sync review and was not copied to an active organization folder in the system folder."
        );
    }
}
