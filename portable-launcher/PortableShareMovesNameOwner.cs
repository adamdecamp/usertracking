using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Whose record is it, when it gives no hash and names a path that a moved file had or was meant to have: a name the move
// gave up when it was chained, or the new name of a move left for review. A record with a hash is told apart by it. One
// without may be the moved file's, in a request older than the move, or that of another file that has the name by now:
// a second waiting move, or an older release whose Full Rescan renamed at once and left nothing in the map. Decided
// each time from the evidence map, the records and the files; nothing is kept about it. The old name of a file that no
// record named when it was moved has its own rule (RecordsOfFileBackAt). Also which records go back to the old name of
// a move left for review (KeepReviewedRecordsAtSource).
internal sealed partial class PortableStorage
{
    private const string ShareMoveNameTakenReason = "name taken on the system folder";

    private static bool GivesNoHash(Dictionary<string, object> artifact)
    {
        return String.IsNullOrEmpty(MapField(artifact, "sha256"));
    }

    // True when an entry of this Document has the name by now, or a waiting move of it had the name. An entry of another
    // Document does not count: the hashes keep the two apart, unless a record at that name has none.
    // reviewedAt: for the new name of a move left for review, when that was. A waiting move that was last changed before
    // then had given the name up to it, and a request that still has the name has it for the reviewed file. For any other
    // name (null), a move left for review that was to get it claims it: its own records go back first
    // (KeepReviewedRecordsAtSource). Empty: it does not, as the record there is the moved Document's (IsOlderThanMove).
    private static bool IsNameClaimed(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        string path,
        HashSet<string> identity,
        string reviewedAt
    )
    {
        Dictionary<string, object>[] owners = records
            .Values.Where(entry =>
                SamePath(MapField(entry, "destination"), path)
                || (
                    HasPendingShareMove(entry)
                    && (
                        SamePath(MapField(entry, "shareMoveReservedFrom"), path)
                        || (HasAlias(entry, path) && !ChangedBefore(entry, reviewedAt))
                    )
                )
                || (reviewedAt == null && WasToGet(entry, path))
            )
            .ToArray();
        return owners.Any(entry => ShareMoveIdentity(entry, null, null).Overlaps(identity))
            || (owners.Length > 0 && ArtifactsAt(database, path).Any(GivesNoHash));
    }

    // For a kept name that a move left for review was to get as well: true when a record the request has there is the
    // moved Document's, as the request is older than its move. The records in the system folder then have it at its new
    // name and the request does not, nor at the name a waiting move takes it to from there. A file left for review
    // that lost the record it had at its own name in the same way has it at the kept name, so that one comes first.
    private static bool IsOlderThanMove(
        ShareMovePlan plan,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        ShareMoveName name,
        HashSet<string> identity
    )
    {
        Dictionary<string, object> written = plan.Published == null ? plan.Committed : plan.Published.Value;
        Func<string, HashSet<string>, bool> lost = (path, own) =>
            written != null && NamesOwnFile(written, path, own) && !NamesOwnFile(database, path, own);
        return lost(name.To, identity)
            && !records.Values.Any(entry =>
                HasPendingShareMove(entry)
                && SamePath(MapField(entry, "shareSource"), name.To)
                && NamesOwnFile(database, MapField(entry, "destination"), identity)
            )
            && !records.Any(pair =>
                WasToGet(pair.Value, name.From)
                && lost(pair.Key, ShareMoveIdentity(pair.Value, plan.Committed, pair.Key))
            );
    }

    // Both times are UTC in the round-trip format, which sorts as text.
    private static bool ChangedBefore(Dictionary<string, object> entry, string reviewedAt)
    {
        return reviewedAt != null
            && String.CompareOrdinal(MapField(entry, "shareMoveRequestedUtc") ?? "", reviewedAt) < 0;
    }

    private static bool WasToGet(Dictionary<string, object> entry, string path)
    {
        return entry.ContainsKey("shareMoveReview")
            && !IsOldCopyReview(entry)
            && SamePath(MapField(ObjectDictionary(entry["shareMoveReview"]), "intended"), path);
    }

