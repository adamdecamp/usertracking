using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Checks of the move-ledger fields (PortableShareMoves.cs) as ReadLocalEvidenceMap reads them, and the version of the
// map. Any malformed value, including a number, date or flag of the wrong type, is reported as an invalid map
// (InvalidDataException).
internal sealed partial class PortableStorage
{
    // Review kinds a Commit can record besides the move actions: an old copy left in place, and an old copy kept
    // because records still name it.
    private static readonly string[] ShareMoveReviewKinds = { "old-copy-left", "retire-skipped" };
    private const int ShareMoveReviewReasonLimit = 500;

    // A name that is only too long for this computer's local copy is kept (PortableLongNames.cs).
    private static string LedgerPath(string root, string value)
    {
        string path = (value ?? "").Replace('\\', '/');
        if (!path.StartsWith("Organizations/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A local evidence-map move path is invalid.");
        RecordedPathUnder(root, path);
        return path;
    }

    private static bool IsRoundTripUtc(string value)
    {
        DateTime parsed;
        return value != null
            && DateTime.TryParseExact(
                value,
                "o",
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out parsed
            )
            && parsed.Kind == DateTimeKind.Utc;
    }

    // The archive buckets LocalArchiveDestination chooses: the SAAR Archive, Superseded or a date folder.
    private static bool IsArchiveBucket(string value)
    {
        DateTime parsed;
        return value == "Permanent SAAR"
            || value == "Superseded"
            || DateTime.TryParseExact(
                value,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out parsed
            );
    }

    // Version 2 while any ledger field is present, so an older launcher refuses the map instead of publishing records
    // that name Q without moving the file; version 3 while a rework waits or is left for review, which a launcher from
    // before PR 9b does not know; version 4 while a move has a hold (PortableSyncRun.cs), which one from before PR 9d
    // would cancel; version 5 while a restore waits or is left for review (PortableRestoreActiveQueue.cs), or a move that
    // was one waits under another action, which one from before PR 9h does not know; version 1 otherwise.
    private static int LocalEvidenceMapVersion(Dictionary<string, Dictionary<string, object>> records)
    {
        if (records.Values.Any(item => HasMoveAction(item, "restore") || item.ContainsKey(ShareMoveRestoredField)))
            return 5;
        if (records.Values.Any(item => item.ContainsKey(ShareMoveHeldField)))
            return 4;
        if (records.Values.Any(item => HasMoveAction(item, "rework")))
            return 3;
        return records.Values.Any(HasShareLedgerFields) ? 2 : 1;
    }

    // Of its waiting move, or of the one left for review.
    private static bool HasMoveAction(Dictionary<string, object> item, string action)
    {
        return MapField(item, "shareMoveAction") == action
            || (
                item.ContainsKey("shareMoveReview")
                && MapField(ObjectDictionary(item["shareMoveReview"]), "action") == action
            );
    }

    private static InvalidDataException InvalidShareMove(string what)
    {
        return new InvalidDataException("A local evidence-map " + what + " is invalid.");
    }

    // Checks and normalizes the ledger fields of one entry. root is the local copy.
    private static void ValidateShareMoveFields(string root, Dictionary<string, object> item, bool pending)
    {
        try
        {
            ValidateShareMoveEntry(root, item, pending);
        }
        catch (FormatException)
        {
            throw InvalidShareMove("file move");
        }
        catch (InvalidCastException)
        {
            throw InvalidShareMove("file move");
        }
        catch (OverflowException)
        {
            throw InvalidShareMove("file move");
        }
    }

    private static void ValidateShareMoveEntry(string root, Dictionary<string, object> item, bool pending)
    {
        foreach (string flag in new[] { "shareMoveRecordsNamedSource", "shareMoveOnly", ShareMoveUnrecordedField })
            if (item.ContainsKey(flag) && !(item[flag] is bool))
                throw InvalidShareMove("file move");
        string source = MapField(item, "shareSource"),
            retire = MapField(item, "retireSource"),
            action = MapField(item, "shareMoveAction"),
            bucket = MapField(item, "shareMoveBucket");
        Guid moveId;
        int fields = item.Count;
        ValidateShareMoveStamp(item, source != null);
        ValidateShareMoveHold(item, source != null);
        // As the stamp and the hold: a release that does not know the field leaves it on an entry it took the move from.
        if (source == null)
            item.Remove(ShareMoveUnrecordedField);
        if (source != null)
        {
            if (
                pending
                || !IsSha256(MapField(item, "shareMoveSha256"))
                || !ShareMoveActions.Contains(action, StringComparer.Ordinal)
                || !Guid.TryParse(MapField(item, "shareMoveId"), out moveId)
                || !IsRoundTripUtc(MapField(item, "shareMoveRequestedUtc"))
                || (bucket != null && (action != "archive" || !IsArchiveBucket(bucket)))
            )
                throw InvalidShareMove("file move");
            source = LedgerPath(root, source);
            if (SamePath(source, MapField(item, "destination")))
                throw InvalidShareMove("file move");
            item["shareSource"] = source;
            ValidateRestoredNames(root, item);
            // The name an archive was planned under before Commit chose a free _N (ReserveArchiveName).
            if (item.ContainsKey("shareMoveReservedFrom"))
                item["shareMoveReservedFrom"] = LedgerPath(root, MapField(item, "shareMoveReservedFrom"));
        }
        else if (ShareMoveFields.Any(item.ContainsKey))
            throw InvalidShareMove("file move");
        if (retire != null)
        {
            object attempts;
            if (
                pending
                || (
                    item.TryGetValue("retireAttempts", out attempts)
                    && (!(attempts is int) || (int)attempts < 0 || (int)attempts > 5)
                )
                || (item.ContainsKey("retireSha256") && !IsSha256(MapField(item, "retireSha256")))
            )
                throw InvalidShareMove("old copy");
            item["retireSource"] = LedgerPath(root, retire);
        }
        else if (item.ContainsKey("retireAttempts") || item.ContainsKey("retireSha256"))
            throw InvalidShareMove("old copy");
        if (item.ContainsKey("shareMoveReview"))
        {
            Dictionary<string, object> review = ObjectDictionary(item["shareMoveReview"]);
            string reason = MapField(review, "reason"),
                kind = MapField(review, "action");
            if (
                pending
                || String.IsNullOrWhiteSpace(reason)
                || reason.Length > ShareMoveReviewReasonLimit
                || !(
                    ShareMoveActions.Contains(kind, StringComparer.Ordinal)
                    || ShareMoveReviewKinds.Contains(kind, StringComparer.Ordinal)
                )
                || !IsRoundTripUtc(MapField(review, "atUtc"))
                || (review.ContainsKey("recordsNamedSource") && !(review["recordsNamedSource"] is bool))
                || (review.ContainsKey("unrecorded") && !(review["unrecorded"] is bool))
                || (review.ContainsKey("bucket") && !IsArchiveBucket(MapField(review, "bucket")))
                || (
                    review.ContainsKey("reservedFrom")
                    && (kind != "archive" || SamePath(MapField(review, "reservedFrom"), MapField(review, "intended")))
                )
            )
                throw InvalidShareMove("file move review");
            review["intended"] = LedgerPath(root, MapField(review, "intended"));
            // The planned archive name Commit gave up for a free _N (RevertLedgerEntry).
            if (review.ContainsKey("reservedFrom"))
                review["reservedFrom"] = LedgerPath(root, MapField(review, "reservedFrom"));
            // An old copy left on the system folder names that copy; the entry itself is keyed at the new name.
            if (review.ContainsKey("source"))
                review["source"] = LedgerPath(root, MapField(review, "source"));
            item["shareMoveReview"] = review;
        }
        ValidateParkedOldCopies(root, item, pending);
        if (
            IsMoveOnlyEntry(item)
            && (
                pending
                || item.ContainsKey("publishedSha256")
                || (
                    source == null
                    && retire == null
                    && !item.ContainsKey("shareMoveReview")
                    && !item.ContainsKey("oldCopies")
                )
            )
        )
            throw InvalidShareMove("move-only entry");
        // The checks above took a field out (ValidateShareMoveStamp, ValidateShareMoveHold): a batch does not hold
        // a map with an entry changed like this.
        if (item.Count != fields)
            HeldEvidenceMap.LeaveUnheld();
    }
}
