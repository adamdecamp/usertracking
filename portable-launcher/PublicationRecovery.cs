using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed partial class PortableStorage
{
    // Makes the map rewrite in RestoreCommitCompletionFile fail, so a test can reach the branch that keeps the file in
    // Complete.
    internal static bool FailCommitCompletionMapRestoreForTests { get; set; }

    // Commit completion for one staged item failed after its receipt was put in the in-memory map. Put the earlier
    // entries back, then, when the file moved to Complete, try to move it back. If it stays in Complete, the receipt
    // goes back into memory too, so a later item's map save keeps the saved receipt pointing at the file in Complete.
    private void RollBackCommitCompletion(
        string systemId,
        Dictionary<string, Dictionary<string, object>> localEvidence,
        PublicationEvidence item,
        Dictionary<string, object> committedEntry,
        Dictionary<string, object> originalEntry,
        Dictionary<string, object> resolvedEntry,
        string completed
    )
    {
        localEvidence.Remove(item.Relative);
        if (resolvedEntry != null)
            localEvidence[item.Relative] = resolvedEntry;
        if (originalEntry != null)
            localEvidence[item.OriginalRelative] = originalEntry;
        if (completed == null)
            return;
        // No receipt was built, so the saved map never held one: move the file back as before.
        if (committedEntry == null)
        {
            if (File.Exists(completed) && !File.Exists(item.Source))
                File.Move(completed, item.Source);
            return;
        }
        if (RestoreCommitCompletionFile(systemId, localEvidence, completed, item.Source))
            return;
        localEvidence.Remove(item.OriginalRelative);
        localEvidence[item.Relative] = committedEntry;
    }

    // The saved map may already hold the committed receipt, so save the restored map again and move the file back only
    // when that save worked. Returns false only when that save failed: the file then stays in Complete, where the saved
    // receipt finds it. Nothing is deleted.
    private bool RestoreCommitCompletionFile(
        string systemId,
        Dictionary<string, Dictionary<string, object>> localEvidence,
        string completed,
        string source
    )
    {
        try
        {
            if (FailCommitCompletionMapRestoreForTests)
                throw new IOException("Injected failure while restoring the local evidence map.");
            WriteLocalEvidenceMap(systemId, localEvidence);
        }
        catch (Exception)
        {
            return false;
        }
        if (File.Exists(completed) && !File.Exists(source))
            File.Move(completed, source);
        return true;
    }

    private int MoveEquivalentCommittedIntakeCopies(
        string workspaceRoot,
        string organization,
        string filename,
        string expectedPdfSha256
    )
    {
        if (!IsSha256(expectedPdfSha256))
            return 0;
        string organizationRoot = Path.Combine(workspaceRoot, "Organizations", organization),
            pendingUpload = Path.Combine(
                LocalCompleteFolder(organizationRoot, organization),
                PendingUploadDirectoryName
            );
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
            string destination = CompletedPath(organizationRoot, organization, candidate, filename);
            // Neither Complete folder has room: the copy stays where it is.
            if (destination == null)
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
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
            RequireRoomToCopy(item.Destination, CommitCopyNameLength);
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
                    throw new InvalidDataException("A staged evidence file exceeds the Commit size limit.");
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
            throw PublicationVerificationFailed(
                "An evidence copy in the system folder failed SHA-256 verification after transfer. The records file was not changed."
            );
        return transferred;
    }

    // True when a recorded ZIP's name is too long for the local copy. A loose copy of such a Document stays where it is
    // without an entry in the local evidence map (StaysAsRecorded), so every Commit looks for one, whether or not the
    // local folders are known to have changed.
    private static bool RecordsLongName(string workspaceRoot, Dictionary<string, object> database)
    {
        return ObjectArray(database["users"])
            .SelectMany(user => ObjectArray(ObjectDictionary(user)["artifacts"]))
            .Any(value => PathOver(workspaceRoot, MapField(ObjectDictionary(value), "path") ?? "") + ".zip".Length > 0);
    }

    // True when a file named like a recorded artifact sits where Commit would look for it,
    // so the evidence fast path must not skip the full check. For a record with a SHA-256,
    // root and Incoming are matched on every recorded name, and document-type folders only
    // on recorded .pdf names: those are the files Commit can judge as matching or changed,
    // and leaving .pdf.zip names out keeps the fast path for already published local ZIPs.
    // A recorded .pdf name also stands for the ZIP beside it, which a stopped Commit made.
    // For a record without a SHA-256, Commit takes no file from another folder
    // (LocalFileOfRecordWithoutHash), so root and Incoming are matched on the recorded
    // place only, unless its ZIP has a name too long for the local copy: a file with that
    // name is then compared with the recorded one.
    private static bool HasUnindexedAssociatedLocalEvidence(string workspaceRoot, Dictionary<string, object> database)
    {
        var filenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashedPdfFilenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var places = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (object userValue in ObjectArray(database["users"]))
        {
            Dictionary<string, object> user = ObjectDictionary(userValue);
            foreach (object artifactValue in ObjectArray(user["artifacts"]))
            {
                Dictionary<string, object> artifact = ObjectDictionary(artifactValue);
                string filename = Convert.ToString(artifact["filename"], CultureInfo.InvariantCulture);
                if (String.IsNullOrWhiteSpace(filename))
                    continue;
                bool hashed = IsSha256(MapField(artifact, "sha256"));
                string recorded = (MapField(artifact, "path") ?? "").Replace('\\', '/');
                if (!hashed && recorded.Length > 0 && PathOver(workspaceRoot, ZipPathOf(recorded)) <= 0)
                {
                    places.UnionWith(
                        RecordedPlaces(recorded).Select(place => place.Replace('/', Path.DirectorySeparatorChar))
                    );
                    continue;
                }
                string[] matching = NamesWithZip(filename);
                filenames.UnionWith(matching);
                if (hashed && matching.Length > 1)
                    hashedPdfFilenames.UnionWith(matching);
            }
        }
        Func<DirectoryScanEntry, bool> matches = entry =>
            !entry.IsDirectory
            && (
                filenames.Contains(Path.GetFileName(entry.Path)) || places.Contains(Relative(workspaceRoot, entry.Path))
            );
        if (filenames.Count + places.Count == 0)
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
            DirectoryScanEntry[] organizationEntries = EnumerateDirectoryEntries(workspaceRoot, organizationDirectory);
            foreach (DirectoryScanEntry entry in organizationEntries)
                if (matches(entry))
                    return true;
            string organization = Path.GetFileName(organizationDirectory),
                incoming = Path.Combine(organizationDirectory, organization + " Incoming");
            if (Directory.Exists(incoming))
            {
                EnsureReparseSafePath(workspaceRoot, incoming);
                foreach (DirectoryScanEntry entry in EnumerateDirectoryEntries(workspaceRoot, incoming))
                    if (matches(entry))
                        return true;
            }
            if (hashedPdfFilenames.Count == 0)
                continue;
            // Document-type folders, the same ones FindLocalPublicationSource searches.
            foreach (
                DirectoryScanEntry folder in organizationEntries.Where(entry =>
                    entry.IsDirectory && !entry.IsReparsePoint
                )
            )
            {
                string name = Path.GetFileName(folder.Path);
                if (
                    IsReworkStorageDirectory(name)
                    || IsCompleteStorageDirectory(name)
                    || IsNewSaarsDirectory(name)
                    || String.Equals(folder.Path, incoming, StringComparison.OrdinalIgnoreCase)
                )
                    continue;
                foreach (DirectoryScanEntry entry in EnumerateDirectoryEntries(workspaceRoot, folder.Path))
                    if (!entry.IsDirectory && hashedPdfFilenames.Contains(Path.GetFileName(entry.Path)))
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
        HashSet<string> isolatedEvidenceFilenames,
        ChangedEvidenceSkips skips
    )
    {
        string sharedRoot = Root(systemId);
        Lazy<Dictionary<string, object>> committed = LastCommittedRecords(workspaceRoot);
        bool changed = false;
        foreach (
            KeyValuePair<string, Dictionary<string, object>> pair in records
                .Where(value => Convert.ToBoolean(value.Value["pending"], CultureInfo.InvariantCulture))
                .ToArray()
        )
        {
            Dictionary<string, object> item = pair.Value;
            string localRelative = Convert.ToString(item["localPath"], CultureInfo.InvariantCulture).Replace('\\', '/'),
                expectedLocal = RecordedPathUnder(workspaceRoot, localRelative);
            if (
                expectedLocal != null
                && File.Exists(expectedLocal)
                && !IsFinalCompleteLocalEvidencePath(workspaceRoot, expectedLocal)
            )
                continue;

            string recoveredComplete = FindVerifiedMovedLocalEvidence(workspaceRoot, item, hashCache, true);
            string recoveredShared = FindVerifiedSharedEvidence(sharedRoot, item, hashCache, recoveredComplete);
            // A file at a name that the ledger holds is another Document's, also when it has the same PDF.
            if (
                !String.IsNullOrWhiteSpace(recoveredShared)
                && !IsLedgerOccupied(
                    records,
                    Relative(sharedRoot, recoveredShared).Replace(Path.DirectorySeparatorChar, '/')
                )
            )
            {
                string relative = Relative(sharedRoot, recoveredShared).Replace(Path.DirectorySeparatorChar, '/'),
                    sharedHash = hashCache.Container(recoveredShared),
                    pdfHash = hashCache.Pdf(recoveredShared);
                // The receipt names the local file that holds the published evidence: the Complete copy when one
                // was found, otherwise the recorded path.
                var receipt = new Dictionary<string, object>
                {
                    { "destination", relative },
                    {
                        "localPath",
                        String.IsNullOrWhiteSpace(recoveredComplete)
                            ? localRelative
                            : Relative(workspaceRoot, recoveredComplete).Replace(Path.DirectorySeparatorChar, '/')
                    },
                    { "sha256", Convert.ToString(item["sha256"], CultureInfo.InvariantCulture) },
                    { "publishedSha256", sharedHash },
                    { "pdfSha256", pdfHash },
                    { "publicationSourceDestination", pair.Key },
                    { "pending", false },
                };
                // Sizes and times for local reads only when the Complete copy holds the published bytes; the local
                // copy is hashed again before its size and time are recorded.
                if (
                    !String.IsNullOrWhiteSpace(recoveredComplete)
                    && String.Equals(
                        Convert.ToString(receipt["sha256"], CultureInfo.InvariantCulture),
                        sharedHash,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    RecordCommittedCopyReceipt(receipt, recoveredComplete, recoveredShared, sharedHash);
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
                    destination = LocalZipName(systemId, records, destination + ".zip", pair.Key, recoveredLocal);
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

            // A file whose path is too long to open may be this Document: its entry and its record stay as they are, and
            // the rest of the Commit goes on without it.
            string unread =
                UnreadEvidence(workspaceRoot, item, pair.Key, false)
                ?? UnreadEvidence(sharedRoot, item, pair.Key, true);
            if (unread != null)
            {
                skips.Unread.Add(pair.Key);
                warnings.Add(unread);
                continue;
            }
            int keptReferences,
                removedReferences = RemoveMissingDatabaseEvidence(
                    database,
                    item,
                    isolatedEvidenceFilenames,
                    (artifact, path) => NamesAnotherFile(sharedRoot, artifact, path, item, committed, hashCache),
                    (artifact, path) => HoldsRecordedFile(sharedRoot, artifact, path, hashCache),
                    out keptReferences
                );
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
                : keptReferences > 0
                    ? filename
                        + ": the publication entry of a waiting file was removed because the file was absent at "
                        + localRelative
                        + ". "
                        + keptReferences.ToString(CultureInfo.InvariantCulture)
                        + " user-record reference(s) to that name are to another file, or to the copy in the system folder, and stay as they are."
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
                string exact = RecordedPathUnder(workspaceRoot, relative);
                if (exact == null)
                    continue;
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
                    if (!entry.IsReparsePoint && !IsNewSaarsDirectory(Path.GetFileName(entry.Path)))
                        queue.Enqueue(entry.Path);
                    continue;
                }
                if (
                    !names.Contains(Path.GetFileName(entry.Path))
                    && !(finalCompleteOnly && names.Any(name => MayBeCompletedAs(directory, name, entry.Path)))
                )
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
                string candidate = RecordedPathUnder(sharedRoot, relative);
                if (candidate == null || !File.Exists(candidate))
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

    // Removes the records of a waiting file that is gone. One that has its path but names another file stays (kept),
    // and so does one that has only its name and hash while the system folder has the file at the record's own path:
    // Commit put it there, and stopped before the local file left the local copy.
    private static int RemoveMissingDatabaseEvidence(
        Dictionary<string, object> database,
        Dictionary<string, object> item,
        HashSet<string> isolatedEvidenceFilenames,
        Func<Dictionary<string, object>, string, bool> namesAnotherFile,
        Func<Dictionary<string, object>, string, bool> holdsRecordedFile,
        out int kept
    )
    {
        kept = 0;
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
                if (pathMatch && !filenameHashMatch && namesAnotherFile(artifact, path))
                {
                    kept++;
                    pathMatch = false;
                }
                else if (!pathMatch && filenameHashMatch && holdsRecordedFile(artifact, path))
                {
                    kept++;
                    filenameHashMatch = false;
                }
                if (pathMatch || filenameHashMatch)
                {
                    // PublicationCsvFilenames looks for the second one when the row has no e-mail address.
                    isolatedEvidenceFilenames.Add(
                        organization + "\0" + (MapField(user, "email") ?? "").Trim() + "\0" + filename
                    );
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

    // What FindLocalPublicationSource saw for one recorded artifact. Path is the
    // verified same-named file, or, as before, the only same-named file (the caller
    // still checks it against the record). SameNamedFilesDiffer is true when the
    // record has a SHA-256, same-named files exist, and none of them matches it. Unmatched
    // has the files that do not match a recorded PDF, or, when there are several, a recorded ZIP.
    private sealed class LocalPublicationSource
    {
        public string Path;
        public bool Verified;
        public bool SameNamedFilesDiffer;
        public readonly List<string> Unmatched = new List<string>();
    }

    private LocalPublicationSource FindLocalPublicationSource(
        string workspaceRoot,
        string organization,
        string filename,
        string expectedHash
    )
    {
        var result = new LocalPublicationSource();
        string organizationRoot = Path.Combine(workspaceRoot, "Organizations", organization),
            incoming = Path.Combine(organizationRoot, SafePart(organization, 80) + " Incoming", filename),
            loose = Path.Combine(organizationRoot, filename);
        var candidates = new List<string>();
        foreach (string candidate in new[] { loose, incoming })
            if (File.Exists(candidate) && !candidates.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                candidates.Add(candidate);
        if (Directory.Exists(organizationRoot))
        {
            foreach (
                string directory in Directory.EnumerateDirectories(organizationRoot, "*", SearchOption.TopDirectoryOnly)
            )
            {
                string name = Path.GetFileName(directory);
                // A SAAR waiting in New SAARs is never published as evidence.
                if (IsReworkStorageDirectory(name) || IsCompleteStorageDirectory(name) || IsNewSaarsDirectory(name))
                    continue;
                string candidate = Path.Combine(directory, filename);
                if (File.Exists(candidate) && !candidates.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(candidate);
            }
        }
        // Only a recorded PDF is judged here. A recorded ZIP can still match a re-zipped copy
        // through its receipt, which the caller checks, so a ZIP never counts as "differs".
        if (IsSha256(expectedHash) && filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string candidate in candidates)
                if (!LocalPublicationCandidateMatches(candidate, expectedHash))
                    result.Unmatched.Add(candidate);
            result.SameNamedFilesDiffer = candidates.Count > 0 && result.Unmatched.Count == candidates.Count;
        }
        if (candidates.Count == 1)
        {
            result.Path = candidates[0];
            result.Verified =
                !IsSha256(expectedHash)
                || (
                    filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                        ? result.Unmatched.Count == 0
                        : LocalPublicationCandidateMatches(candidates[0], expectedHash)
                );
            return result;
        }
        if (IsSha256(expectedHash))
        {
            // For the warning, should the record be left as recorded: another record's file can be among them
            // (ForgetClaimedFile).
            if (filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                result.Unmatched.AddRange(
                    candidates.Where(candidate => !LocalPublicationCandidateMatches(candidate, expectedHash))
                );
            string[] verified = candidates
                .Where(candidate =>
                    String.Equals(
                        expectedHash,
                        candidate.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            ? EvidencePdfSha256(candidate)
                            : TryFileHash(candidate),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .ToArray();
            if (verified.Length == 1)
            {
                result.Path = verified[0];
                result.Verified = true;
            }
        }
        return result;
    }

    // A same-named file matches its record by its file SHA-256 or, for a ZIP, by the
    // SHA-256 of the PDF inside it. An unreadable file does not match.
    private static bool LocalPublicationCandidateMatches(string candidate, string expectedHash)
    {
        if (String.Equals(expectedHash, TryFileHash(candidate), StringComparison.OrdinalIgnoreCase))
            return true;
        if (!candidate.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            return String.Equals(expectedHash, EvidencePdfSha256(candidate), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // The local evidence map's copy of a recorded artifact, or its recorded location. Null when that place is too long for
    // the local copy: no file is there, and a committed Document needs none.
    private string MappedPublicationSource(
        Dictionary<string, Dictionary<string, object>> records,
        string root,
        string zipCanonical,
        string lookup
    )
    {
        Dictionary<string, object> mapped;
        // The recorded path or the map entry may name a New SAARs file; that is never a Commit source.
        if (!records.TryGetValue(zipCanonical, out mapped) && !records.TryGetValue(lookup, out mapped))
            return OutsideNewSaars(root, RecordedPathUnder(root, lookup));
        string candidate = RecordedPathUnder(root, Convert.ToString(mapped["localPath"], CultureInfo.InvariantCulture));
        return
            candidate != null
            && (
                Convert.ToBoolean(mapped["pending"], CultureInfo.InvariantCulture)
                || !IsFinalCompleteLocalEvidencePath(root, candidate)
            )
            ? OutsideNewSaars(root, candidate)
            : null;
    }

    private string TryMappedPublicationSource(
        Dictionary<string, Dictionary<string, object>> records,
        string root,
        string zipCanonical,
        string lookup
    )
    {
        try
        {
            return MappedPublicationSource(records, root, zipCanonical, lookup);
        }
        catch (Exception error)
        {
            if (error is InvalidDataException || error is UnauthorizedAccessException || error is IOException)
                return null;
            throw;
        }
    }

    private static bool RecordedPublicationSourceMatches(
        string source,
        string expected,
        bool recordedZip,
        string zipCanonical,
        Dictionary<string, Dictionary<string, object>> records,
        PublicationHashCache hashCache
    )
    {
        bool sourceZip = source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        string sourceExpectedHash =
            sourceZip && recordedZip ? hashCache.Container(source)
            : sourceZip ? hashCache.Pdf(source)
            : hashCache.Container(source);
        if (!IsSha256(expected) || String.Equals(expected, sourceExpectedHash, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!recordedZip || !sourceZip)
            return false;
        Dictionary<string, object> receipt;
        return records.TryGetValue(zipCanonical, out receipt)
            && !Convert.ToBoolean(receipt["pending"], CultureInfo.InvariantCulture)
            && receipt.ContainsKey("pdfSha256")
            && String.Equals(
                hashCache.Pdf(source),
                Convert.ToString(receipt["pdfSha256"], CultureInfo.InvariantCulture),
                StringComparison.OrdinalIgnoreCase
            );
    }

    // A recorded artifact whose local file no longer matches its record is left
    // exactly as recorded. The changed file is not compressed, moved, renamed,
    // published or deleted; the rest of the Commit continues.
    private static void SkipChangedRecordedEvidence(
        string organization,
        string filename,
        LocalPublicationSource found,
        string changedSource,
        ChangedEvidenceSkips skips
    )
    {
        string[] files = found
            .Unmatched.Concat(new[] { changedSource })
            .Where(path => !String.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .ToArray();
        skips.Sources.UnionWith(files);
        string warning = ChangedRecordedEvidenceWarning(organization, filename);
        if (skips.Warnings.Contains(warning))
        {
            skips.Files[warning].UnionWith(files);
            return;
        }
        skips.Warnings.Add(warning);
        skips.Files[warning] = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        skips.AuditLines.Add(
            "COMMIT EVIDENCE LEFT AS RECORDED: "
                + CleanLine(filename, ChangedEvidenceFilenameLimit)
                + " ("
                + CleanLine(organization, 80)
                + ") in the local copy no longer matches the recorded version; it was not committed; the user record keeps the recorded version and the local file was not changed"
        );
    }

    // Recorded artifacts left as recorded during one Commit because their local file changed.
    private sealed class ChangedEvidenceSkips
    {
        // Full paths of the changed local files. They stay local and unpublished.
        public readonly HashSet<string> Sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // One audit line for each warning, in the same order.
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> AuditLines = new List<string>();

        // The changed local files that each warning is about.
        public readonly Dictionary<string, HashSet<string>> Files = new Dictionary<string, HashSet<string>>();

        // Full paths of local files at the recorded place of a record with no hash that are not taken for its file
        // (LeaveLocalFile). They stay local and unpublished; the ones with a warning are in Sources too.
        public readonly HashSet<string> PassedOver = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Recorded paths of Documents that need no work although a local copy is here (StaysAsRecorded).
        public readonly HashSet<string> Kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Destinations of waiting Documents whose file cannot be opened (UnreadEvidence). They stay waiting.
        public readonly HashSet<string> Unread = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private const int ChangedEvidenceFilenameLimit = 120;

    // Present while a Commit left a changed file as recorded. It turns off the evidence
    // fast path and reports evidence work pending, so every later Commit checks the file
    // again and repeats the warning until the file or the record is fixed.
    private const string LocalWorkspaceChangedEvidenceMarkerFilename = "workspace-changed-evidence.v1";

    private static bool ChangedRecordedEvidencePending(string workspaceRoot)
    {
        return File.Exists(
            Path.Combine(workspaceRoot, SystemDirectoryName, LocalWorkspaceChangedEvidenceMarkerFilename)
        );
    }

    private static void UpdateChangedRecordedEvidenceMarker(string workspaceRoot, ChangedEvidenceSkips skips)
    {
        string marker = SystemFile(workspaceRoot, LocalWorkspaceChangedEvidenceMarkerFilename);
        if (skips.Warnings.Count == 0)
            TryDelete(marker);
        else
            AtomicWrite(
                marker,
                System.Text.Encoding.ASCII.GetBytes(
                    skips.Warnings.Count.ToString(CultureInfo.InvariantCulture) + Environment.NewLine
                )
            );
    }

    // The launcher writes its own audit line for each skipped file, so the record does not
    // depend on the browser (for example at Log Off) or on its warning count limits.
    private List<string> AuditChangedRecordedEvidence(string systemId, ChangedEvidenceSkips skips)
    {
        var failures = new List<string>();
        if (skips.AuditLines.Count == 0)
            return failures;
        try
        {
            AppendAuditBatch(systemId, skips.AuditLines.ToArray());
        }
        catch (Exception error)
        {
            failures.Add(
                "The audit log could not record the evidence left as recorded during this Commit: "
                    + CleanLine(error.Message, 240)
            );
        }
        return failures;
    }

    // Bounded so the browser accepts it (each warning is limited to 500 characters).
    internal static string ChangedRecordedEvidenceWarning(string organization, string filename)
    {
        return CleanLine(filename, ChangedEvidenceFilenameLimit)
            + " ("
            + CleanLine(organization, 80)
            + "): the local copy no longer matches the recorded version, so it was not committed and the user's record keeps the recorded version. Check the file. To record this version, open the user's record, choose this file for the document and store it. The file stays in the local copy.";
    }
}