    // For a move that waits (PlanShareMoves): the records at name, one it had before, that are not the moving Document's
    // to take. Those of the entry that has the name now, and those the last committed records have there, by hash or
    // with none: another operator's, as this move was not committed under that name. That operator may have moved this
    // very Document to it, which is then there and not where this move starts. reserved: name is the planned archive
    // name the move gave up because another file has it, which those records may give for that file; only an entry's
    // records stay then.
    private static Func<Dictionary<string, object>, bool> RecordsHeldAt(
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> committed,
        string name,
        bool reserved
    )
    {
        Dictionary<string, object> owner;
        if (records.TryGetValue(name, out owner))
        {
            HashSet<string> own = ShareMoveIdentity(owner, null, null);
            return artifact => OwnArtifact(artifact, own);
        }
        string[] recorded =
            reserved || committed == null
                ? new string[0]
                : ArtifactsAt(committed, name).Select(artifact => MapField(artifact, "sha256") ?? "").ToArray();
        return artifact => recorded.Contains(MapField(artifact, "sha256") ?? "", StringComparer.OrdinalIgnoreCase);
    }

    // For a move that was done or is left for review: the Document is at to, and database has a record at from. Which
    // records stay at from; null: none. Only one with no hash does:
    // - when a Commit has written its records already and is sent again (published), as those records have it, so it
    //   decides as it did;
    // - else when another file is at from and that record is not the Document's own: the Document has a record at to, or
    //   had none there in the last committed records, or had one that this one cannot be (IsNotRecordMovedFrom). Else a
    //   Document that lost the record it had there has it at from: the request is older than the move, or than the
    //   review.
    // taken: from had another file when the move was left for review, so without a record at to the record is the
    // Document's, also when the page lost its hash (RecordsOfUsersAt), and only another user's stays.
    private static Func<Dictionary<string, object>, bool> RecordsOfAnotherFileAt(
        string sharedRoot,
        Dictionary<string, object> database,
        Dictionary<string, object> committed,
        Lazy<Dictionary<string, object>> published,
        string from,
        string to,
        HashSet<string> identity,
        bool taken
    )
    {
        if (!ArtifactsAt(database, from).Any(GivesNoHash))
            return null;
        bool stays =
            published != null
                ? published.Value != null && ArtifactsAt(published.Value, from).Any(GivesNoHash)
                : (
                    NamesOwnFile(database, to, identity)
                    || (!taken && committed != null && !NamesOwnFile(committed, to, identity))
                    || IsNotRecordMovedFrom(committed, to, database, from, identity)
                ) && HoldsAnotherFile(sharedRoot, from, to, identity);
        if (!stays || !taken || published != null || NamesOwnFile(database, to, identity))
            return stays ? GivesNoHash : (Func<Dictionary<string, object>, bool>)null;
        Dictionary<string, object>[] others = ArtifactsAt(database, from)
            .Where(GivesNoHash)
            .Except(RecordsOfUsersAt(committed, to, database, from, identity))
            .ToArray();
        return others.Length == 0 ? null : (Func<Dictionary<string, object>, bool>)others.Contains;
    }

    // True when another file had name when the move was left for review: that is why, or it is the planned archive name
    // the move gave up for it.
    private static bool IsTakenName(Dictionary<string, object> review, string name)
    {
        return (MapField(review, "reason") == ShareMoveNameTakenReason && SamePath(name, MapField(review, "intended")))
            || name == MapField(review, "reservedFrom");
    }

    // True when the system folder has a file at from that is not the Document at to: not a copy that a stopped Commit
    // left there (IsOldCopy). A file that cannot be read now, or is larger than any Document, counts as another one: the
    // record then stays with a file that is there.
    private static bool HoldsAnotherFile(string sharedRoot, string from, string to, HashSet<string> identity)
    {
        string path = RecordedPathUnder(sharedRoot, from);
        if (path == null || !ShareFileExists(sharedRoot, path))
            return false;
        try
        {
            return !IsOldCopy(sharedRoot, ShareHash(path), to, identity, false);
        }
        catch (InvalidDataException)
        {
            return true;
        }
        catch (Exception error)
        {
            if (!IsPerFileShareError(error))
                throw;
            return true;
        }
    }

