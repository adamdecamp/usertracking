using System;
using System.Collections.Generic;
using System.Linq;

// The merge of two operators' records (PortableWorkspaceReconciliation.cs) and the SHA-256 of a Document. Commit adds the
// hash to a record that had none, which is no edit of the user: before the users are compared, a Document that gives no
// hash in the starting point is taken to have the added one there and on both sides. So the other side's edits, with its
// waiting moves, are kept, and so is the hash.
//
// The Document has to be the same one on all sides, or the hash of one file would go to the record of another:
// - its type, path and file name are the same, and no other Document of the user has them; or
// - it is the only Document of its type on all sides. One side, or both, then gave it another path: a rename,
//   an organize or an archive, which changes the path and the file name only.
// In both cases no file was stored for it since: who stored it, when and how are the same.
//
// Nothing else is taken as equal. Two different added hashes, a hash that is changed or gone, and any other change on
// both sides are compared as they are, and the operator reconciles them.
internal sealed partial class PortableStorage
{
    // What the page writes when it stores a file for a Document.
    private static readonly string[] StoredDocumentFields = { "storedAt", "storedBy", "source" };

    // Gives the three versions of a record the hashes that one side added, in copies: the records themselves stay as
    // they were read, and the shared ones become the next starting point.
    private static void ShareAddedHashes(
        ref Dictionary<string, object> baseItem,
        ref Dictionary<string, object> localItem,
        ref Dictionary<string, object> sharedItem
    )
    {
        Dictionary<string, object>[] items = { baseItem, localItem, sharedItem };
        if (items.Any(item => item == null || !item.ContainsKey("artifacts")))
            return;
        Dictionary<string, object>[][] sides = items
            .Select(item => ObjectArray(item["artifacts"]).Select(ObjectDictionary).ToArray())
            .ToArray();
        bool added = false;
        for (int index = 0; index < sides[0].Length; index++)
        {
            Dictionary<string, object> document = sides[0][index];
            if (MapField(document, "sha256") != null)
                continue;
            int[] places = SameDocument(sides, document);
            if (places == null)
                continue;
            string[] hashes = places
                .Select((place, side) => MapField(sides[side][place], "sha256"))
                .Where(hash => hash != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (hashes.Length != 1)
                continue;
            for (int side = 0; side < sides.Length; side++)
                sides[side][places[side]] = WithField(sides[side][places[side]], "sha256", hashes[0]);
            added = true;
        }
        if (!added)
            return;
        baseItem = WithField(baseItem, "artifacts", sides[0].Cast<object>().ToArray());
        localItem = WithField(localItem, "artifacts", sides[1].Cast<object>().ToArray());
        sharedItem = WithField(sharedItem, "artifacts", sides[2].Cast<object>().ToArray());
    }

    // Where each side has the Document of the starting point (the first side), or null when that is not certain.
    private static int[] SameDocument(Dictionary<string, object>[][] sides, Dictionary<string, object> document)
    {
        Func<string[], int[]> find = fields =>
        {
            int[][] found = sides
                .Select(side =>
                    Enumerable.Range(0, side.Length).Where(index => SameFields(side[index], document, fields)).ToArray()
                )
                .ToArray();
            return found.All(places => places.Length == 1) ? found.Select(places => places[0]).ToArray() : null;
        };
        int[] same = find(new[] { "kind", "path", "filename" }) ?? find(new[] { "kind" });
        if (same == null)
            return null;
        bool replaced = same.Where((place, side) => !SameFields(sides[side][place], document, StoredDocumentFields))
            .Any();
        return replaced ? null : same;
    }

    private static bool SameFields(Dictionary<string, object> left, Dictionary<string, object> right, string[] fields)
    {
        return fields.All(field =>
            String.Equals(MapField(left, field), MapField(right, field), StringComparison.Ordinal)
        );
    }

    private static Dictionary<string, object> WithField(Dictionary<string, object> record, string field, object value)
    {
        var copy = new Dictionary<string, object>(record);
        copy[field] = value;
        return copy;
    }
}
