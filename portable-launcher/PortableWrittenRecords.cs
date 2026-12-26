using System;
using System.Collections.Generic;
using System.Linq;

// The records that Commit's reference step compares a request with (PortableRecordReferences.cs): a request can be sent
// again after its Commit wrote the records and stopped, or its answer was lost. A record with no hash then becomes what
// that Commit wrote.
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

    // records: those with no hash that a file was found for. written: the records in the system folder when they changed
    // since the local copy's starting point, else the last committed ones. When each such record as it is there makes the
    // whole request equal to them, a Commit wrote this request already: it stopped, or its answer was lost. The records
    // then stay as that Commit wrote them, also when a file got another time since. Else nothing changes.
    // A record that has another path there counts only when the request gives an earlier name of the file that is at that
    // path now (IsEarlierName). Else the request is a new one that asks for its own path, such as a queued rename or
    // archive with no other change, or a rename that a Full Rescan run did at once.
    private void FollowWrittenRecords(
        string sharedRoot,
        RecordReference[] records,
        ShareMovePlan plan,
        Lazy<Dictionary<string, object>> written,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        if (records.Length == 0 || written.Value == null)
            return;
        Dictionary<string, Dictionary<string, object>> users = UsersById(written.Value);
        var before = new Dictionary<RecordReference, Dictionary<string, object>>();
        foreach (RecordReference record in records)
        {
            Dictionary<string, object> other = WrittenRecord(record, users);
            if (
                other == null
                || !IsEarlierName(sharedRoot, record, ReferencePath(other, record.Organization), plan)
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
    // name first. A name that a move of this Commit gives is never an earlier one, and neither is one that the file was
    // given back since (IsGoneFrom).
    private static bool IsEarlierName(string sharedRoot, RecordReference record, string written, ShareMovePlan plan)
    {
        return SamePath(written, record.Path)
            || (
                record.Found.Any(item => SamePath(item.Relative, written))
                && !plan.Moves.Any(move => SamePath(move.Destination, record.Path))
                && !IsGoneFrom(sharedRoot, written, record.Path)
            );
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
