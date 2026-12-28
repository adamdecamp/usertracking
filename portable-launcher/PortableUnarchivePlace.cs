using System;
using System.Collections.Generic;
using System.Linq;

// The place of the ZIP of an unarchived PDF once Commit has written its records file (PortableUnarchiveCommit.cs). The
// ZIP's own move can have given it another name since Unarchive, at this Commit or at one that stopped.
internal sealed partial class PortableStorage
{
    // Where the ZIP is once this Commit's records file is written: the entry that holds it now, found first by the
    // ZIP's own name (its key, its name, or the old name of a move of it) with the ZIP's or the PDF's SHA-256. When the
    // system folder still holds the ZIP's bytes at its name, that is its place: an entry that knows the name only as
    // another name (an alias, an archive name given up for _N, the name of a move left for review) belongs to another
    // file. Else such an entry with those hashes; else where a Commit that stopped had put the ZIP (KeptNameOfZip):
    // once the system was opened its move fields are gone, and it may have the bytes of the local copy, not those of
    // the ZIP that was unarchived; else an entry at the ZIP's own name; else, when the ZIP's move waited at Unarchive
    // and was cancelled, the entry back at its old name with those hashes; else the entry at the ZIP's name plus _N
    // with the ZIP's SHA-256; else the same name. another: the file there now is neither the ZIP nor holds its PDF. An
    // entry does not tell: it keeps the hashes of the ZIP that this computer stored when another file takes the name.
    //
    // names: the kept names of moved files, before this Commit drops the ones it no longer needs
    // (RecordShareMoveNames).
    private static string FinalUnarchiveZip(
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        List<ShareMoveName> names,
        UnarchivedPdf item,
        out bool another
    )
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The hash of the file on the system folder, read once, or null when none is there.
        Func<string, string> hashAt = relative =>
        {
            string hash;
            if (!hashes.TryGetValue(relative, out hash))
            {
                string path = SafeRelativePath(sharedRoot, relative);
                hashes[relative] = hash = ShareFileExists(sharedRoot, path) ? ShareHash(path) : null;
            }
            return hash;
        };
        string zip = PlaceOfUnarchivedZip(sharedRoot, workspaceRoot, records, names, item, hashAt),
            holds = hashAt(zip);
        another =
            holds != null
            && !SamePath(holds, item.ZipSha256)
            && !MatchesExpected(SafeRelativePath(sharedRoot, zip), holds, item.Sha256);
        return zip;
    }

    // The place itself. hashAt: the hash of the file at a path on the system folder, or null.
    private static string PlaceOfUnarchivedZip(
        string sharedRoot,
        string workspaceRoot,
        Dictionary<string, Dictionary<string, object>> records,
        List<ShareMoveName> names,
        UnarchivedPdf item,
        Func<string, string> hashAt
    )
    {
        Func<Dictionary<string, object>, bool, bool> sameHash = (entry, pdf) =>
            new[] { "sha256", "publishedSha256", "pdfSha256", "shareMoveSha256" }
                .Select(field => MapField(entry, field))
                .Any(hash => hash != null && (SamePath(hash, item.ZipSha256) || pdf && SamePath(hash, item.Sha256)));
        Func<KeyValuePair<string, Dictionary<string, object>>, bool> own = pair =>
            SamePath(pair.Key, item.Zip)
            || SamePath(MapField(pair.Value, "destination"), item.Zip)
            || SamePath(MapField(pair.Value, "shareSource"), item.Zip);
        Func<Dictionary<string, object>, bool> named = entry =>
        {
            Dictionary<string, object> review = entry.ContainsKey("shareMoveReview")
                ? ObjectDictionary(entry["shareMoveReview"])
                : new Dictionary<string, object>();
            return HasAlias(entry, item.Zip)
                || SamePath(MapField(entry, "shareMoveReservedFrom"), item.Zip)
                || SamePath(MapField(review, "intended"), item.Zip)
                || SamePath(MapField(review, "reservedFrom"), item.Zip);
        };
        Func<Dictionary<string, object>, bool> zip = entry =>
            (MapField(entry, "destination") ?? "").EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        Dictionary<string, object> found = records
            .FirstOrDefault(pair => zip(pair.Value) && own(pair) && sameHash(pair.Value, true))
            .Value;
        if (found != null)
            return MapField(found, "destination");
        if (SamePath(hashAt(item.Zip), item.ZipSha256))
            return item.Zip;
        found = records.Values.FirstOrDefault(entry => zip(entry) && named(entry) && sameHash(entry, true));
        string kept = found == null ? KeptNameOfZip(records, names, item) : null;
        if (kept != null)
            return kept;
        found =
            found
            ?? records.FirstOrDefault(pair => zip(pair.Value) && own(pair)).Value
            ?? (
                item.From == null
                    ? null
                    : records.Values.FirstOrDefault(entry =>
                        zip(entry) && SamePath(MapField(entry, "destination"), item.From) && sameHash(entry, true)
                    )
            )
            ?? records.Values.FirstOrDefault(entry =>
                sameHash(entry, false) && IsGivenUpName(sharedRoot, workspaceRoot, item.Zip, entry)
            );
        return found == null ? item.Zip : MapField(found, "destination");
    }

    // The name that a moved file has now, for one that was to get the ZIP's name, by the ZIP's or the PDF's SHA-256:
    // the name kept for it, or the one that a move of this Commit takes it to from there. Null when none is kept.
    private static string KeptNameOfZip(
        Dictionary<string, Dictionary<string, object>> records,
        List<ShareMoveName> names,
        UnarchivedPdf item
    )
    {
        string kept = names.Where(name => IsKeptNameOfZip(name, item)).Select(name => name.To).FirstOrDefault();
        if (kept == null)
            return null;
        Dictionary<string, object> moving = records.Values.FirstOrDefault(entry =>
            HasPendingShareMove(entry) && SamePath(MapField(entry, "shareSource"), kept)
        );
        return moving == null ? kept : MapField(moving, "destination");
    }

    private static bool IsKeptNameOfZip(ShareMoveName name, UnarchivedPdf item)
    {
        return SamePath(name.From, item.Zip)
            && !SamePath(name.To, item.Zip)
            && name.To.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            && name.Identity.Any(hash => SamePath(hash, item.ZipSha256) || SamePath(hash, item.Sha256));
    }

    // True when candidate is name with _N before its extension, in the same folder (ReserveArchiveName's free name).
    private static bool IsGivenUpName(string name, string candidate)
    {
        string extension = name.EndsWith(".pdf.zip", StringComparison.OrdinalIgnoreCase) ? ".pdf.zip" : ".zip",
            stem = name.Substring(0, name.Length - extension.Length) + "_";
        return candidate != null
            && candidate.Length > stem.Length + extension.Length
            && candidate.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
            && candidate.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && candidate.Substring(stem.Length, candidate.Length - stem.Length - extension.Length).All(char.IsDigit);
    }
}