    // A move left for review keeps its records at P. A request built before the review (a resumed Commit, a background
    // job's saved request) may still name the intended path, or the planned archive name Commit gave up for it
    // (reservedFrom); those go back to P too, unless that name is the Document's by now (IsNameClaimed) or its file was
    // moved there outside Commit (MovedToName), or the record is that of another file there (RecordsOfAnotherFileAt).
    // Records already committed at the intended path stay there (another operator did the move; SettleCommittedMoves).
    // When the committed records cannot be read, they go back only to a P that is on the system folder.
    private static void KeepReviewedRecordsAtSource(
        ShareMovePlan plan,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed
    )
    {
        KeyValuePair<string, Dictionary<string, object>>[] reviewed = records
            .Where(pair =>
                pair.Value.ContainsKey("shareMoveReview")
                && ShareMoveActions.Contains(
                    MapField(ObjectDictionary(pair.Value["shareMoveReview"]), "action"),
                    StringComparer.Ordinal
                )
            )
            .ToArray();
        foreach (bool between in new[] { false, true })
        foreach (KeyValuePair<string, Dictionary<string, object>> pair in reviewed)
            SendReviewedRecordsBack(plan, sharedRoot, records, database, renamed, pair.Value, pair.Key, between);
    }

    // entry: that of the move left for review, at key (P). between: for the names in between, which a chained move had
    // before the intended one: the page saved such a name and stopped before it saved the last one. As for a move that
    // waits (PlanShareMoves), a record there is the Document's only while the records have none of it at P, where those
    // at the intended name have gone first. Also asked for by the Commit that leaves the move for review.
    private static void SendReviewedRecordsBack(
        ShareMovePlan plan,
        string sharedRoot,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> database,
        Dictionary<string, string> renamed,
        Dictionary<string, object> entry,
        string key,
        bool between
    )
    {
        Dictionary<string, object> committed = plan.Committed,
            review = ObjectDictionary(entry["shareMoveReview"]);
        HashSet<string> own = ShareMoveIdentity(entry, committed, key);
        if (between && NamesOwnFile(database, key, own))
            return;
        foreach (string name in between ? NamesInBetween(entry, key, review) : ReviewedNames(review))
        {
            HashSet<string> identity = WithHashesOfChangedFile(plan, sharedRoot, records, database, entry, name, own);
            if (
                !IsNameClaimed(records, database, name, identity, between ? null : MapField(review, "atUtc") ?? "")
                && NamesOwnFile(database, name, identity)
                && (
                    committed == null
                        ? ShareFileExists(sharedRoot, SafeRelativePath(sharedRoot, key))
                        : !NamesOwnFile(committed, name, identity)
                )
                && !MovedToName(sharedRoot, name, key, identity)
            )
                RetargetRecordPaths(
                    database,
                    name,
                    key,
                    renamed,
                    identity,
                    RecordsOfAnotherFileAt(
                        sharedRoot,
                        database,
                        committed,
                        plan.Published,
                        name,
                        key,
                        identity,
                        IsTakenName(review, name)
                    )
                );
        }
    }

    // The names a request may give a move left for review: the intended name, then the planned one it replaced.
    private static string[] ReviewedNames(Dictionary<string, object> review)
    {
        return new[] { MapField(review, "intended"), MapField(review, "reservedFrom") }
            .Where(name => name != null)
            .ToArray();
    }

