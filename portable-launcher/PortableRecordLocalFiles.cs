using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Which local file a record with no hash means, when Commit prepares the local files (PrepareLocalPublicationEvidence).
// Such a record cannot be told from another one by the file, so a file is never looked for by its name. It is taken only
// when all of these hold; P.pdf and P.pdf.zip count as one name:
// - no other record has that name;
// - the system folder has no file with it, and no file move that waits gives or takes it. The ZIP of a recorded P.pdf
//   does not count while it leaves P.pdf.zip at this Commit (NamesThatStay): the record would name no file after it. The
//   new file is then stored under a name of its own (FreeZipName). Nor does it count once the new file waits under such a
//   name: a Commit that stopped decided so, and can have left the move for review;
// - the file is at the recorded place in the local copy, or it is the one of the entry that waits for Commit under that
//   name, with the bytes the entry gives;
// - no Commit that stopped has written the record without the file already. The name can have been free since then, when
//   the file that had it was removed, and the same request must give the same records.
// Else the record stays as it is. A file in the Incoming or the organization folder waits for Sync. A ZIP that waits for
// Commit, or an archived PDF, which Commit compresses first, is stored as any other, with a _CONFLICT_ name when another
// file has the name; the reference step then says whether the record can mean it (PortableRecordReferences.cs). Any
// other local file at the recorded place stays in the local copy, with the warning for a changed file unless it holds the
// Document that is on the system folder.
//
// Also what the hash of a moved file proves: which records may get it, and which entries of the published index are marked
// as recovered.
internal sealed partial class PortableStorage
{
    private sealed class RecordedName
    {
        public Dictionary<string, object> Artifact;

        // Without .zip after .pdf.
        public string Name;
    }

    // Every record by its name. Made before Commit changes a record, so the order of the records does not matter.
    private static ILookup<string, RecordedName> RecordedNames(Dictionary<string, object> database)
    {
        return ObjectArray(database["users"])
            .Select(ObjectDictionary)
            .SelectMany(user =>
                ObjectArray(user["artifacts"])
                    .Select(ObjectDictionary)
                    .Select(artifact => new RecordedName
                    {
                        Artifact = artifact,
                        Name = WithoutZip(ReferencePath(artifact, MapField(user, "organization"))),
                    })
            )
            .ToLookup(item => item.Name, StringComparer.OrdinalIgnoreCase);
    }

    // The local file of the record, or null. recorded: the record's path; zip: where Commit puts its ZIP; held: the names
    // that the move ledger holds (LedgerNames); written: RecordsOfStoppedCommit.
    private string LocalFileOfRecordWithoutHash(
        string systemId,
        Dictionary<string, object> artifact,
        string organization,
        string recorded,
        string zip,
        Dictionary<string, Dictionary<string, object>> records,
        HashSet<string> held,
        ILookup<string, RecordedName> names,
        Lazy<Dictionary<string, object>> written,
        PublicationHashCache hashCache,
        ChangedEvidenceSkips skips
    )
    {
        string root = LocalWorkspaceRoot(systemId),
            name = WithoutZip(recorded);
        Dictionary<string, object> entry = WaitingFileOf(records, recorded, zip);
        string file = entry == null ? null : RecordedPathUnder(root, MapField(entry, "localPath"));
        if (file == null || !File.Exists(file) || !SamePath(hashCache.Container(file), MapField(entry, "sha256")))
        {
            file = LocalFileAtRecordedPlace(root, recorded);
            entry = file == null ? null : EntryOfFile(records, root, file);
        }
        if (file == null)
        {
            LeaveLongNamedFile(systemId, artifact, organization, recorded, zip, hashCache, skips);
            return null;
        }
        string entryName = entry == null ? name : WithoutZip(MapField(entry, "destination"));
        bool waiting = entry != null && MapFlag(entry, "pending");
        // The local copy of a committed file that has another name.
        if (entry != null && !waiting && !SamePath(entryName, name))
            return null;
        // Other records with a name of the file: the record's, the one the entry has, and that of its place.
        Dictionary<string, object>[] others = new[]
        {
            name,
            entryName,
            WithoutZip(Relative(root, file).Replace(Path.DirectorySeparatorChar, '/')),
        }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(item => names[item])
            .Select(item => item.Artifact)
            .Where(item => !Object.ReferenceEquals(item, artifact))
            .ToArray();
        if (
            others.Length == 0
            && !HasFileOrMoveAt(systemId, records, held, recorded)
            && (written.Value == null || !ArtifactsAt(written.Value, recorded).Any(GivesNoHash))
        )
            return file;
        // The file of a record that gives its hash is that record's.
        if (
            !others.Any(item =>
                IsSha256(MapField(item, "sha256")) && LocalPublicationCandidateMatches(file, MapField(item, "sha256"))
            )
        )
            LeaveLocalFile(systemId, records, organization, recorded, file, waiting ? entry : null, hashCache, skips);
        return null;
    }

