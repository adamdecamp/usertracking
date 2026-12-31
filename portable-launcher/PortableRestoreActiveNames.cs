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

    // The earlier names that this Document's own records give, the last one first.
    private static string[] RecordedRestoredNames(
        Dictionary<string, object> entry,
        Dictionary<string, object> committed,
        Dictionary<string, object> database
    )
    {
        string[] names = RestoredNames(entry);
        if (names.Length == 0)
            return names;
        HashSet<string> identity = ShareMoveIdentity(entry, committed, MapField(entry, "shareSource"));
        return names.Where(name => NamesOwnFile(database, name, identity)).Reverse().ToArray();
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
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        Func<Dictionary<string, object>, bool> waits,
        ref HashSet<string> named
    )
    {
        string[] recorded = RecordedRestoredNames(item.Entry, plan.Committed, database);
        if (recorded.Length == 0)
            return true;
        HashSet<string> identity = ShareMoveIdentity(item.Entry, plan.Committed, item.Source);
        string to = item.Destination;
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
            RetargetRecordPaths(database, name, to, renamed, identity, RecordsHeldAt(records, null, name, true));
        named = RecordPaths(database);
        return true;
    }

    // The same for the settle step before a Full Rescan, for the waiting moves that it may change. Returns the lines.
    private static List<ShareMoveAuditLine> TakeBackLeftoverNames(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        HashSet<string> named,
        IEnumerable<Dictionary<string, object>> moves
    )
    {
        var lines = new List<ShareMoveAuditLine>();
        foreach (Dictionary<string, object> entry in moves)
        {
            string given = MapField(entry, "destination"),
                name = named.Contains(given) ? null : RecordedRestoredNames(entry, null, database).FirstOrDefault();
            if (name != null && TakeBackRestoredName(records, entry, name))
                lines.Add(
                    NewShareMoveAuditLine(
                        TakenBackKey(MapField(entry, "shareSource")),
                        "FILE MOVE CHANGED BEFORE FULL RESCAN: " + TakenBackLine(name, given)
                    )
                );
        }
        return lines;
    }
}
