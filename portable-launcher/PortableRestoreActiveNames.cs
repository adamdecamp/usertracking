using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// The names of a file that Archive recovery brings back (PortableRestoreActiveQueue.cs), when its waiting move gets
// another one: the scan normalizes the filename, or Apply gives the file the name of its user. The records may never
// get that name. The operator can leave it unticked, and a matched document can be left out of the records. A move that
// started at the place Q that recovery gave would then be cancelled with the file still at Q. This one starts in the
// Archive, and a cancel would leave the records with a path that has no file. So the entry keeps the names the move had
// before (shareMoveRestoredNames, map version 5), and the records decide:
// - they name the last name: the move is made to it, and a record of this Document at an earlier name follows;
// - they name an earlier name, not the last one: the move waits while its hold is live. After that it goes to the
//   earlier name (TakeBackRestoredName), with one line, and is a plain restore again. Commit does so, and the settle step
//   before a Full Rescan;
// - they name none of them: as any other move of its kind (RuleOfRecords).
// Another file can have an earlier name by now. A record that gives a hash is told apart by it, and one with none is that
// file's when the Document has a record of its own (HasOwnRecord).
internal sealed partial class PortableStorage
{
    private const string ShareMoveRestoredField = "shareMoveRestoredNames";

    private static string[] RestoredNames(Dictionary<string, object> entry)
    {
        return entry.ContainsKey(ShareMoveRestoredField)
            ? ObjectArray(entry[ShareMoveRestoredField])
                .Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))
                .ToArray()
            : new string[0];
    }

    // Before the waiting move of entry gets another action and the new name destination. Names in the order it had them.
    private static void KeepRestoredName(Dictionary<string, object> entry, string destination)
    {
        if (MapField(entry, "shareMoveAction") != "restore" && !entry.ContainsKey(ShareMoveRestoredField))
            return;
        entry[ShareMoveRestoredField] = RestoredNames(entry)
            .Concat(new[] { MapField(entry, "destination") })
            .Where(name => !SamePath(name, destination))
            .Cast<object>()
            .ToArray();
    }

    private static void ValidateRestoredNames(string root, Dictionary<string, object> item)
    {
        if (!item.ContainsKey(ShareMoveRestoredField))
            return;
        object[] names = ObjectArray(item[ShareMoveRestoredField]);
        if (names.Length == 0 || names.Any(name => !(name is string)))
            throw InvalidShareMove("file move");
        item[ShareMoveRestoredField] = names.Select(name => (object)LedgerPath(root, (string)name)).ToArray();
    }

    // The earlier names that this Document's own records give, the last one first. another: true when a record with no hash
    // at that name is of another file, if the Document has a record of its own.
    private static string[] RecordedRestoredNames(
        Dictionary<string, object> entry,
        HashSet<string> identity,
        Dictionary<string, object> database,
        Func<string, bool> another
    )
    {
        return RestoredNames(entry)
            .Where(name =>
                ArtifactsAt(database, name)
                    .Any(artifact => OwnArtifact(artifact, identity) && !(GivesNoHash(artifact) && another(name)))
            )
            .Reverse()
            .ToArray();
    }

    // True when a record gives one of the Document's hashes, or names the old or the last name of its move.
    private static bool HasOwnRecord(
        Dictionary<string, object> entry,
        HashSet<string> identity,
        Dictionary<string, object> database
    )
    {
        return ObjectArray(database["users"])
                .SelectMany(user => ObjectArray(ObjectDictionary(user)["artifacts"]))
                .Any(artifact => identity.Contains(MapField(ObjectDictionary(artifact), "sha256") ?? ""))
            || NamesOwnFile(database, MapField(entry, "shareSource"), identity)
            || NamesOwnFile(database, MapField(entry, "destination"), identity);
    }

    // False, with nothing changed, when another file of this computer has the name by now.
    private static bool TakeBackRestoredName(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string name
    )
    {
        if (records.ContainsKey(name) || IsLedgerOccupied(records, name))
            return false;
        records.Remove(MapField(entry, "destination"));
        // Nothing stands behind the names that the move gave up (ConfirmMove). It keeps those from before name: a second
        // record can give one, which Commit then points at name.
        string[] given = RestoredNames(entry),
            before = given.TakeWhile(item => !SamePath(item, name)).ToArray();
        SetAliases(entry, Aliases(entry).Except(given, StringComparer.OrdinalIgnoreCase).Concat(before));
        if (before.Length == 0)
            entry.Remove(ShareMoveRestoredField);
        else
            entry[ShareMoveRestoredField] = before.Cast<object>().ToArray();
        foreach (string field in new[] { ShareMoveUnrecordedField, "shareMoveReservedFrom", "shareMoveBucket" })
            entry.Remove(field);
        entry["shareMoveAction"] = "restore";
        entry["destination"] = name;
        records[name] = entry;
        return true;
    }

    // The line has a key of its own: the move is not over, and its outcome replaces only a line with the key "move:".
    private static string TakenBackKey(string source)
    {
        return "name:" + source;
    }

    private static string TakenBackLine(string name, string given)
    {
        return "the file from the Archive goes to " + name + ", as its record says, not to " + given;
    }

    // Commit, before it asks what the records name (IsMoveOfRecords). False when the move is not part of this Commit. For
    // a review item.Reason is set, and the record is back at P.
    private static bool SettleRestoredNames(
        ShareMovePlan plan,
        ShareMoveItem item,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        Func<Dictionary<string, object>, bool> waits,
        ref HashSet<string> named
    )
    {
        if (!item.Entry.ContainsKey(ShareMoveRestoredField))
            return true;
        HashSet<string> identity = ShareMoveIdentity(item.Entry, plan.Committed, item.Source);
        string to = item.Destination;
        bool own = HasOwnRecord(item.Entry, identity, database);
        // A Commit that is sent again decides as the records it wrote.
        Func<string, bool> another = name =>
            own
            && (
                plan.Published != null
                    ? ArtifactsAt(WrittenRecords(plan), name).Any(GivesNoHash)
                    : records.ContainsKey(name) || HoldsAnotherFile(sharedRoot, name, item.Destination, identity)
            );
        string[] recorded = RecordedRestoredNames(item.Entry, identity, database, another);
        if (recorded.Length == 0)
            return true;
        if (!named.Contains(item.Destination))
        {
            if (waits(item.Entry))
            {
                plan.Left.Add(item.Entry);
                return false;
            }
            if (TakeBackRestoredName(records, item.Entry, recorded[0]))
            {
                plan.MapChanged = true;
                plan.Audit(
                    TakenBackKey(item.Source),
                    "COMMIT FILE MOVE CHANGED: " + TakenBackLine(recorded[0], item.Destination)
                );
                item.Action = "restore";
                item.Destination = to = recorded[0];
            }
            else
            {
                item.Reason = "another file has the name " + recorded[0] + " that the record gives";
                to = item.Source;
            }
        }
        foreach (string name in recorded.Where(name => !SamePath(name, to)))
        {
            Func<Dictionary<string, object>, bool> held = RecordsHeldAt(records, null, name, true);
            RetargetRecordPaths(
                database,
                name,
                to,
                renamed,
                identity,
                artifact => held(artifact) || (GivesNoHash(artifact) && another(name))
            );
        }
        named = RecordPaths(database);
        return true;
    }

    // The same for the settle step before a Full Rescan, for the waiting moves that it may change. Returns the lines. The
    // system folder is not read: a record with no hash is taken for another file's when the Document has one of its own.
    // One whose earlier name another file of this computer has is taken out of moves: the next Commit leaves it for review
    // and points the record back at the archived file. Cancelled here, the record would open that other file.
    private static List<ShareMoveAuditLine> TakeBackLeftoverNames(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        HashSet<string> named,
        List<Dictionary<string, object>> moves
    )
    {
        var lines = new List<ShareMoveAuditLine>();
        foreach (Dictionary<string, object> entry in moves.ToArray())
        {
            string given = MapField(entry, "destination");
            if (named.Contains(given))
                continue;
            HashSet<string> identity = ShareMoveIdentity(entry, null, null);
            bool own = HasOwnRecord(entry, identity, database);
            string name = RecordedRestoredNames(entry, identity, database, item => own).FirstOrDefault();
            if (name == null)
                continue;
            if (!TakeBackRestoredName(records, entry, name))
                moves.Remove(entry);
            else
                lines.Add(
                    NewShareMoveAuditLine(
                        TakenBackKey(MapField(entry, "shareSource")),
                        "FILE MOVE CHANGED BEFORE FULL RESCAN: " + TakenBackLine(name, given)
                    )
                );
        }
        return lines;
    }

    // The records that this Commit starts from: those in the system folder when they changed since the starting point,
    // usually because this same Commit wrote them before it stopped, else the last committed ones.
    private static Dictionary<string, object> WrittenRecords(ShareMovePlan plan)
    {
        return (plan.Published == null ? null : plan.Published.Value) ?? plan.Committed;
    }

    private static bool GivesOwnHash(Dictionary<string, object> database, string path, HashSet<string> identity)
    {
        return ArtifactsAt(database, path).Any(artifact => identity.Contains(MapField(artifact, "sha256") ?? ""));
    }

    // For a kept name (FollowShareMoveNames): the last committed records have the Document at path, and so do the records
    // that this same Commit wrote before it stopped, if it did. A record with no hash in those can be another file's.
    private static bool StillNamedInRecords(ShareMovePlan plan, string path, HashSet<string> identity)
    {
        return NamesOwnFile(plan.Committed, path, identity)
            && (plan.Published == null || GivesOwnHash(WrittenRecords(plan), path, identity));
    }

    // When the system is opened with changes in the local copy and other records in the system folder, before the two are
    // merged. A Commit of this computer that stopped had pointed the records at an earlier name of a file at its last name
    // and written them; the page then saved its records again, with the earlier name. They follow here as they did in that
    // Commit. Else both sides would have changed the same user, and the system would not open. The map has the names of
    // a restore that waits, and the kept names (PortableShareMovesNames.cs) those of a finished move. Only for a last name
    // that the records in the system folder have since the starting point, and only for records with the Document's hash.
    private void FollowNamesOfStoppedCommit(
        string systemId,
        Dictionary<string, object> before,
        Dictionary<string, object> local,
        Dictionary<string, object> shared
    )
    {
        if (RecordPaths(local).IsSubsetOf(RecordPaths(shared)))
            return;
        var records = ReadLocalEvidenceMap(systemId);
        List<ShareMoveName> names = records
            .Values.Where(HasPendingShareMove)
            .SelectMany(entry =>
                RestoredNames(entry)
                    .Select(name => new ShareMoveName
                    {
                        From = name,
                        To = MapField(entry, "destination"),
                        Identity = ShareMoveIdentity(entry, null, null).ToArray(),
                    })
            )
            .ToList();
        try
        {
            names.AddRange(ReadShareMoveNames(LocalWorkspaceRoot(systemId)).Where(name => !name.Moved));
        }
        // Names that cannot be read stop the next Commit, not the opening of the system.
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
        foreach (ShareMoveName name in names)
        {
            var identity = new HashSet<string>(name.Identity, StringComparer.OrdinalIgnoreCase);
            if (
                !NamesOwnFile(before, name.To, identity)
                && NamesOwnFile(shared, name.To, identity)
                && !GivesOwnHash(shared, name.From, identity)
                && !records.ContainsKey(name.From)
                && !IsLedgerOccupied(records, name.From)
                && !records.Values.Any(entry => SamePath(MapField(entry, "shareSource"), name.To))
            )
                RetargetRecordPaths(local, name.From, name.To, new Dictionary<string, string>(), identity, GivesNoHash);
        }
    }
}
