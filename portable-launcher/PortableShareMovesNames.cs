using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// What a file move's Document is called after the move has left the ledger. A Commit request can be older than that: a
// background job always sends its saved request again, and the page keeps its records when a Commit fails after the
// local evidence map was written, or until a dismissed review reaches them. Such a request still names the planned
// archive name Commit replaced, an earlier name of a chained move, the intended name of a dismissed move, or the hash
// the file had before Commit uploaded the local copy. Published as it is, it would name another Document's file or none.
//
// Each change is kept in a protected file in the local copy, written before the local evidence map write that drops the
// ledger fields. PlanShareMoves applies it to this Document's own artifacts before the records hash is computed. Once a
// Commit has written its records, only the changes its own request still needed, and those of its own moves, are kept.
internal sealed partial class PortableStorage
{
    private const string ShareMoveNamesFilename = "workspace-move-names.json";

    private sealed class ShareMoveName
    {
        public string From;
        public string To;

        // The hashes that identify the Document (ShareMoveIdentity).
        public string[] Identity;

        // Set when Commit uploaded the local copy: the new recorded hash, and the hash of the PDF inside it, which a
        // record may keep (ApplyShareMoveReviews).
        public string Sha256;
        public string PdfSha256;

        // The request of this Commit still had the old name or hash.
        public bool Used;
    }