    // The records in the system folder when they changed since the local copy's starting point, else null: a Commit of this
    // computer that stopped has written them, or this Commit will be refused.
    private Lazy<Dictionary<string, object>> RecordsOfStoppedCommit(string systemId)
    {
        return new Lazy<Dictionary<string, object>>(() =>
        {
            LocalWorkspaceState state = ReadLocalWorkspaceState(LocalWorkspaceRoot(systemId));
            string manifest = SystemFile(Root(systemId), ManifestFilename);
            return
                state == null
                || !File.Exists(manifest)
                || SamePath(ReadManifestChecksumHash(manifest, false), state.BaseSharedSha256)
                ? null
                : PublishedRecords(systemId).Value;
        });
    }

    // The entry that waits for Commit under the recorded name, or under zip with the recorded name as an earlier one, as
    // Commit registers the ZIP of a PDF that is recorded elsewhere. A record that names a ZIP never means a loose PDF.
    private static Dictionary<string, object> WaitingFileOf(
        Dictionary<string, Dictionary<string, object>> records,
        string recorded,
        string zip
    )
    {
        foreach (string name in new[] { zip, ZipPathOf(recorded), recorded })
        {
            Dictionary<string, object> item;
            if (
                records.TryGetValue(name, out item)
                && MapFlag(item, "pending")
                && (SamePath(WithoutZip(name), WithoutZip(recorded)) || HasAlias(item, recorded))
            )
                return item;
        }
        return null;
    }

    private static Dictionary<string, object> EntryOfFile(
        Dictionary<string, Dictionary<string, object>> records,
        string root,
        string file
    )
    {
        return records.Values.FirstOrDefault(item =>
            !IsMoveOnlyEntry(item) && SamePath(RecordedPathUnder(root, MapField(item, "localPath")), file)
        );
    }

    private static string LocalFileAtRecordedPlace(string root, string recorded)
    {
        return RecordedPlaces(recorded)
            .Select(path => RecordedPathUnder(root, path))
            .FirstOrDefault(path => path != null && File.Exists(path));
    }

    // Where the local copy can have the file recorded at the path: there, or, for a PDF, as the ZIP beside it, which a
    // Commit made before it stopped. The files of an Incoming folder are moved to the organization folder when the system
    // is opened (MigrateLegacyRetainedEvidence).
    private static string[] RecordedPlaces(string recorded)
    {
        string[] names = NamesWithZip(recorded),
            parts = recorded.Split('/');
        return parts.Length == 4 && IsOrganizationIncomingEvidencePath(recorded)
            ? names.Concat(names.Select(name => parts[0] + "/" + parts[1] + "/" + Path.GetFileName(name))).ToArray()
            : names;
    }

    // For the first Commit of an old local copy, which looks at every local file: true when found, a ZIP in an organization
    // folder that no entry has, waits for Sync. A record with no hash has the name that the ZIP would be stored under
    // (destination), and no record of that name gives its hash.
    private static bool WaitsForSync(Dictionary<string, object> database, string found, string destination, string file)
    {
        if (found.Split('/').Length != 3)
            return false;
        Dictionary<string, object>[] named = RecordedNames(database)[WithoutZip(destination)]
            .Select(item => item.Artifact)
            .ToArray();
        return named.Any(GivesNoHash)
            && !named.Any(item =>
                !GivesNoHash(item) && LocalPublicationCandidateMatches(file, MapField(item, "sha256"))
            );
    }

    // True when the system folder has a file with the recorded name, or a waiting move or an old copy has it. A name too
    // long to look up has one when its folder lists it.
    private bool HasFileOrMoveAt(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        HashSet<string> held,
        string recorded
    )
    {
        string root = Root(systemId);
        string[] names = NamesThatStay(records, recorded);
        return names.Any(held.Contains) || names.Any(path => HasFileAt(root, path));
    }

    // The names that recorded stands for. Not the ZIP of a recorded PDF when this Commit takes it away: a waiting move has
    // it as its old name, or it is an old copy that waits to be removed, and no move gives the name to another file. The
    // record does not cancel that move, as it names the PDF. Also not when the PDF's own ZIP waits under a free name: it got
    // that name because another file has this one.
    private static string[] NamesThatStay(Dictionary<string, Dictionary<string, object>> records, string recorded)
    {
        string[] names = NamesWithZip(WithoutZip(recorded));
        if (!IsPdfPath(recorded))
            return names;
        bool waits = WaitingFreeNamedZips(records).Any(item => HasAlias(item, recorded));
        return names
            .Where(name =>
                SamePath(name, recorded)
                || (
                    !waits
                    && (
                        !records.Values.Any(item =>
                            SamePath(MapField(item, "shareSource"), name)
                            || OldCopySources(item).Any(source => SamePath(source, name))
                        )
                        || records.Values.Any(item =>
                            HasShareLedgerFields(item) && SamePath(MapField(item, "destination"), name)
                        )
                    )
                )
            )
            .ToArray();
    }

