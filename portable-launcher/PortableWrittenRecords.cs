using System;
using System.Collections.Generic;
using System.Linq;

// The records that Commit's reference step compares a request with (PortableRecordReferences.cs): a request can be sent
// again after its Commit wrote the records and stopped, or its answer was lost. A record with no hash then becomes what
// that Commit wrote.
// The last committed records also tell whose file is gone when a waiting one was deleted (NamesAnotherFile), and the
// records of a user which rows of the CSV get a new filename (KeepsFilename).
internal sealed partial class PortableStorage
{
    private Lazy<Dictionary<string, object>> LastCommittedRecords(string workspaceRoot)
    {
        return new Lazy<Dictionary<string, object>>(() =>
        {
            string committedHash;
            Dictionary<string, object> committed;
            return TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out committed, out committedHash)
                ? committed
                : null;
        });
    }

    // records: those with no hash. Only those that a file was found for count, or whose file got a free name (freeNamed:
    // CommittedFreeNamedZips). written: the records in the system folder when they changed since the local copy's starting
    // point, else the last committed ones. When each such record as it is there makes the whole request equal to them, a
    // Commit wrote this request already: it stopped, or its answer was lost. The records then stay as that Commit wrote
    // them, also when a file got another time since. Else nothing changes.
    // A record that has another path there counts only when the request gives an earlier name of the file that is at that
    // path now (IsEarlierName). Else the request is a new one that asks for its own path, such as a queued rename or
    // archive with no other change, or a rename that was done at once (PortableShareMovesRun.cs).
    private void FollowWrittenRecords(
        string systemId,
        IEnumerable<RecordReference> withoutHash,
        Dictionary<string, object>[] freeNamed,
        ShareMovePlan plan,
        Lazy<Dictionary<string, object>> written,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        RecordReference[] records = withoutHash.Where(record => record.Found != null || freeNamed.Length > 0).ToArray();
        if (records.Length == 0 || written.Value == null)
            return;
        Dictionary<string, Dictionary<string, object>> users = UsersById(written.Value);
        var before = new Dictionary<RecordReference, Dictionary<string, object>>();
        foreach (RecordReference record in records)
        {
            Dictionary<string, object> other = WrittenRecord(record, users);
            if (
                other == null
                || !IsEarlierName(systemId, record, ReferencePath(other, record.Organization), freeNamed, plan)
                || new[] { "path", "filename", "sha256" }.All(field =>
                    MapField(other, field) == MapField(record.Artifact, field)
                )
            )
                continue;
            before.Add(record, new Dictionary<string, object>(record.Artifact));
            foreach (string field in new[] { "filename", "path", "sha256" })
                if (MapField(other, field) == null)
                    record.Artifact.Remove(field);
                else
                    record.Artifact[field] = other[field];
        }
        if (before.Count == 0)
            return;
        bool same = StateHash(database) == StateHash(written.Value);
        foreach (KeyValuePair<RecordReference, Dictionary<string, object>> pair in before)
        {
            Dictionary<string, object> artifact = pair.Key.Artifact;
            string filename = MapField(artifact, "filename");
            if (!same)
            {
                artifact.Clear();
                foreach (KeyValuePair<string, object> field in pair.Value)
                    artifact.Add(field.Key, field.Value);
            }
            else if (!String.Equals(pair.Key.Filename, filename, StringComparison.Ordinal))
                renamed[pair.Key.Filename] = filename;
        }
    }

    // True when written is the record's own path, or this computer has a receipt there for a file that had the record's
    // name first, or that got a free name instead of the record's (IsFreeNameOf): that receipt does not give the first
    // name. A name that a move of this Commit gives is never an earlier one, and neither is one that the file was
    // given back since (IsGoneFrom).
    private bool IsEarlierName(
        string systemId,
        RecordReference record,
        string written,
        Dictionary<string, object>[] freeNamed,
        ShareMovePlan plan
    )
    {
        if (record.Found != null && SamePath(written, record.Path))
            return true;
        string organization = ValidOrganizationName(record.Organization);
        return (
                (record.Found != null && record.Found.Any(item => SamePath(item.Relative, written)))
                || freeNamed.Any(item =>
                    SamePath(MapField(item, "destination"), written)
                    && IsFreeNameOf(
                        systemId,
                        item,
                        CommitZipPlace(
                            record.Artifact,
                            organization,
                            ZipPathOf(CommitEvidencePath(record.Artifact, organization))
                        )
                    )
                )
            )
            && !plan.Moves.Any(move => SamePath(move.Destination, record.Path))
            && !IsGoneFrom(Root(systemId), written, record.Path);
    }

    // For a record at the path of a waiting file whose local file is gone (missing: its entry). True when the record names
    // another file: it gives another hash, and it was committed as it is, or the system folder has the recorded file at
    // path. A hash alone does not tell: a record can give that of the PDF in a waiting ZIP, and the entry has only the
    // hash of the ZIP. A record with no hash names another file when the system folder has one at path, or one with the
    // other form of the name (P.pdf and P.pdf.zip) and the last committed records have the record there already.
    private static bool NamesAnotherFile(
        string sharedRoot,
        Dictionary<string, object> artifact,
        string path,
        Dictionary<string, object> missing,
        Lazy<Dictionary<string, object>> committed,
        PublicationHashCache hashCache
    )
    {
        string expected = MapField(artifact, "sha256");
        if (!IsSha256(expected))
            return HasFileAt(sharedRoot, path)
                || (
                    NamesWithZip(WithoutZip(path)).Any(name => HasFileAt(sharedRoot, name))
                    && committed.Value != null
                    && ArtifactsAt(committed.Value, path).Any(GivesNoHash)
                );
        if (SamePath(expected, MapField(missing, "sha256")))
            return false;
        if (
            committed.Value != null
            && ArtifactsAt(committed.Value, path).Any(record => SamePath(MapField(record, "sha256"), expected))
        )
            return true;
        return HoldsRecordedFile(sharedRoot, artifact, path, hashCache);
    }

    // True when the system folder has the file at path that the record gives the hash of.
    private static bool HoldsRecordedFile(
        string sharedRoot,
        Dictionary<string, object> artifact,
        string path,
        PublicationHashCache hashCache
    )
    {
        string file = RecordedPathUnder(sharedRoot, path);
        return file != null
            && ShareFileExists(sharedRoot, file)
            && MatchesExpected(file, hashCache.Container(file), MapField(artifact, "sha256"));
    }

    // As HoldsRecordedFile, also for a record at the new name of a move that waits: the file is at the old name until
    // Commit.
    private static bool HoldsFileOfRecord(
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> artifact,
        string path,
        PublicationHashCache hashCache
    )
    {
        Dictionary<string, object> entry;
        string source = records.TryGetValue(path, out entry) ? MapField(entry, "shareSource") : null;
        return HoldsRecordedFile(sharedRoot, artifact, path, hashCache)
            || (!String.IsNullOrEmpty(source) && HoldsRecordedFile(sharedRoot, artifact, source, hashCache));
    }

    // The records that database has at from for the users who have the Document at to in the last committed records.
    private static IEnumerable<Dictionary<string, object>> RecordsOfUsersAt(
        Dictionary<string, object> committed,
        string to,
        Dictionary<string, object> database,
        string from,
        HashSet<string> identity
    )
    {
        if (committed == null)
            return new Dictionary<string, object>[0];
        Func<Dictionary<string, object>, Dictionary<string, object>> alone = user => new Dictionary<string, object>
        {
            { "users", new object[] { user } },
        };
        var owners = new HashSet<string>(
            UsersById(committed).Where(user => NamesOwnFile(alone(user.Value), to, identity)).Select(user => user.Key)
        );
        return UsersById(database)
            .Where(user => owners.Contains(user.Key))
            .SelectMany(user => ArtifactsAt(alone(user.Value), from));
    }

    // True when source, a local ZIP that a record with another hash (expected) names, is that record's Document still:
    // the records in the system folder give the hash for a file that is there with it, another ZIP of the same PDF.
    // Commit then kept the ZIP that was there, and stopped before the local one left the local copy; the record
    // followed that one to another name since. written: the records of a Commit that stopped, else the last committed
    // ones are read.
    private bool IsCommittedAsAnotherZip(
        string systemId,
        string expected,
        string source,
        Lazy<Dictionary<string, object>> written,
        PublicationHashCache hashCache
    )
    {
        Dictionary<string, object> records =
            IsPdfPath(source) || !IsSha256(expected)
                ? null
                : written.Value ?? LastCommittedRecords(LocalWorkspaceRoot(systemId)).Value;
        return records != null
            && ObjectArray(records["users"])
                .SelectMany(user => ObjectArray(ObjectDictionary(user)["artifacts"]))
                .Select(ObjectDictionary)
                .Where(artifact => SamePath(MapField(artifact, "sha256"), expected))
                .Select(artifact => RecordedPathUnder(Root(systemId), MapField(artifact, "path") ?? ""))
                .Any(path =>
                    path != null
                    && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && ShareFileExists(Root(systemId), path)
                    && SamePath(hashCache.Container(path), expected)
                    && LocalPublicationCandidateMatches(source, hashCache.Pdf(path))
                );
    }

    // True when the user with this e-mail address has a record that still has the name, and none with the new one: the
    // file that got the new name is another user's.
    private static bool KeepsFilename(
        Dictionary<string, object> database,
        string email,
        string filename,
        string replacement
    )
    {
        if (email.Length == 0)
            return false;
        string[] names = ObjectArray(database["users"])
            .Select(ObjectDictionary)
            .Where(user => SamePath((MapField(user, "email") ?? "").Trim(), email))
            .SelectMany(user => ObjectArray(user["artifacts"]).Select(ObjectDictionary))
            .Select(artifact => MapField(artifact, "filename"))
            .ToArray();
        return names.Contains(filename, StringComparer.OrdinalIgnoreCase)
            && !names.Contains(replacement, StringComparer.OrdinalIgnoreCase);
    }

    // The record of the same user and kind, at the same place among them, in the written records, else null.
    private static Dictionary<string, object> WrittenRecord(
        RecordReference record,
        Dictionary<string, Dictionary<string, object>> users
    )
    {
        Dictionary<string, object> user;
        return !users.TryGetValue(record.UserId, out user)
            ? null
            : ObjectArray(user["artifacts"])
                .Select(ObjectDictionary)
                .Where(artifact => MapField(artifact, "kind") == MapField(record.Artifact, "kind"))
                .ElementAtOrDefault(record.Position);
    }

    private static Dictionary<string, Dictionary<string, object>> UsersById(Dictionary<string, object> database)
    {
        return ObjectArray(database["users"]).Select(ObjectDictionary).ToDictionary(user => MapField(user, "id"));
    }
}