    private static string ShareMoveNamesPath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, ShareMoveNamesFilename);
    }

    // A damaged file is set aside and stops the Commit once, before the request is saved or published: without the
    // file, a request older than a move cannot be told apart. A file that is only locked is an error as usual.
    private List<ShareMoveName> ReadShareMoveNames(string workspaceRoot)
    {
        string path = ShareMoveNamesPath(workspaceRoot);
        if (!File.Exists(path))
            return new List<ShareMoveName>();
        try
        {
            Dictionary<string, object> stored = ObjectDictionary(
                json.DeserializeObject(ReadProtectedLocalJson(path, "workspace-move-names", JournalLimit))
            );
            if (Convert.ToInt32(stored["version"], CultureInfo.InvariantCulture) != 1)
                throw new InvalidDataException("The saved file move names are from another release.");
            return ObjectArray(stored["names"])
                .Select(ObjectDictionary)
                .Select(item => ParseShareMoveName(workspaceRoot, item))
                .ToList();
        }
        catch (IOException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception) { }
        File.Move(
            path,
            Path.Combine(
                Path.GetDirectoryName(path),
                "workspace-move-names.corrupt-"
                    + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                    + ".json"
            )
        );
        throw new InvalidDataException(
            "The names of files moved at an earlier Commit could not be read, and the file that holds them was set aside. Nothing was committed. Close and open the system again before the next Commit."
        );
    }

    private static ShareMoveName ParseShareMoveName(string workspaceRoot, Dictionary<string, object> item)
    {
        var name = new ShareMoveName
        {
            From = LedgerPath(workspaceRoot, MapField(item, "from")),
            To = LedgerPath(workspaceRoot, MapField(item, "to")),
            Identity = ObjectArray(item["identity"])
                .Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))
                .ToArray(),
            Sha256 = MapField(item, "sha256"),
            PdfSha256 = MapField(item, "pdfSha256"),
        };
        if (
            name.Identity.Length == 0
            || !name.Identity.Concat(new[] { name.Sha256, name.PdfSha256 }.Where(value => value != null)).All(IsSha256)
            || (SamePath(name.From, name.To) && name.Sha256 == null)
        )
            throw new InvalidDataException("The saved file move names are invalid.");
        return name;
    }

    private void WriteShareMoveNames(string workspaceRoot, List<ShareMoveName> names)
    {
        string path = ShareMoveNamesPath(workspaceRoot);
        if (names.Count == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        WriteProtectedLocalJson(
            path,
            "workspace-move-names",
            json.Serialize(
                new Dictionary<string, object>
                {
                    { "version", 1 },
                    {
                        "names",
                        names
                            .Select(name =>
                                (object)
                                    new Dictionary<string, object>
                                    {
                                        { "from", name.From },
                                        { "to", name.To },
                                        { "identity", name.Identity },
                                        { "sha256", name.Sha256 },
                                        { "pdfSha256", name.PdfSha256 },
                                    }
                            )
                            .ToArray()
                    },
                }
            )
        );
    }

    // Points this Document's own artifacts in an older request at what was committed (or kept). A name that is this
    // Document's by now is left alone: an entry or a waiting move has it, or the committed records give it. When those
    // cannot be read, the records follow only to a file that is on the system folder.
    private static void FollowShareMoveNames(
        ShareMovePlan plan,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        foreach (ShareMoveName name in plan.Names)
        {
            var identity = new HashSet<string>(name.Identity, StringComparer.OrdinalIgnoreCase);
            if (!SamePath(name.From, name.To))
            {
                if (
                    !NamesOwnFile(database, name.From, identity)
                    || IsNameClaimed(records, database, name.From, identity)
                    || (
                        plan.Committed == null
                            ? !ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, name.To))
                            : NamesOwnFile(plan.Committed, name.From, identity)
                    )
                )
                    continue;
                name.Used |= RetargetRecordPaths(database, name.From, name.To, renamed, identity);
            }
            if (name.Sha256 == null)
                continue;
            foreach (Dictionary<string, object> artifact in ArtifactsAt(database, name.To))
            {
                string hash = MapField(artifact, "sha256");
                if (
                    !OwnArtifact(artifact, identity)
                    || SamePath(hash, name.Sha256)
                    || (hash != null && SamePath(hash, name.PdfSha256))
                )
                    continue;
                artifact["sha256"] = name.Sha256;
                name.Used = true;
            }
        }
    }

    // True when an entry of this Document has the name by now, or a waiting move of it had the name. An entry of another
    // Document does not count: the hashes keep the two apart, unless a record at that name has none.
    private static bool IsNameClaimed(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        string path,
        HashSet<string> identity
    )
    {
        Dictionary<string, object>[] owners = records
            .Values.Where(entry =>
                SamePath(MapField(entry, "destination"), path)
                || (
                    HasPendingShareMove(entry)
                    && (SamePath(MapField(entry, "shareMoveReservedFrom"), path) || HasAlias(entry, path))
                )
            )
            .ToArray();
        return owners.Any(entry => ShareMoveIdentity(entry, null, null).Overlaps(identity))
            || (
                owners.Length > 0
                && ArtifactsAt(database, path).Any(artifact => String.IsNullOrEmpty(MapField(artifact, "sha256")))
            );
    }

    // A move left for review keeps its records at P. A request built before the review (a resumed Commit, a background
    // job's saved request) may still name the intended path; it goes back to P too, unless that name is the
    // Document's by now (IsNameClaimed).
    // Records already committed at the intended path stay there (another operator did the move; SettleCommittedMoves).
    // When the committed records cannot be read, they go back only to a P that is on the system folder.
    private static void KeepReviewedRecordsAtSource(
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        Dictionary<string, object> committed
    )
    {
        foreach (KeyValuePair<string, Dictionary<string, object>> pair in records.ToArray())
        {
            if (!pair.Value.ContainsKey("shareMoveReview"))
                continue;
            Dictionary<string, object> review = ObjectDictionary(pair.Value["shareMoveReview"]);
            string intended = MapField(review, "intended");
            HashSet<string> identity = ShareMoveIdentity(pair.Value, committed, pair.Key);
            if (
                ShareMoveActions.Contains(MapField(review, "action"), StringComparer.Ordinal)
                && !IsNameClaimed(records, database, intended, identity)
                && ArtifactsAt(database, intended).Any(artifact => OwnArtifact(artifact, identity))
                && (
                    committed == null
                        ? ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, pair.Key))
                        : !NamesOwnFile(committed, intended, identity)
                )
            )
                RetargetRecordPaths(database, intended, pair.Key, renamed, identity);
        }
    }

    // The records file is written and the ledger fields of this Commit's moves are about to go.
    private void RecordShareMoveNames(string workspaceRoot, ShareMovePlan plan, Dictionary<string, object> database)
    {
        List<ShareMoveName> names = plan.Names.Where(name => name.Used).ToList();
        foreach (ShareMoveItem item in plan.Moves)
            AddShareMoveNames(
                names,
                item.Entry,
                item.Source,
                item.Destination,
                ShareMoveIdentity(item.Entry, plan.Committed, item.Source, item.Sha256),
                item.Uploaded ? item.Sha256 : null,
                item.UploadedPdf,
                database
            );
        if (names.Count > 0 || plan.Names.Count > 0)
            WriteShareMoveNames(workspaceRoot, names);
        FailAfter("move-names-kept");
    }

    // uploaded: the new recorded hash when Commit uploaded the local copy, else null.
    private static void AddShareMoveNames(
        List<ShareMoveName> names,
        Dictionary<string, object> entry,
        string source,
        string destination,
        HashSet<string> identity,
        string uploaded,
        string uploadedPdf,
        Dictionary<string, object> database
    )
    {
        Func<ShareMoveName, bool> same = name => name.Identity.Any(identity.Contains);
        names.RemoveAll(name => SamePath(name.From, destination) && same(name));
        foreach (ShareMoveName name in names.Where(name => SamePath(name.To, source) && same(name)))
        {
            name.To = destination;
            name.Identity = name.Identity.Union(identity, StringComparer.OrdinalIgnoreCase).ToArray();
            name.Sha256 = uploaded ?? name.Sha256;
            name.PdfSha256 = uploaded == null ? name.PdfSha256 : uploadedPdf;
        }
        // No record names the file: there is nothing to point anywhere.
        if (!NamesOwnFile(database, destination, identity))
            return;
        foreach (
            string from in Aliases(entry)
                .Where(alias => !SamePath(alias, source))
                .Concat(new[] { MapField(entry, "shareMoveReservedFrom"), uploaded == null ? null : destination })
                .Where(name => name != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
        )
        {
            names.RemoveAll(name => SamePath(name.From, from) && same(name));
            names.Add(
                new ShareMoveName
                {
                    From = from,
                    To = destination,
                    Identity = identity.ToArray(),
                    Sha256 = uploaded,
                    PdfSha256 = uploaded == null ? null : uploadedPdf,
                }
            );
        }
    }

    // Keep Where It Is on a move: after a Commit that failed, the page may still name the intended path. Returns what
    // the page needs to point its records back (from, to and the Document's hashes); Commit does the same for a request
    // that still names it.
    private Dictionary<string, object> DismissShareMove(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string key,
        string intended
    )
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId),
            committedHash;
        Dictionary<string, object> committed;
        TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out committed, out committedHash);
        HashSet<string> identity = ShareMoveIdentity(entry, committed, key);
        List<ShareMoveName> names = ReadShareMoveNames(workspaceRoot);
        names.RemoveAll(name => SamePath(name.From, intended) && name.Identity.Any(identity.Contains));
        names.Add(
            new ShareMoveName
            {
                From = intended,
                To = key,
                Identity = identity.ToArray(),
            }
        );
        WriteShareMoveNames(workspaceRoot, names);
        var result = new Dictionary<string, object> { { "dismissed", true }, { "key", key } };
        // The same rule as at Commit, from the local copy alone.
        if (!records.ContainsKey(intended) && committed != null && !NamesOwnFile(committed, intended, identity))
        {
            result["from"] = intended;
            result["to"] = key;
            result["sha256"] = identity.ToArray();
        }
        return result;
    }
}
