using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// Held moves (local-first PR 9d): a Commit with the Sync review of a Full Rescan run open leaves the run's moves waiting
// and publishes everything else as if they were not there; when the review ends, however it ends, the next Commit
// cancels them, or applies the ones the records follow by then. No run sets a hold yet (PR 9e), so these tests queue
// the move and stamp it themselves (HoldMove). The harder cases are in PortableSyncRunCasesTests.cs, and the stop points
// in PortableShareMovesSweepHeldTests.cs. The fixture is in PortableShareMovesCommitTests.cs; all names and files are
// synthetic.
internal static partial class PortableStorageTests
{
    private const string HeldField = "shareMoveHeld";

    internal static void RunSyncRun(string parent)
    {
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        // The files that are locked here stay locked through every retry.
        PortableStorage.NetworkRetryDelayForTests = milliseconds => 0;
        try
        {
            RunHeldMoveWaits(parent);
            RunHeldMoveEnds(parent);
            RunHeldReviewNotCleared(parent);
            RunHeldMapFields(parent);
            RunConfirmMove(parent);
            RunSyncRunCases(parent);
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
    }

    private static string SyncRunFile(MoveFixture fixture)
    {
        return Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), "System", "sync-run.json.dpapi");
    }

    private static string SyncReviewFile(MoveFixture fixture)
    {
        return Path.Combine(
            fixture.Storage.LocalWorkspacePath(fixture.SystemId),
            "System",
            "last-results-sync.json.dpapi"
        );
    }

    // As the page saves the review of a run.
    private static void SaveSyncReview(MoveFixture fixture, DateTime? saved = null)
    {
        fixture.Storage.LastResults(
            fixture.SystemId,
            "POST",
            Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "version", 1 },
                        { "kind", "sync" },
                        { "systemId", "logical-system-id" },
                        { "savedAtUtc", (saved ?? DateTime.UtcNow).ToString("o", CultureInfo.InvariantCulture) },
                        { "savedBy", "Synthetic Operator" },
                        { "baseStateHash", new string('a', 64) },
                        {
                            "review",
                            new Dictionary<string, object> { { "fullRescan", true }, { "candidates", new object[0] } }
                        },
                    }
                )
            ),
            null
        );
    }

    private static void ClearSyncReview(MoveFixture fixture)
    {
        fixture.Storage.LastResults(fixture.SystemId, "DELETE", null, "sync");
    }

    // Stamps the waiting move to key with the token of the run that is open.
    private static void HoldMove(MoveFixture fixture, string key)
    {
        string token = (string)InvokePrivate(fixture.Storage, "SyncRunToken", fixture.SystemId);
        var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
        map[key][HeldField] = token;
        InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
    }

    // An organize that a run made: queued and held, with the record still at the old name.
    private static string QueueHeldOrganize(
        MoveFixture fixture,
        string source,
        string sha256,
        string folder = OrganizeTraining
    )
    {
        string target = Queue(fixture, source, folder + Path.GetFileName(source), "organize", sha256);
        HoldMove(fixture, target);
        return target;
    }

    private static bool WaitsHeld(MoveFixture fixture, string source, string target)
    {
        var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
        return map.ContainsKey(target)
            && (string)map[target]["shareSource"] == source
            && map[target].ContainsKey(HeldField)
            && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 4
            && File.Exists(SharePath(fixture, source))
            && !File.Exists(SharePath(fixture, target));
    }

    // A Document this computer committed (its receipt has the first name) and one only the system folder has: with the
    // review open, two Commits publish the records as they are and touch neither file; opening the system again settles
    // nothing. After Apply the next Commit moves both.
    private static void RunHeldMoveWaits(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-wait");
        using (fixture.Storage)
        {
            Dictionary<string, object> own = CommitDocument(fixture, "HeldOwn"),
                other = RecordFile(fixture, AddSharedPdf(fixture, "HeldOther"), Sha256(TaggedPdf("rework HeldOther")));
            Publish(fixture);
            string[] sources =  { (string)own["path"], (string)other["path"] },
                hashes =  { (string)own["sha256"], (string)other["sha256"] },
                targets = sources
                    .Select((source, index) => QueueHeldOrganize(fixture, source, hashes[index]))
                    .ToArray();
            SaveSyncReview(fixture);
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Func<bool> untouched = () =>
                ReadOnlyPaths(fixture).SequenceEqual(sources)
                && sources.Zip(targets, (source, target) => WaitsHeld(fixture, source, target)).All(waits => waits)
                && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                && OrganizationFiles(fixture).SequenceEqual(sources.OrderBy(path => path, StringComparer.Ordinal))
                && LoggedMoves(fixture) == ""
                && !File.Exists(MoveAuditFile(fixture));
            foreach (int turn in new[] { 1, 2 })
            {
                Dictionary<string, object> result = Publish(fixture);
                object[] users = (object[])((Dictionary<string, object>)result["manifest"])["users"];
                Assert(
                    untouched()
                        && MoveCount(result, "held") == 2
                        && MoveCount(result, "applied") + MoveCount(result, "reviewed") == 0
                        && Json.Serialize(((Dictionary<string, object>)users[0])["artifacts"])
                            == Json.Serialize(fixture.Artifacts),
                    "Commit "
                        + turn
                        + " with the review open leaves the run's moves waiting and the records at the old names: "
                        + Json.Serialize(result["manifest"])
                        + LoggedMoves(fixture)
                );
            }
            fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
            fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(untouched(), "Opening the system again does not settle a held move: " + LoggedMoves(fixture));
            PointArtifact(own, targets[0]);
            PointArtifact(other, targets[1]);
            ClearSyncReview(fixture);
            Dictionary<string, object> applied = Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(targets)
                    && MoveCount(applied, "applied") == 2
                    && MoveCount(applied, "held") == 0
                    && OrganizationFiles(fixture).SequenceEqual(targets.OrderBy(path => path, StringComparer.Ordinal))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 1,
                "After Apply the next Commit does the moves: " + LoggedMoves(fixture)
            );
        }
    }

    private static string[] OrganizationFiles(MoveFixture fixture)
    {
        return Directory
            .GetFiles(Path.Combine(fixture.Shared, "Organizations"), "*", SearchOption.AllDirectories)
            .Select(path => path.Substring(fixture.Shared.Length + 1).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    // Every way a review ends without its moves in the records: the next Commit cancels them, with one line each. The
    // same moves wait while the review is not yet 7 days old, or cannot be read just now.
    private static void RunHeldMoveEnds(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-ends");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldEnds");
            string source = (string)artifact["path"],
                sha256 = (string)artifact["sha256"],
                target = null;
            DateTime now = DateTime.UtcNow;
            Action newRun = () =>
            {
                ClearSyncReview(fixture);
                InvokePrivate(fixture.Storage, "SyncRunToken", fixture.SystemId);
                SaveSyncReview(fixture);
            };
            Func<string> read = () => fixture.Storage.LastResults(fixture.SystemId, "GET", null, null);
            var ends = new Dictionary<string, Action>
            {
                { "cleared by the page", () => ClearSyncReview(fixture) },
                {
                    "unreadable",
                    () =>
                    {
                        File.WriteAllText(SyncReviewFile(fixture), "{\"version\":1,\"protection\":\"tampered\"}");
                    }
                },
                {
                    "unreadable, and found so when the page reads it",
                    () =>
                    {
                        File.WriteAllText(SyncReviewFile(fixture), "{\"version\":1,\"protection\":\"tampered\"}");
                        Assert(
                            Decode(read())["sync"] == null
                                && !File.Exists(SyncReviewFile(fixture))
                                && !File.Exists(SyncRunFile(fixture)),
                            "A saved review that cannot be read ends its run."
                        );
                    }
                },
                { "older than 7 days", () => SaveSyncReview(fixture, now.AddDays(-7).AddMinutes(-5)) },
                { "saved in the future", () => SaveSyncReview(fixture, now.AddHours(1)) },
                { "of another run", newRun },
                { "never saved", () => File.Delete(SyncReviewFile(fixture)) },
                {
                    "with a damaged run file",
                    () => File.WriteAllText(SyncRunFile(fixture), "{\"version\":1,\"protection\":\"tampered\"}")
                },
                {
                    "from before a daily Sync",
                    () =>
                    {
                        fixture.Storage.RunSyncPipeline(fixture.SystemId, "held-rules", false, null, false);
                        Assert(
                            !File.Exists(SyncReviewFile(fixture)) && !File.Exists(SyncRunFile(fixture)),
                            "A daily Sync ends the run by itself."
                        );
                        // The review of that Sync holds nothing.
                        SaveSyncReview(fixture);
                    }
                },
            };
            string[] onlyRead = { "unreadable", "saved in the future", "never saved", "with a damaged run file" };
            int cancelled = 0;
            foreach (KeyValuePair<string, Action> end in ends)
            {
                target = QueueHeldOrganize(fixture, source, sha256);
                SaveSyncReview(fixture, now.AddDays(-7).AddMinutes(5));
                string token = (string)MoveLedgerMap(fixture.Storage, fixture.SystemId)[target][HeldField];
                // Two Commits cannot read the review, or the run file, just now.
                if (cancelled < 2)
                    using (HeldFileLock(cancelled == 0 ? SyncReviewFile(fixture) : SyncRunFile(fixture)))
                        Publish(fixture);
                Assert(
                    WaitsHeld(fixture, source, target)
                        && Logged(fixture, "COMMIT FILE MOVE") == cancelled
                        && (string)InvokePrivate(fixture.Storage, "LiveSyncRunToken", fixture.SystemId) == token,
                    "The review holds the move, also in a Commit that cannot read it (" + cancelled + ")."
                );
                end.Value();
                // A Commit asks no more of the two files than this, so these ends are not committed one by one.
                if (onlyRead.Contains(end.Key))
                {
                    Assert(
                        InvokePrivate(fixture.Storage, "LiveSyncRunToken", fixture.SystemId) == null,
                        "A review " + end.Key + " no longer holds the move."
                    );
                    ClearSyncReview(fixture);
                    continue;
                }
                Dictionary<string, object> result = Publish(fixture);
                cancelled++;
                Assert(
                    MoveLines(result) == "COMMIT FILE MOVE CANCELLED: records still name " + source
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { source })
                        && OrganizationFiles(fixture).SequenceEqual(new[] { source })
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 1
                        && ReviewItems(fixture).Length == 0,
                    "A review "
                        + end.Key
                        + " no longer holds the move, and the next Commit cancels it: "
                        + MoveLines(result)
                );
                ClearSyncReview(fixture);
            }
        }
    }

    private static FileStream HeldFileLock(string path)
    {
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    // The saved review cannot be removed: the page's clear fails, a daily Sync does not start, and the hold stays with the
    // review.
    private static void RunHeldReviewNotCleared(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-keep");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldKeep");
            string source = (string)artifact["path"],
                target = QueueHeldOrganize(fixture, source, null),
                cleared,
                daily;
            SaveSyncReview(fixture);
            using (HeldFileLock(SyncReviewFile(fixture)))
            {
                cleared = RefusalMessage(() => ClearSyncReview(fixture));
                daily = RefusalMessage(() =>
                    fixture.Storage.RunSyncPipeline(fixture.SystemId, "held-rules", false, null, false)
                );
            }
            Publish(fixture);
            Assert(
                cleared != null
                    && daily != null
                    && File.Exists(SyncReviewFile(fixture))
                    && File.Exists(SyncRunFile(fixture))
                    && WaitsHeld(fixture, source, target),
                "A saved review that cannot be removed says so and keeps its hold: " + cleared + " / " + daily
            );
            ClearSyncReview(fixture);
            ClearSyncReview(fixture);
            Assert(
                !File.Exists(SyncReviewFile(fixture)) && !File.Exists(SyncRunFile(fixture)),
                "Clearing the review removes the run file with it, and clearing it again does nothing."
            );
        }
    }

    // The map is version 4 only while a move has a hold, so an older launcher refuses it; the hold is a token; one that an
    // older launcher left behind on an entry whose move it turned back is dropped. Moving the file back, a rework and a
    // review drop the hold with the move's other fields.
    private static void RunHeldMapFields(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-map");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "HeldMap");
            string source = (string)artifact["path"],
                target = Queue(fixture, source, OrganizeTraining + Path.GetFileName(source), "organize", null);
            int before = EvidenceMapVersion(fixture.Storage, fixture.SystemId);
            HoldMove(fixture, target);
            int held = EvidenceMapVersion(fixture.Storage, fixture.SystemId);
            string[] refused = new object[] { "not-a-token", "", 7, true, new object[0] }
                .Select(value =>
                    MapEntryRejection(fixture.Storage, fixture.SystemId, target, item => item[HeldField] = value)
                )
                .ToArray();
            string mapPath = EvidenceMapPath(fixture.Storage, fixture.SystemId),
                text =
                    (string)InvokePrivate(
                        fixture.Storage,
                        "ReadProtectedLocalJson",
                        mapPath,
                        "workspace-evidence",
                        100L * 1024 * 1024
                    );
            InvokePrivate(
                fixture.Storage,
                "WriteProtectedLocalJson",
                mapPath,
                "workspace-evidence",
                text.Replace("\"version\":4", "\"version\":6")
            );
            string later = RefusalMessage(() => MoveLedgerMap(fixture.Storage, fixture.SystemId));
            InvokePrivate(fixture.Storage, "WriteProtectedLocalJson", mapPath, "workspace-evidence", text);
            Assert(
                before == 2
                    && held == 4
                    && refused.All(message =>
                        message == "InvalidDataException: A local evidence-map file move is invalid."
                    )
                    && later == "InvalidDataException: The local evidence map version is unsupported.",
                "A hold makes the map version 4 and is a run token: "
                    + before
                    + ", "
                    + held
                    + ", "
                    + String.Join(" | ", refused)
                    + ", "
                    + later
            );
            // As an older launcher leaves the entry: it removes the fields it knows.
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Dictionary<string, object> orphan = map[target];
            map.Remove(target);
            foreach (
                string field in orphan
                    .Keys.Where(key => key.StartsWith("shareMove", StringComparison.Ordinal))
                    .ToArray()
            )
                if (field != HeldField)
                    orphan.Remove(field);
            orphan.Remove("shareSource");
            orphan["destination"] = source;
            map[source] = orphan;
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            Assert(
                !MoveLedgerMap(fixture.Storage, fixture.SystemId)[source].ContainsKey(HeldField),
                "A hold with no waiting move is dropped, and the map is read."
            );
            // Queued again: moved back, then reworked.
            target = QueueHeldOrganize(fixture, source, null);
            Dictionary<string, object> back = Organize(fixture, target, "DoD Cyber Cert");
            Assert(
                Equals(back["cancelled"], true)
                    && !MoveLedgerMap(fixture.Storage, fixture.SystemId)[source].ContainsKey(HeldField),
                "A held move that the operator takes back has no hold any more: " + Json.Serialize(back)
            );
            string pdf = AddSharedPdf(fixture, "HeldPdf");
            RecordFile(fixture, pdf, SharedSha256(fixture, pdf));
            Publish(fixture);
            target = QueueHeldOrganize(fixture, pdf, SharedSha256(fixture, pdf));
            SaveSyncReview(fixture);
            string reworked = (string)ReworkBatch(fixture, target, false)["reworked"];
            Dictionary<string, object> entry = MoveLedgerMap(fixture.Storage, fixture.SystemId)[reworked];
            Assert(
                !entry.ContainsKey(HeldField) && Equals(entry["shareMoveRecordsNamedSource"], false),
                "A Rework drops the hold: " + Json.Serialize(entry)
            );
            fixture.Artifacts.RemoveAt(1);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1 && File.Exists(SharePath(fixture, reworked)),
                "The reworked file is moved while the review is still open: " + MoveLines(result)
            );
        }
    }

    private static string ConfirmMoves(MoveFixture fixture, params string[] paths)
    {
        object[] outcomes = (object[])
            Json.DeserializeObject(
                fixture.Storage.EvidenceActionBatch(
                    fixture.SystemId,
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            paths
                                .Select(path =>
                                    (object)
                                        new Dictionary<string, object>
                                        {
                                            { "action", "confirm-move" },
                                            { "path", path },
                                        }
                                )
                                .ToArray()
                        )
                    ),
                    () => true
                )
            );
        return String.Join(
            " ",
            outcomes
                .Cast<Dictionary<string, object>>()
                .Select(outcome =>
                    !Equals(outcome["ok"], true) ? "error"
                    : Equals(((Dictionary<string, object>)outcome["result"])["confirmed"], true) ? "yes"
                    : "no"
                )
        );
    }

    // confirm-move: a waiting move's new, old and earlier name, a committed file, a new file of the local copy that the
    // map does not have, and a file that only the system folder has are confirmed. A name with nothing behind it is not, nor the new name of a move left for review, also when
    // another file has it. The system folder is asked only about an earlier name and one this computer does not know, and
    // nothing is written.
    private static void RunConfirmMove(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sh-confirm");
        using (fixture.Storage)
        {
            Dictionary<string, object> waits = CommitDocument(fixture, "ConfirmWaits"),
                kept = CommitDocument(fixture, "ConfirmKept"),
                reviewed = CommitDocument(fixture, "ConfirmReviewed");
            string source = (string)waits["path"],
                middle = QueueHeldOrganize(fixture, source, null),
                target = (string)Rename(fixture, middle, OrganizeName("ConfirmLast"))["renamed"],
                intended = OrganizeCyber + OrganizeName("ConfirmTaken"),
                loose = OrganizeCyber + OrganizeName("ConfirmLoose"),
                nothing = OrganizeCyber + OrganizeName("ConfirmNothing"),
                fresh = OrganizeCyber + OrganizeName("ConfirmFresh"),
                local = Path.Combine(fixture.Storage.LocalWorkspacePath(fixture.SystemId), fresh.Replace('/', '\\'));
            AddSharedFile(fixture, loose, "confirm loose");
            AddSharedFile(fixture, intended, "confirm taken");
            SaveSyncReview(fixture);
            Queue(fixture, (string)reviewed["path"], intended, "rename", null);
            PointArtifact(reviewed, intended);
            Publish(fixture);
            Assert(
                ReviewItems(fixture).Length == 1 && WaitsHeld(fixture, source, target),
                "One move is left for review and the held one waits: " + LoggedMoves(fixture)
            );
            string before = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)),
                answers = null;
            Directory.CreateDirectory(Path.GetDirectoryName(local));
            File.WriteAllBytes(local, TaggedPdf("confirm fresh"));
            string[] touches = Touches(
                () => answers = ConfirmMoves(fixture, target, source, (string)kept["path"], fresh),
                fixture.Shared
            );
            File.Delete(local);
            Assert(
                answers == "yes yes yes yes" && touches.Length == 0,
                "Names this computer knows are confirmed without the system folder: "
                    + answers
                    + " "
                    + String.Join(", ", touches)
            );
            touches = Touches(() => answers = ConfirmMoves(fixture, middle, loose, nothing, intended), fixture.Shared);
            Assert(
                answers == "yes yes no no"
                    && ShareWrites(touches).Length == 0
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == before,
                "Other names are confirmed only with a file on the system folder: "
                    + answers
                    + " "
                    + String.Join(", ", touches)
            );
            ClearSyncReview(fixture);
            Publish(fixture);
            Assert(
                ConfirmMoves(fixture, target, source) == "no yes",
                "Once a Commit cancelled the move, nothing stands behind its new name."
            );
        }
    }
}