    // The other names the entry of a move left for review had, which the ledger gave the file at key before the
    // intended one. The entry keeps them as aliases.
    private static string[] NamesInBetween(
        Dictionary<string, object> entry,
        string key,
        Dictionary<string, object> review
    )
    {
        return Aliases(entry)
            .Except(ReviewedNames(review).Concat(new[] { key }), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // The records in the system folder, for a Commit that finds them changed since the local copy's starting point:
    // usually its own, written before it stopped. Read only when a record needs them.
    private Lazy<Dictionary<string, object>> PublishedRecords(string systemId)
    {
        return new Lazy<Dictionary<string, object>>(() =>
        {
            string text = ReadManifest(systemId);
            return text == null ? null : ValidateDatabase(text);
        });
    }

    // For Keep Where It Is, from the working records and with no Commit running: true when a record at from, the new name
    // the move did not get, stays there, so the page must not point it back to to. The page may also have a record there
    // of a corrected copy with the same bytes that a Commit has stored since (FollowStoredFiles). unread: the answer
    // when the file there cannot be looked up now, for the page true, as Commit decides then.
    private bool KeepsRecordOfAnotherFile(
        string systemId,
        Dictionary<string, object> committed,
        string from,
        string to,
        HashSet<string> identity,
        bool taken,
        bool unread = true
    )
    {
        Dictionary<string, object> database;
        if (StoredZipOf(ReadLocalEvidenceMap(systemId), from, identity) != null)
            return true;
        try
        {
            database = ReadLocalWorkspaceDatabase(LocalWorkspaceRoot(systemId));
        }
        catch (Exception)
        {
            return false;
        }
        try
        {
            return RecordsOfAnotherFileAt(Root(systemId), database, committed, null, from, to, identity, taken) != null;
        }
        catch (IOException)
        {
            return unread;
        }
        catch (UnauthorizedAccessException)
        {
            return unread;
        }
    }

    // For an alias of entry, a name its file had or was to get before: true when another file has the name by now, so
    // that name no longer stands for this one. The records decide first:
    // - one that gives this Document's hash is its own, unless the last committed records have it there. A
    //   file that Archive recovery brings back has its place in those too (RestoredNames);
    // - any other record the last committed records have there is another file's, as this Document is not committed
    //   under that name, and so is one that gives another hash;
    // - one with no hash that is not committed yet (a file a Sync found) is decided as at Commit
    //   (RecordsOfAnotherFileAt).
    // With no record there, a file on the system folder that does not hold this Document has the name. False while the
    // system folder cannot be read.
    private bool IsNameOfAnotherFile(string systemId, Dictionary<string, object> entry, string name)
    {
        string workspace = LocalWorkspaceRoot(systemId),
            destination = MapField(entry, "destination"),
            source = MapField(entry, "shareSource") ?? destination,
            committedHash;
        Dictionary<string, object> committed,
            working = null;
        TryReadLocalWorkspaceBaseDatabase(workspace, out committed, out committedHash);
        try
        {
            working = ReadLocalWorkspaceDatabase(workspace);
        }
        catch (Exception)
        {
            // Without readable working records the committed ones and the files decide.
        }
        HashSet<string> identity = ShareMoveIdentity(entry, committed, source);
        Func<Dictionary<string, object>, bool> givesOwnHash = database =>
            database != null
            && ArtifactsAt(database, name).Any(artifact => identity.Contains(MapField(artifact, "sha256") ?? ""));
        if (
            givesOwnHash(working)
            && (!givesOwnHash(committed) || RestoredNames(entry).Contains(name, StringComparer.OrdinalIgnoreCase))
        )
            return false;
        if (
            (committed != null && ArtifactsAt(committed, name).Any())
            || (working != null && NamedByOtherDocument(working, name, identity))
        )
            return true;
        try
        {
            if (working == null || !ArtifactsAt(working, name).Any())
                return HoldsAnotherFile(Root(systemId), name, source, identity);
            string own = NamesOwnFile(working, destination, identity) ? destination : source;
            return RecordsOfAnotherFileAt(Root(systemId), working, committed, null, name, own, identity, false) != null;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // True when name is one that this waiting move had before and only its own Document still has: the working records may
    // name the file there until the page points them at its new name, or when it could not save them and gives the file
    // its name back. False while anything else has the name: another entry, a local file, or a record that is in the
    // last committed records, which cannot be this file's, as the move was not committed under that name. The system
    // folder is not looked at here (IsTakenForWaitingMove).
    private bool IsOwnEarlierName(
        string systemId,
        Dictionary<string, Dictionary<string, object>> records,
        Dictionary<string, object> entry,
        string name
    )
    {
        string workspace = LocalWorkspaceRoot(systemId),
            committedHash;
        Dictionary<string, object> committed;
        if (
            !HasAlias(entry, name)
            || IsOccupiedLocally(systemId, name, new HashSet<string>())
            || records.Values.Any(other =>
                SamePath(MapField(other, "destination"), name)
                || SamePath(MapField(other, "shareSource"), name)
                || OldCopySources(other).Any(source => SamePath(source, name))
            )
            || !TryReadLocalWorkspaceBaseDatabase(workspace, out committed, out committedHash)
            || ArtifactsAt(committed, name).Any()
        )
            return false;
        try
        {
            return !NamedByOtherDocument(
                ReadLocalWorkspaceDatabase(workspace),
                name,
                ShareMoveIdentity(entry, committed, MapField(entry, "shareSource"))
            );
        }
        catch (Exception)
        {
            // Without readable working records nothing shows whose the name is.
            return false;
        }
    }
}
