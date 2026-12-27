using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The merge of two operators' records (PortableWorkspaceReconciliation.cs) and the SHA-256 of a Document. Commit adds the
// hash to a record that had none, which is no edit of the user: when both sides changed a user, a Document that gives no
// hash in the starting point is taken to have the added one there and on both sides, and the users are compared again. So
// the other side's edits, with its waiting moves, are kept, and so is the hash.
//
// The Document has to be the same one on all sides, or the hash of one file would go to the record of another:
// - its type, path and file name are the same, and no other Document of the user has them; or
// - it is the only Document of its type on all sides. One side, or both, then gave it another path: a rename,
//   an organize or an archive, which changes the path and the file name only.
// In both cases the page stored no file for it since: who stored it, when and how are the same.
//
// That does not show which file the hash is of. Commit gives a record with no hash the new local file that waits under its
// name when the system folder has none with that name, and it changes no other field (PortableRecordLocalFiles.cs); a
// Commit that is then refused has saved that in the local copy. So the record that gives no hash has to be shown to mean
// the file with the added one:
// - the shared one: the file at its path on the system folder has the hash;
// - the local one: it gives the same path as the shared one, or a move of the file with the hash to its path waits, or the
//   file at its path on the system folder has the hash.
//
// Nothing else is taken as equal. Two different added hashes, a hash that is changed or gone, and any other change on
// both sides are compared as they are, and the operator reconciles them.
internal sealed partial class PortableStorage
{
    // What the page writes when it stores a file for a Document.
    private static readonly string[] StoredDocumentFields = { "storedAt", "storedBy", "source" };

    // Gives the three versions of a record the hashes that one side added, in copies: the records themselves stay as
    // they were read, and the shared ones become the next starting point. isFileOf: IsMergedFile.
    private static void ShareAddedHashes(
        ref Dictionary<string, object> baseItem,
        ref Dictionary<string, object> localItem,
        ref Dictionary<string, object> sharedItem,
        Func<string, string, bool, bool> isFileOf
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
            Dictionary<string, object> local = sides[1][places[1]],
                shared = sides[2][places[2]];
            if (MapField(shared, "sha256") == null && !isFileOf(MapField(shared, "path"), hashes[0], false))
                continue;
            if (
                MapField(local, "sha256") == null
                && !SamePath(MapField(local, "path"), MapField(shared, "path"))
                && !isFileOf(MapField(local, "path"), hashes[0], true)
            )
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

    // True when the file that a record means by path has the hash: the one there on the system folder or, for a record of
    // the local copy, the one that a waiting move takes there. A new local file with that name is another one.
    // False also when the file on the system folder cannot be read now or is too large for a Document: it is not shown to
    // be the one with the hash, and the merge asks the operator about the record.
    private bool IsMergedFile(string systemId, string path, string sha256, bool local)
    {
        if (String.IsNullOrWhiteSpace(path))
            return false;
        path = path.Replace('\\', '/');
        if (local)
        {
            var records = ReadLocalEvidenceMap(systemId);
            if (HasNewLocalFile(systemId, records, path))
                return false;
            Dictionary<string, object> move = records.Values.FirstOrDefault(item =>
                HasPendingShareMove(item) && SamePath(MapField(item, "destination"), path)
            );
            if (move != null)
                return SamePath(MapField(move, "shareMoveSha256"), sha256)
                    || SamePath(MapField(move, "publishedSha256"), sha256);
        }
        try
        {
            string root = Root(systemId),
                file = RecordedPathUnder(root, path);
            return file != null && ShareFileExists(root, file) && SamePath(ShareHash(file), sha256);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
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
