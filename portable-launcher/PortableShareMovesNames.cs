using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// What a file move's Document is called after the move has left the ledger. A Commit request can be older than that: a
// background job always sends its saved request again, and the page keeps its records when a Commit fails after the
// local evidence map was written, or until a dismissed review reaches them. Such a request still names the planned
// archive name Commit replaced, an earlier name of a chained move, the intended name of a dismissed move, the old name
// of a file that no record named when it was moved and that got a record there since, or the hash the file had
// before Commit uploaded the local copy. Published as it is, it would name another Document's file or none.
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

        // No record named the file when Commit moved it to To, and From is its old name, or a name that the move of
        // a file with no local copy had before it was chained to To, where Commit never put the file. A record
        // made at From since follows the file, unless a file that is not the old copy is at From by now
        // (RecordsOfFileBackAt). At every other name a file may be a copy that a stopped Commit left, the old copy
        // of a file the records named, or the file under a name the local copy had for it: it keeps a record only
        // while no file is at To (MovedToName).
        public bool Moved;

        // The operator answered the review of the old copy at From with Keep Where It Is (KeepOldCopy): the local
        // evidence map no longer tracks that file, and it is the old copy still.
        public bool OldCopyKept;
    }

    private static string ShareMoveNamesPath(string workspaceRoot)
    {
        return LocalWorkspaceSystemPath(workspaceRoot, ShareMoveNamesFilename);
    }

    private const string ShareMoveNamesStopFilename = "workspace-move-names.stopped";

    // A damaged file is set aside and a stop file takes its place: every Commit stops before its request is saved or
    // published until the system is opened again (ClearShareMoveNamesStop), because without the names a request older
    // than a move cannot be told apart. A background job ends as needs-reconciliation instead of trying again. A file
    // that is only locked is an error as usual.
    private List<ShareMoveName> ReadShareMoveNames(string workspaceRoot)
    {
        string path = ShareMoveNamesPath(workspaceRoot),
            stop = LocalWorkspaceSystemPath(workspaceRoot, ShareMoveNamesStopFilename);
        if (File.Exists(stop))
            throw ShareMoveNamesStopped();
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
        File.WriteAllText(
            stop,
            "The saved file move names were damaged. Open the system again before the next Commit."
        );
        File.Move(
            path,
            Path.Combine(
                Path.GetDirectoryName(path),
                "workspace-move-names.corrupt-"
                    + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                    + ".json"
            )
        );
        throw ShareMoveNamesStopped();
    }

    // Marked as a changed records file, so a background job ends as needs-reconciliation (CommitJobFailure).
    private static InvalidDataException ShareMoveNamesStopped()
    {
        return PublicationBaseMoved(
            "The names of files moved at an earlier Commit could not be read, and the file that holds them was set aside. Commit stays stopped until the system is opened again, because an earlier Commit may already have written records to the system folder. Close and open the system again, then Commit."
        );
    }

    // When the system is opened (VerifyLatest), once its records are verified and before they are written to the local
    // copy and given to the page: from then on a request is built from them, so Commit may run again.
    private static void ClearShareMoveNamesStop(string workspaceRoot)
    {
        string stop = LocalWorkspaceSystemPath(workspaceRoot, ShareMoveNamesStopFilename);
        if (File.Exists(stop))
            File.Delete(stop);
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
            Moved = MapFlag(item, "moved"),
            OldCopyKept = MapFlag(item, "oldCopyKept"),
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
                                        { "moved", name.Moved },
                                        { "oldCopyKept", name.OldCopyKept },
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
    // cannot be read, the records follow only to a file that is on the system folder. A record whose file was moved to
    // that name outside Commit is left alone as well (MovedToName), and so is one of a file put at the old name of a
    // file that no record named when it was moved (RecordsOfFileBackAt).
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
                    || MovedToName(sharedRoot, name.From, name.To, identity)
                )
                    continue;
                bool tracked = name.OldCopyKept || TracksOldCopy(records, name.From);
                name.Used |= RetargetRecordPaths(
                    database,
                    name.From,
                    name.To,
                    renamed,
                    identity,
                    name.Moved ? RecordsOfFileBackAt(sharedRoot, database, name.From, name.To, identity, tracked) : null
                );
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
    // job's saved request) may still name the intended path, or the planned archive name Commit gave up for it
    // (reservedFrom); those go back to P too, unless that name is the Document's by now (IsNameClaimed) or its file was
    // moved there outside Commit (MovedToName).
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
            HashSet<string> identity = ShareMoveIdentity(pair.Value, committed, pair.Key);
            if (!ShareMoveActions.Contains(MapField(review, "action"), StringComparer.Ordinal))
                continue;
            foreach (string intended in ReviewedNames(review))
                if (
                    !IsNameClaimed(records, database, intended, identity)
                    && NamesOwnFile(database, intended, identity)
                    && (
                        committed == null
                            ? ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, pair.Key))
                            : !NamesOwnFile(committed, intended, identity)
                    )
                    && !MovedToName(sharedRoot, intended, pair.Key, identity)
                )
                    RetargetRecordPaths(database, intended, pair.Key, renamed, identity);
        }
    }

    // The names a request may give a move left for review: the intended name, then the planned one it replaced.
    private static string[] ReviewedNames(Dictionary<string, object> review)
    {
        return new[] { MapField(review, "intended"), MapField(review, "reservedFrom") }
            .Where(name => name != null)
            .ToArray();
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
                database,
                item.Followed || AppliesWithoutRecord(item.Entry) ? item.Source : null
            );
        if (names.Count > 0 || plan.Names.Count > 0)
            WriteShareMoveNames(workspaceRoot, names);
        FailAfter("move-names-kept");
    }

    // uploaded: the new recorded hash when Commit uploaded the local copy, else null. followed: the old name, when a
    // record of this Document may still name it, else null. This Commit pointed one there at the new name (a move a
    // stopped Commit had done) and the same request sent again still names it; or no record named the file when it
    // was moved (AppliesWithoutRecord), and one made at its old name since, in the working records or in a request
    // that is sent again, belongs at the new name. It is kept also when no record names the file now, and only this
    // second kind is marked (ShareMoveName.Moved), together with the names such a move had before it was chained.
    // Those are told from the other names of the entry only when it has no local copy: its only other names are
    // the old name and the names of its chain.
    private static void AddShareMoveNames(
        List<ShareMoveName> names,
        Dictionary<string, object> entry,
        string source,
        string destination,
        HashSet<string> identity,
        string uploaded,
        string uploadedPdf,
        Dictionary<string, object> database,
        string followed = null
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
        // No record names the file: there is nothing to point anywhere, unless one may name its old path (followed).
        if (followed == null && !NamesOwnFile(database, destination, identity))
            return;
        string[] chained = Aliases(entry).Where(alias => !SamePath(alias, source)).ToArray();
        foreach (
            string from in chained
                .Concat(new[] { MapField(entry, "shareMoveReservedFrom"), uploaded == null ? null : destination })
                .Concat(new[] { followed })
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
                    Moved =
                        AppliesWithoutRecord(entry)
                        && (
                            SamePath(from, followed)
                            || (IsMoveOnlyEntry(entry) && chained.Contains(from, StringComparer.OrdinalIgnoreCase))
                        ),
                }
            );
        }
    }

    // Keep Where It Is on a move: after a Commit that failed, the page may still name the intended path, or the planned
    // archive name Commit gave up for it. Returns what the page needs to point its records back (from, alsoFrom for the
    // second name, to and the Document's hashes); Commit does the same for a request that still names either.
    private Dictionary<string, object> DismissShareMove(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string key,
        Dictionary<string, object> review
    )
    {
        string workspaceRoot = LocalWorkspaceRoot(systemId),
            committedHash;
        Dictionary<string, object> committed;
        TryReadLocalWorkspaceBaseDatabase(workspaceRoot, out committed, out committedHash);
        HashSet<string> identity = ShareMoveIdentity(entry, committed, key);
        List<ShareMoveName> names = ReadShareMoveNames(workspaceRoot);
        string[] intended = ReviewedNames(review);
        foreach (string from in intended)
        {
            names.RemoveAll(name => SamePath(name.From, from) && name.Identity.Any(identity.Contains));
            names.Add(
                new ShareMoveName
                {
                    From = from,
                    To = key,
                    Identity = identity.ToArray(),
                }
            );
        }
        WriteShareMoveNames(workspaceRoot, names);
        var result = new Dictionary<string, object> { { "dismissed", true }, { "key", key } };
        // The same rule as at Commit, from the local copy alone.
        string[] back = intended
            .Where(from => !records.ContainsKey(from) && committed != null && !NamesOwnFile(committed, from, identity))
            .ToArray();
        if (back.Length > 0)
        {
            result["from"] = back[0];
            result["to"] = key;
            result["sha256"] = identity.ToArray();
        }
        if (back.Length > 1)
            result["alsoFrom"] = back[1];
        return result;
    }
}