    private static bool HasFileAt(string sharedRoot, string path)
    {
        string file = RecordedPathUnder(sharedRoot, path);
        return file == null ? MayHoldLongName(sharedRoot, path) : ShareFileExists(sharedRoot, file);
    }

    private static string[] NamesWithZip(string name)
    {
        return IsPdfPath(name) ? new[] { name, name + ".zip" } : new[] { name };
    }

    // A local file at the recorded place that is not taken stays there. A ZIP that waits for Commit (waiting: its entry), or
    // a PDF whose ZIP Commit stores without a record (PrepareLocalPublicationEvidence, for an archived one), is stored as
    // any other. The file is compared with those that the name stands for on the system folder; one that differs from them
    // all, or has none to compare with, gets the warning. A first Commit that looks at every local file passes both kinds
    // by, except a ZIP beside the ZIP of the same Document, which it takes for that one.
    private void LeaveLocalFile(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        string organization,
        string recorded,
        string file,
        Dictionary<string, object> waiting,
        PublicationHashCache hashCache,
        ChangedEvidenceSkips skips
    )
    {
        if (waiting != null && (!IsPdfPath(file) || ContainsManagedStorageDirectory(MapField(waiting, "destination"))))
            return;
        string same = StoredFilesNamed(Root(systemId), records, recorded)
            .FirstOrDefault(path => HoldsSameDocument(path, file, hashCache));
        if (same == null)
            SkipChangedRecordedEvidence(
                organization,
                Path.GetFileName(recorded),
                new LocalPublicationSource(),
                file,
                skips
            );
        if (same == null || IsPdfPath(same) || IsPdfPath(file))
            skips.PassedOver.Add(Path.GetFullPath(file));
    }

    // The files on the system folder that the name of path stands for: those that have it (NamesThatStay), and the one that
    // a waiting move gives it to at Commit.
    private static string[] StoredFilesNamed(
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        string path
    )
    {
        string[] names = NamesThatStay(records, path);
        return names
            .Concat(
                records
                    .Values.Where(item =>
                        HasPendingShareMove(item) && names.Any(name => SamePath(MapField(item, "destination"), name))
                    )
                    .Select(item => MapField(item, "shareSource"))
            )
            .Select(name => RecordedPathUnder(sharedRoot, name))
            .Where(file => file != null && ShareFileExists(sharedRoot, file))
            .ToArray();
    }

    // A record whose path is too long for the local copy has no recorded place there. A file with its name in another
    // folder is only compared with the recorded one (StaysAsRecorded), never taken.
    private void LeaveLongNamedFile(
        string systemId,
        Dictionary<string, object> artifact,
        string organization,
        string recorded,
        string zip,
        PublicationHashCache hashCache,
        ChangedEvidenceSkips skips
    )
    {
        string root = LocalWorkspaceRoot(systemId);
        if (PathOver(root, zip) <= 0)
            return;
        string file = FindLocalPublicationSource(root, organization, MapField(artifact, "filename"), "").Path;
        if (file != null)
            StaysAsRecorded(systemId, artifact, recorded, zip, file, hashCache, skips);
    }

    // For a record at path, where Commit put a file it knows the hash of: a record with a hash may get the new one, and one
    // with none only when no other record has the name.
    private static bool MayGetHash(
        Dictionary<string, object> database,
        Dictionary<string, object> artifact,
        string path
    )
    {
        return !GivesNoHash(artifact) || RecordedNames(database)[WithoutZip(path)].Count() == 1;
    }

    // A move can be queued with a hash that was only read from the file. The entry for its new name in the published index
    // says that Commit published these bytes, so it is marked as recovered unless this computer has a receipt for the file,
    // or a record at the new name gives its hash or that of the PDF in it, which the move was checked with. Decided at
    // Commit, so the same for a move that was tried again.
    private static bool IsProvenMove(ShareMoveItem item, Dictionary<string, object> database)
    {
        return SamePath(MapField(item.Entry, "publishedSha256"), item.Sha256)
            || ArtifactsAt(database, item.Destination)
                .Select(artifact => MapField(artifact, "sha256"))
                .Any(hash =>
                    IsSha256(hash)
                    && (
                        SamePath(hash, item.Sha256) || SamePath(hash, item.Expected) || SamePath(hash, item.UploadedPdf)
                    )
                );
    }
}
