using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

// What a Commit's file moves must never do: publish records naming a path with no file, undo a move whose records are
// already committed, or delete the only copy of a file. The fixture is in PortableShareMovesCommitTests.cs and the
// audit line cases are in PortableShareMovesAuditTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunShareMoveSafety(string parent)
    {
        RunShareMoveReviewOvertaken(parent);
        RunShareMoveWaitingOvertaken(parent);
        RunShareMoveResumeLocked(parent);
        RunShareMoveReopenAfterRecords(parent);
        RunShareMoveResumeOtherContainer(parent);
        RunShareMoveReleasedCopyKept(parent);
        RunShareMoveOrphanOnlyCopyKept(parent);
        RunHeldEvidenceMap(parent);
    }

    // Another operator takes Full Access, applies action and gives Full Access back; then this computer opens the
    // system again.
    private static void OtherOperator(MoveFixture fixture, string parent, Action<MoveFixture> action)
    {
        string session = fixture.SystemId + "-session";
        fixture.Storage.ReleaseLease(fixture.SystemId, session);
        string cache = Path.Combine(parent, fixture.SystemId + "-other", "mappings.json");
        using (var other = new PortableStorage("DOMAIN\\other", cache))
        {
            Assert(
                other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                "The other operator takes Full Access."
            );
            other.VerifyLatest(fixture.SystemId, "system-1");
            PortableStorage own = fixture.Storage;
            fixture.Storage = other;
            try
            {
                action(fixture);
            }
            finally
            {
                fixture.Storage = own;
            }
            other.ReleaseLease(fixture.SystemId, "other-session");
        }
        Assert(
            fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, session),
            "This computer takes Full Access again."
        );
        fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
    }

    // A move left for review here, then done by another operator: the committed records name Q and P is gone. The next
    // unrelated Commit keeps Q, and the review goes.
    private static void RunShareMoveReviewOvertaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-done-elsewhere");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "DoneElsewhere");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            using (Lock(fixture, source))
                Publish(fixture);
            Assert(ReviewOf(fixture, source) != null, "The locked file is left for review.");
            PointArtifact(artifact, source);
            OtherOperator(
                fixture,
                parent,
                other =>
                {
                    Queue(other, source, archived, "archive", (string)artifact["sha256"]);
                    PointArtifact(artifact, archived);
                    Publish(other);
                }
            );
            Assert(
                !File.Exists(SharePath(fixture, source)) && File.Exists(SharePath(fixture, archived)),
                "The other operator's Commit moved the file."
            );
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { archived }) && File.Exists(SharePath(fixture, archived)),
                "An unrelated Commit keeps the records at the file another operator moved: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
            );
            Assert(
                ReviewItems(fixture).Length == 0
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId).ContainsKey(archived),
                "The review of a move already done is gone: " + Json.Serialize(ReviewItems(fixture))
            );
        }
    }

    // The same move waiting here while another operator commits it: the rebase keeps the committed records.
    private static void RunShareMoveWaitingOvertaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-waiting-elsewhere");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "WaitingElsewhere");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact);
            Queue(fixture, source, archived, "archive", null);
            PointArtifact(artifact, archived);
            int revision = fixture.Revision;
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            OtherOperator(
                fixture,
                parent,
                other =>
                {
                    Queue(other, source, archived, "archive", (string)artifact["sha256"]);
                    other.Revision = revision;
                    Publish(other);
                }
            );
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                    && File.Exists(SharePath(fixture, archived))
                    && ReviewItems(fixture).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A waiting move another operator committed is done, not left for review: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
            );
        }
    }

    // A resume after the records file was written, with Q locked: the Commit fails without changing the records or the
    // map, and the same request finishes once Q can be read.
    private static void RunShareMoveResumeLocked(string parent)
    {
        foreach (string stage in new[] { "publication-manifest-committed", "move-retire" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-resume-" + stage.Length);
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitDocument(fixture, "ResumeLocked");
                string source = (string)artifact["path"],
                    archived = ArchivePath(fixture, artifact),
                    failure;
                Queue(fixture, source, archived, "archive", null);
                PointArtifact(artifact, archived);
                StopAfterRecords(fixture, stage);
                using (Lock(fixture, archived))
                    failure = CommitFailure(fixture);
                fixture.Revision--;
                Assert(
                    failure != null
                        && !failure.Contains("records file in the system folder changed")
                        && ReviewItems(fixture).Length == 0
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1,
                    stage + ": a locked Q after the records file only stops the Commit: " + failure
                );
                Publish(fixture);
                Assert(
                    ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                        && File.Exists(SharePath(fixture, archived))
                        && !File.Exists(SharePath(fixture, source))
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                    stage + ": the same request then finishes the move."
                );
            }
        }
    }

    // A Commit stopped after the records file, then the system is opened again: the move stays committed, and the old
    // copy is removed by the next Commit only while the file at the new name is the same.
    private static void RunShareMoveReopenAfterRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-reopen");
        using (fixture.Storage)
        {
            Dictionary<string, object> kept = CommitDocument(fixture, "ReopenKept"),
                artifact = CommitDocument(fixture, "Reopen");
            string source = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact),
                keptSource = (string)kept["path"],
                keptArchive = ArchivePath(fixture, kept);
            Queue(fixture, source, archived, "archive", null);
            Queue(fixture, keptSource, keptArchive, "archive", null);
            PointArtifact(artifact, archived);
            PointArtifact(kept, keptArchive);
            StopAfterRecords(fixture, "publication-manifest-committed");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReviewItems(fixture).All(item => (string)item["kind"] == "retire-pending"),
                "Opening the system again keeps a committed move: " + Json.Serialize(ReviewItems(fixture))
            );
            File.Delete(SharePath(fixture, keptArchive));
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { keptArchive, archived })
                    && File.Exists(SharePath(fixture, archived))
                    && !File.Exists(SharePath(fixture, source)),
                "The next Commit removes the old copy of a file that is at its new name."
            );
            Assert(
                File.Exists(SharePath(fixture, keptSource)),
                "An old copy is kept when the file at the new name is missing."
            );
        }
    }

    // The local ZIP and the published ZIP are different containers around one PDF, P changed, and the Commit stops after
    // the upload: the resume recognizes the uploaded copy instead of planning another name.
    private static void RunShareMoveResumeOtherContainer(string parent)
    {
        foreach (string stage in new[] { "move-copy", "publication-manifest-committed" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "share-move-container-" + stage.Length);
            using (fixture.Storage)
            {
                AddLocalDocument(fixture, "Container");
                Dictionary<string, object> artifact = fixture.Artifacts.Single();
                string source = (string)artifact["path"];
                AddSharedFile(fixture, source, "local Container");
                Publish(fixture);
                Dictionary<string, object> entry = MoveLedgerMap(fixture.Storage, fixture.SystemId)[source];
                Assert(
                    (string)entry["publishedSha256"] != (string)entry["sha256"],
                    "The published ZIP is reused, so the two containers differ."
                );
                artifact["sha256"] = entry["publishedSha256"];
                string archived = ArchivePath(fixture, artifact);
                Queue(fixture, source, archived, "archive", null);
                PointArtifact(artifact, archived);
                byte[] changed = TaggedPdf("changed on the system folder");
                File.WriteAllBytes(SharePath(fixture, source), changed);
                Dictionary<string, object> result = null;
                string stopped = StopAfterRecords(fixture, stage),
                    failure = RefusalMessage(() => result = Publish(fixture));
                Assert(
                    stopped != null
                        && failure == null
                        && ArchiveFiles(fixture).SequenceEqual(new[] { archived })
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { archived })
                        && File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(changed)
                        && RecordedHash(fixture, archived) == Sha256(File.ReadAllBytes(SharePath(fixture, archived)))
                        && MoveCount(result, "healed") == 1,
                    stage
                        + ": the copy uploaded before the stop is recognized: "
                        + failure
                        + " "
                        + String.Join(", ", ArchiveFiles(fixture))
                );
            }
        }
    }

    // The hash the records file gives the Document at path.
    private static string RecordedHash(MoveFixture fixture, string path)
    {
        return ((object[])Decode(fixture.Storage.ReadManifest(fixture.SystemId))["users"])
            .SelectMany(user => (object[])((Dictionary<string, object>)user)["artifacts"])
            .Cast<Dictionary<string, object>>()
            .Where(artifact => (string)artifact["path"] == path)
            .Select(artifact => (string)artifact["sha256"])
            .Single();
    }

    private static void DamageReceipts(MoveFixture fixture)
    {
        string[] shards = Directory.GetFiles(
            Path.Combine(fixture.Shared, "System"),
            "published-*.json",
            SearchOption.AllDirectories
        );
        Assert(shards.Length > 0, "The system folder has Commit receipts.");
        foreach (string shard in shards)
            File.WriteAllText(shard, "damaged");
    }

    // The archive of a released file was committed and its old copy removed; then the Commit stopped. No record names
    // the archived copy and the receipts are damaged: it is still never removed.
    private static void RunShareMoveReleasedCopyKept(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-released-kept");
        using (fixture.Storage)
        {
            string source = DocumentPath("ReleasedKept"),
                archived = TodayArchive(fixture, source);
            QueueReleased(fixture, source, Sha256(AddSharedFile(fixture, source, "released and archived")));
            StopAfterRecords(fixture, "publication-local-finalize");
            Assert(!File.Exists(SharePath(fixture, source)), "The old copy was removed before the stop.");
            DamageReceipts(fixture);
            Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, archived)),
                "The next Commit keeps the only copy of a released file that was archived."
            );
        }
    }

    // A copy made for a move that was cancelled is removed only while the file it was copied from is still there with
    // the same content, and never while the receipts cannot be read. The Commit stops before the receipts of the copies are
    // written, or after.
    private static void RunShareMoveOrphanOnlyCopyKept(string parent)
    {
        foreach (
            string stop in new[] { "publication-prepared", "publication-evidence-verified", "receipt-section-written" }
        )
        foreach (bool damaged in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(
                parent,
                "share-move-orphan-kept-" + stop.Split('-').Last() + (damaged ? "-receipts" : "")
            );
            using (fixture.Storage)
            {
                CommitDocument(fixture, "OrphanOther");
                string gone = DocumentPath("OrphanGone"),
                    same = DocumentPath("OrphanSame");
                foreach (string source in new[] { gone, same })
                    QueueReleased(fixture, source, Sha256(AddSharedFile(fixture, source, "orphan " + source)));
                StopCommit(fixture, stop);
                Assert(ArchiveFiles(fixture).Length == 2, "The stopped Commit made both copies.");
                foreach (string source in new[] { gone, same })
                    Queue(fixture, TodayArchive(fixture, source), source, "relabel", null);
                File.Delete(SharePath(fixture, gone));
                if (damaged)
                    DamageReceipts(fixture);
                Publish(fixture);
                Assert(
                    File.Exists(SharePath(fixture, TodayArchive(fixture, gone)))
                        && File.Exists(SharePath(fixture, same))
                        && File.Exists(SharePath(fixture, TodayArchive(fixture, same))) == damaged,
                    "Only a copy whose source still holds the same file is removed ("
                        + stop
                        + "): "
                        + String.Join(", ", ArchiveFiles(fixture))
                );
            }
        }
    }

    // One held copy of the local evidence map per batch request of queued moves (PortableSpeedHelpers.cs,
    // HeldEvidenceMap): what a batch reads from the map's file, and that nothing else about it changes.
    private static void RunHeldEvidenceMap(string parent)
    {
        RunHeldMapReadBudget(parent);
        RunHeldMapSameAsSingly(parent);
        RunHeldMapFileChanged(parent);
        RunHeldMapWriteStopped(parent);
        RunHeldMapCopy(parent);
        RunHeldMapInRun(parent);
    }

    // Committed Documents, one for each tag, published by one Commit. Returns their paths.
    private static string[] HeldDocuments(MoveFixture fixture, params string[] tags)
    {
        foreach (string tag in tags)
            AddLocalDocument(fixture, tag);
        Publish(fixture);
        return tags.Select(DocumentPath).ToArray();
    }

    private static Dictionary<string, object> HeldItem(params string[] pairs)
    {
        var item = new Dictionary<string, object>();
        for (int index = 0; index < pairs.Length; index += 2)
            item[pairs[index]] = pairs[index + 1];
        return item;
    }

    // Opens the hold a batch opens, for calls a batch route cannot make.
    private static IDisposable HoldMap(PortableStorage storage)
    {
        return (IDisposable)
            typeof(PortableStorage)
                .GetNestedType("HeldEvidenceMap", BindingFlags.NonPublic)
                .GetMethod("Open", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { storage });
    }

    // The number of reads of the map from its file that action makes.
    private static int MapFileReads(Action action)
    {
        return FolderLinkCounts(action)[0];
    }

    // Sends items as one batch of route ("organize", "normalize" or "evidence"). Returns each item's outcome as text,
    // the result or "error: " and the message, and in reads[0] the number of reads of the map from its file.
    private static string[] HeldBatch(
        MoveFixture fixture,
        string route,
        int[] reads,
        Func<bool> lease,
        IEnumerable<Dictionary<string, object>> items
    )
    {
        PortableStorage storage = fixture.Storage;
        string id = fixture.SystemId,
            response = null;
        byte[] body = Encoding.UTF8.GetBytes(Json.Serialize(items.Cast<object>().ToArray()));
        reads[0] = MapFileReads(() =>
            response =
                route == "organize" ? storage.OrganizeEvidenceBatch(id, body, lease)
                : route == "normalize" ? storage.NormalizeEvidenceFilenameBatch(id, body, lease)
                : storage.EvidenceActionBatch(id, body, lease)
        );
        return ((object[])Json.DeserializeObject(response))
            .Cast<Dictionary<string, object>>()
            .Select(outcome =>
                Equals(outcome["ok"], true) ? Json.Serialize(outcome["result"]) : "error: " + outcome["error"]
            )
            .ToArray();
    }

    // The same item through its own route, outside a batch and so without a held copy.
    private static string HeldSingle(MoveFixture fixture, string route, Dictionary<string, object> item)
    {
        PortableStorage storage = fixture.Storage;
        string id = fixture.SystemId,
            path = (string)item["path"],
            action = route == "evidence" ? (string)item["action"] : route;
        try
        {
            return Json.Serialize(
                Json.DeserializeObject(
                    action == "organize" ? storage.OrganizeEvidence(id, path, (string)item["folder"])
                    : action == "normalize" ? storage.NormalizeEvidenceFilename(id, path, (string)item["filename"])
                    : action == "archive" ? storage.ArchiveEvidence(id, path, "")
                    : action == "rework" ? storage.MoveEvidenceToRework(id, path)
                    : (string)InvokePrivate(storage, "ConfirmMove", id, path)
                )
            );
        }
        catch (Exception error)
        {
            return "error: " + error.Message;
        }
    }

    // text without what differs between two systems set up alike: the system's name, the times, and each move id and
    // hash, which become numbers in the order they first appear.
    private static string HeldMask(MoveFixture fixture, string text)
    {
        var seen = new List<string>();
        text = Regex.Replace(text.Replace(fixture.SystemId, "SYSTEM"), @"\d{4}-\d{2}-\d{2}T[0-9:.]+Z", "TIME");
        text = Regex.Replace(text, "Ticks\":[0-9]+", "Ticks\":TICKS");
        return Regex.Replace(
            text,
            "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{64}",
            match =>
            {
                if (!seen.Contains(match.Value))
                    seen.Add(match.Value);
                return "#" + seen.IndexOf(match.Value);
            }
        );
    }

    private static string HeldMaskedMap(MoveFixture fixture)
    {
        return HeldMask(fixture, Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)));
    }

    private static string HeldTrainingName(string tag)
    {
        return "Sample_" + tag + "_(GOV)_DTA_Training_03JAN2026.pdf.zip";
    }

    // Batches of ten first-time organizes, renames and archives read the map from its file once for each item, where
    // each item alone reads it up to four times, and a batch that writes nothing reads it once.
    private static void RunHeldMapReadBudget(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "held-map-budget");
        using (fixture.Storage)
        {
            string[] tags = Enumerable.Range(0, 20).Select(index => "Budget" + index).ToArray(),
                sources = HeldDocuments(fixture, tags);
            var reads = new int[4];
            var counts = new int[1];
            Func<bool> lease = () => true;
            string[] organized = HeldBatch(
                fixture,
                "organize",
                counts,
                lease,
                sources.Take(10).Select(path => HeldItem("path", path, "folder", "DTA Training"))
            );
            reads[0] = counts[0];
            string[] renamed = HeldBatch(
                fixture,
                "normalize",
                counts,
                lease,
                sources.Skip(10).Select(path => HeldItem("path", path, "filename", "Renamed_" + Path.GetFileName(path)))
            );
            reads[1] = counts[0];
            string[] archived = HeldBatch(
                fixture,
                "evidence",
                counts,
                lease,
                organized.Select(result => HeldItem("action", "archive", "path", (string)Decode(result)["organized"]))
            );
            reads[2] = counts[0];
            string[] confirmed = HeldBatch(
                fixture,
                "evidence",
                counts,
                lease,
                archived.Select(result =>
                    HeldItem("action", "confirm-move", "path", (string)Decode(result)["archived"])
                )
            );
            reads[3] = counts[0];
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                organized.Concat(renamed).Concat(archived).All(result => Equals(Decode(result)["queued"], true))
                    && confirmed.Length == 10
                    && confirmed.All(result => Equals(Decode(result)["confirmed"], true))
                    && LedgerCount(map) == 20
                    && map.Values.Count(entry => MapText(entry, "shareMoveAction") == "archive") == 10,
                "The batches queue twenty moves: " + String.Join(" ", organized.Concat(renamed).Concat(archived))
            );
            Assert(
                reads[0] == 10 && reads[1] == 10 && reads[2] == 10 && reads[3] == 1,
                "A batch reads the map from its file once for each item that writes it, and once when none does: "
                    + String.Join(",", reads)
            );
        }
    }

    // An item as a Full Rescan run sends it (PortableShareMovesRun.cs).
    private static Dictionary<string, object> HeldRunItem(params string[] pairs)
    {
        Dictionary<string, object> item = HeldItem(pairs);
        item["fullRescanRun"] = true;
        return item;
    }

    // The moves of a Full Rescan run (local-first PR 9e) go through the same batches: with the lookup of the new name,
    // the hold of the run and the archive that drops the file from the records, each item still reads the map from its
    // file once. Then a Rework of a held move that is refused: it takes the hold out of its own copy of the map before
    // the refusal, and the item after it in the batch, which gets its copy from the held one and writes the map, leaves
    // the hold in the file.
    private static void RunHeldMapInRun(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "held-map-run");
        using (fixture.Storage)
        {
            string[] tags = Enumerable.Range(0, 20).Select(index => "InRun" + index).ToArray(),
                sources = HeldDocuments(fixture, tags);
            fixture.Storage.RunSyncPipeline(fixture.SystemId, "held-map-run", true, null, false);
            string before = ShareSnapshot(fixture);
            var reads = new int[4];
            var counts = new int[1];
            Func<bool> lease = () => true;
            string[] organized = HeldBatch(
                fixture,
                "organize",
                counts,
                lease,
                sources.Take(10).Select(path => HeldRunItem("path", path, "folder", "DTA Training"))
            );
            reads[0] = counts[0];
            string[] renamed = HeldBatch(
                fixture,
                "normalize",
                counts,
                lease,
                sources
                    .Skip(10)
                    .Select(path => HeldRunItem("path", path, "filename", "Renamed_" + Path.GetFileName(path)))
            );
            reads[1] = counts[0];
            var queued = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            string[] archived = HeldBatch(
                fixture,
                "evidence",
                counts,
                lease,
                organized.Select(result =>
                {
                    Dictionary<string, object> item = HeldRunItem(
                        "action",
                        "archive",
                        "path",
                        (string)Decode(result)["organized"]
                    );
                    item["dropFromRecords"] = true;
                    return item;
                })
            );
            reads[2] = counts[0];
            string[] confirmed = HeldBatch(
                fixture,
                "evidence",
                counts,
                lease,
                archived.Select(result =>
                    HeldItem("action", "confirm-move", "path", (string)Decode(result)["archived"])
                )
            );
            reads[3] = counts[0];
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                organized.Concat(renamed).Concat(archived).All(result => Equals(Decode(result)["queued"], true))
                    && confirmed.All(result => Equals(Decode(result)["confirmed"], true))
                    && LedgerCount(queued) == 20
                    && queued.Values.Count(entry => entry.ContainsKey(HeldField)) == 20
                    && LedgerCount(map) == 20
                    && map.Values.Count(entry => MapText(entry, "shareMoveAction") == "archive") == 10
                    && map.Values.Count(entry => entry.ContainsKey(HeldField)) == 20
                    && ShareSnapshot(fixture) == before,
                "The batches of a run queue twenty held moves and change nothing on the system folder: "
                    + String.Join(" ", organized.Concat(renamed).Concat(archived))
            );
            Assert(
                reads[0] == 10 && reads[1] == 10 && reads[2] == 10 && reads[3] == 1,
                "A batch of a run reads the map from its file once for each item that writes it: "
                    + String.Join(",", reads)
            );

            // A recorded file that is not a ZIP with one PDF: its rename in the run is held, and its Rework is refused.
            string broken = OrganizeCyber + OrganizeName("InRunBroken");
            byte[] bytes = Encoding.UTF8.GetBytes("not a ZIP");
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, broken)));
            File.WriteAllBytes(SharePath(fixture, broken), bytes);
            RecordFile(fixture, broken, Sha256(bytes));
            SaveRecords(fixture);
            string waiting = (string)
                Decode(
                    HeldBatch(
                        fixture,
                        "normalize",
                        counts,
                        lease,
                        new[] { HeldRunItem("path", broken, "filename", OrganizeName("InRunBroken2")) }
                    )[0]
                )["renamed"];
            Func<string> held = () => Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)[waiting]);
            string entryBefore = held(),
                last = (string)Decode(renamed[9])["renamed"];
            string[] outcomes = HeldBatch(
                fixture,
                "evidence",
                counts,
                lease,
                new[]
                {
                    HeldRunItem("action", "rework", "path", waiting),
                    HeldRunItem("action", "archive", "path", last),
                    HeldItem("action", "confirm-move", "path", waiting),
                }
            );
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                outcomes[0].StartsWith("error: ", StringComparison.Ordinal)
                    && Equals(Decode(outcomes[1])["queued"], true)
                    && Equals(Decode(outcomes[2])["confirmed"], true)
                    && entryBefore.Contains("\"" + HeldField + "\"")
                    && held() == entryBefore
                    && MapText(map[waiting], "shareMoveAction") == "rename"
                    && Equals(map[waiting]["shareMoveRecordsNamedSource"], true)
                    && !map.ContainsKey(last)
                    && LedgerCount(map) == 21,
                "A refused Rework of a held move leaves its hold in the map when the next item writes it: "
                    + String.Join(" ", outcomes)
                    + " "
                    + held()
            );
            // The refused item and the archive after it share the one read; the archive's write ends the hold.
            Assert(counts[0] == 2, "The refused item costs no read of the map's file: " + counts[0]);
        }
    }

    private static string MapText(Dictionary<string, object> entry, string field)
    {
        object value;
        return entry.TryGetValue(field, out value) ? value as string : null;
    }

    // Six committed Documents, with a move waiting for three of them.
    private static MoveFixture HeldMixFixture(string parent, string systemId)
    {
        MoveFixture fixture = NewMoveFixture(parent, systemId);
        HeldDocuments(fixture, "MixQueue", "MixChain", "MixCancel", "MixClash", "MixHolder", "MixRework");
        foreach (string tag in new[] { "MixChain", "MixCancel", "MixRework" })
            fixture.Storage.OrganizeEvidence(fixture.SystemId, DocumentPath(tag), "DTA Training");
        return fixture;
    }

    // A mixed set of items gives the same answers and the same map in batches as one at a time: a new move, a move
    // chained onto a waiting one, a move turned back, a name that is taken, items that are refused, and a Rework of a
    // file whose move waits. Then a refused item between two good ones leaves no trace, though it takes the waiting
    // move out of its copy of the map before it is refused.
    private static void RunHeldMapSameAsSingly(string parent)
    {
        MoveFixture batch = HeldMixFixture(parent, "held-map-batch"),
            single = HeldMixFixture(parent, "held-map-single");
        using (batch.Storage)
        using (single.Storage)
        {
            string missing = DocumentPath("MixMissing"),
                training = OrganizeTraining + Path.GetFileName(DocumentPath("MixQueue"));
            var sets = new[]
            {
                Tuple.Create(
                    "organize",
                    new[]
                    {
                        HeldItem("path", DocumentPath("MixQueue"), "folder", "DTA Training"),
                        HeldItem("path", missing, "folder", "DTA Training"),
                        HeldItem(
                            "path",
                            OrganizeTraining + Path.GetFileName(DocumentPath("MixCancel")),
                            "folder",
                            "DoD Cyber Cert"
                        ),
                        HeldItem("path", DocumentPath("MixHolder"), "folder", "No Such Folder"),
                    }
                ),
                Tuple.Create(
                    "normalize",
                    new[]
                    {
                        HeldItem(
                            "path",
                            OrganizeTraining + Path.GetFileName(DocumentPath("MixChain")),
                            "filename",
                            HeldTrainingName("MixChained")
                        ),
                        HeldItem(
                            "path",
                            DocumentPath("MixClash"),
                            "filename",
                            Path.GetFileName(DocumentPath("MixHolder"))
                        ),
                        HeldItem("path", missing, "filename", HeldTrainingName("MixMissing")),
                    }
                ),
                Tuple.Create(
                    "evidence",
                    new[]
                    {
                        HeldItem(
                            "action",
                            "rework",
                            "path",
                            OrganizeTraining + Path.GetFileName(DocumentPath("MixRework"))
                        ),
                        HeldItem("action", "archive", "path", training),
                        HeldItem("action", "archive", "path", missing),
                        HeldItem("action", "confirm-move", "path", training),
                        HeldItem("action", "confirm-move", "path", missing),
                    }
                ),
            };
            var reads = new int[1];
            var seen = new List<string>();
            foreach (var set in sets)
            {
                string together = HeldMask(
                        batch,
                        String.Join("\n", HeldBatch(batch, set.Item1, reads, () => true, set.Item2))
                    ),
                    singly = HeldMask(
                        single,
                        String.Join("\n", set.Item2.Select(item => HeldSingle(single, set.Item1, item)))
                    );
                Assert(
                    together == singly && HeldMaskedMap(batch) == HeldMaskedMap(single),
                    "A batch of " + set.Item1 + " items answers as the items do singly:\n" + together + "\n" + singly
                );
                seen.Add(
                    reads[0]
                        + " "
                        + String.Join(
                            " ",
                            together
                                .Split('\n')
                                .Select(line =>
                                    line.StartsWith("error: ", StringComparison.Ordinal) ? "refused"
                                    : line.Contains("\"cancelled\":true") ? "cancelled"
                                    : line.Contains("\"collision\":true") ? "collision"
                                    : line.Contains("\"queued\":true") ? "queued"
                                    : line.Contains("\"reworked\":") ? "reworked"
                                    : line.Contains("\"confirmed\":true") ? "yes"
                                    : "no"
                                )
                        )
                );
            }
            // The reads are of the batches: one for each item that writes the map and one for those after the last.
            Assert(
                String.Join("; ", seen)
                    == "3 queued refused cancelled refused; 2 queued collision refused; 3 reworked queued refused yes no",
                "The mixed items are of every kind: " + String.Join("; ", seen)
            );
            string[] hashes = new[] { "HeldGoodA", "HeldGoodB", "HeldTaken" }
                .Select(tag =>
                {
                    AddSharedFile(single, DocumentPath(tag), "held " + tag);
                    return Sha256(AddSharedFile(batch, DocumentPath(tag), "held " + tag));
                })
                .ToArray();
            string goodA = DocumentPath("HeldGoodA"),
                goodB = DocumentPath("HeldGoodB"),
                taken = DocumentPath("HeldTaken"),
                refusal = null;
            foreach (MoveFixture fixture in new[] { batch, single })
                QueueReleased(fixture, taken, hashes[2]);
            int held = MapFileReads(() =>
            {
                using (HoldMap(batch.Storage))
                {
                    QueueReleased(batch, goodA, hashes[0]);
                    // This read is from the file and is held, so the refused item and the one after it get copies.
                    MoveLedgerMap(batch.Storage, batch.SystemId);
                    refusal = RefusalMessage(() =>
                        Queue(batch, TodayArchive(batch, goodA), TodayArchive(batch, taken), "archive", null)
                    );
                    QueueReleased(batch, goodB, hashes[1]);
                }
            });
            QueueReleased(single, goodA, hashes[0]);
            QueueReleased(single, goodB, hashes[1]);
            Assert(
                refusal != null && held == 2 && HeldMaskedMap(batch) == HeldMaskedMap(single),
                "A refused item between two good ones leaves the map as the good ones alone do: " + refusal + " " + held
            );
            // A hold is of one storage object: a read by another is from the file each time.
            int other = MapFileReads(() =>
            {
                using (HoldMap(batch.Storage))
                {
                    MoveLedgerMap(single.Storage, single.SystemId);
                    MoveLedgerMap(single.Storage, single.SystemId);
                    MoveLedgerMap(batch.Storage, batch.SystemId);
                    MoveLedgerMap(batch.Storage, batch.SystemId);
                }
            });
            Assert(other == 3, "Another storage object's read is never answered from a hold: " + other);
        }
    }

    // The map's file is replaced behind the launcher between two items of a batch: the next item acts on the new file.
    // After a batch, however it ended, nothing is held: a file replaced then is read.
    private static void RunHeldMapFileChanged(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "held-map-file");
        TimeSpan interval = PortableStorage.BatchLeaseRecheckInterval;
        using (fixture.Storage)
        {
            PortableStorage storage = fixture.Storage;
            string id = fixture.SystemId,
                mapPath = EvidenceMapPath(storage, id),
                source = DocumentPath("HeldFile"),
                archived = TodayArchive(fixture, source);
            var confirm = Enumerable.Repeat(HeldItem("action", "confirm-move", "path", archived), 4).ToArray();
            var reads = new int[1];
            string[] absent = File.Exists(mapPath) ? null : HeldBatch(fixture, "evidence", reads, () => true, confirm);
            Assert(
                absent != null && reads[0] == 0 && absent.All(result => Equals(Decode(result)["confirmed"], false)),
                "A map with no file is not read and not held."
            );
            QueueReleased(
                fixture,
                DocumentPath("HeldBase"),
                Sha256(AddSharedFile(fixture, DocumentPath("HeldBase"), "held base"))
            );
            byte[] without = File.ReadAllBytes(mapPath);
            QueueReleased(fixture, source, Sha256(AddSharedFile(fixture, source, "held file")));
            byte[] with = File.ReadAllBytes(mapPath);
            Func<string> twice = () =>
            {
                bool has = false;
                int count = MapFileReads(() =>
                {
                    MoveLedgerMap(storage, id);
                    has = MoveLedgerMap(storage, id).ContainsKey(archived);
                });
                return has + " " + count;
            };
            try
            {
                PortableStorage.BatchLeaseRecheckInterval = TimeSpan.Zero;
                int calls = 0;
                string[] outcomes = HeldBatch(
                    fixture,
                    "evidence",
                    reads,
                    () =>
                    {
                        if (++calls == 3)
                            File.WriteAllBytes(mapPath, without);
                        return true;
                    },
                    confirm
                );
                Assert(
                    calls == 4
                        && reads[0] == 2
                        && String.Join(" ", outcomes.Select(result => Decode(result)["confirmed"]))
                            == "True True False False",
                    "An item after the file was replaced acts on the new file: "
                        + reads[0]
                        + " "
                        + String.Join(" ", outcomes)
                );
                File.WriteAllBytes(mapPath, with);
                Assert(twice() == "True 2", "After a batch a replaced file is read, and each read is from the file.");
                string invalid = RefusalMessage(() =>
                    storage.EvidenceActionBatch(id, Encoding.UTF8.GetBytes("[{"), () => true)
                );
                File.WriteAllBytes(mapPath, without);
                Assert(
                    invalid != null && invalid.Contains("not valid JSON") && twice() == "False 2",
                    "A batch refused as invalid JSON holds nothing: " + invalid
                );
                calls = 0;
                string thrown = RefusalMessage(() =>
                    HeldBatch(
                        fixture,
                        "evidence",
                        reads,
                        () =>
                        {
                            if (++calls == 2)
                                throw new InvalidOperationException("synthetic lease failure");
                            return true;
                        },
                        confirm
                    )
                );
                File.WriteAllBytes(mapPath, with);
                Assert(
                    thrown != null && thrown.Contains("synthetic lease failure") && twice() == "True 2",
                    "A batch ended by an exception holds nothing afterwards: " + thrown
                );
            }
            finally
            {
                PortableStorage.BatchLeaseRecheckInterval = interval;
            }
        }
    }

    // The write of the map stops after the file is written, inside the second of three items: the second item fails,
    // its move is in the file, the third item reads that file and succeeds, and the launcher started again finds all
    // three. An out-of-memory error ends the batch at once and closes the hold.
    private static void RunHeldMapWriteStopped(string parent)
    {
        const string stage = "local-evidence-map-before-count";
        MoveFixture fixture = NewMoveFixture(parent, "held-map-stopped");
        TimeSpan interval = PortableStorage.BatchLeaseRecheckInterval;
        try
        {
            string id = fixture.SystemId;
            string[] sources = HeldDocuments(fixture, "Stop0", "Stop1", "Stop2", "Stop3"),
                moved = sources.Select(path => OrganizeTraining + Path.GetFileName(path)).ToArray();
            var reads = new int[1];
            int calls = 0;
            PortableStorage.BatchLeaseRecheckInterval = TimeSpan.Zero;
            string[] outcomes = HeldBatch(
                fixture,
                "organize",
                reads,
                () =>
                {
                    if (++calls == 2)
                        PortableStorage.FailAfterStageForTests = stage;
                    return true;
                },
                sources.Take(3).Select(path => HeldItem("path", path, "folder", "DTA Training"))
            );
            PortableStorage.BatchLeaseRecheckInterval = interval;
            var map = MoveLedgerMap(fixture.Storage, id);
            Assert(
                outcomes[0].Contains("\"queued\":true")
                    && outcomes[1] == "error: Injected interruption after " + stage + "."
                    && outcomes[2].Contains("\"queued\":true")
                    && reads[0] == 3
                    && LedgerCount(map) == 3
                    && moved.Take(3).All(map.ContainsKey),
                "A write that stops inside one item loses neither that item's move nor the next: "
                    + reads[0]
                    + " "
                    + String.Join(" ", outcomes)
            );
            PortableStorage.FailAfterErrorForTests = reached => new OutOfMemoryException("synthetic");
            PortableStorage.FailAfterStageForTests = stage;
            string ended = RefusalMessage(() =>
                HeldBatch(
                    fixture,
                    "organize",
                    reads,
                    () => true,
                    new[] { HeldItem("path", sources[3], "folder", "DTA Training") }
                )
            );
            PortableStorage.FailAfterErrorForTests = null;
            int after = MapFileReads(() =>
            {
                MoveLedgerMap(fixture.Storage, id);
                MoveLedgerMap(fixture.Storage, id);
            });
            Assert(
                ended != null && ended.StartsWith("OutOfMemoryException", StringComparison.Ordinal) && after == 2,
                "An out-of-memory error ends the batch and closes its hold: " + ended + " " + after
            );
            fixture.Storage.Dispose();
            fixture.Storage = new PortableStorage("DOMAIN\\" + id, Path.Combine(parent, id, "mappings.json"));
            fixture.Storage.Map(id, fixture.Shared);
            map = MoveLedgerMap(fixture.Storage, id);
            Assert(
                LedgerCount(map) == 4 && moved.All(map.ContainsKey),
                "The launcher started again finds every move: " + String.Join(", ", map.Keys)
            );
        }
        finally
        {
            PortableStorage.BatchLeaseRecheckInterval = interval;
            PortableStorage.FailAfterErrorForTests = null;
            PortableStorage.FailAfterStageForTests = null;
            fixture.Storage.Dispose();
        }
    }

    // The runtime types, comparers and order of a map as read, for comparing two reads.
    private static string HeldShape(object value)
    {
        var map = value as Dictionary<string, Dictionary<string, object>>;
        if (map != null)
            return "map "
                + ReferenceEquals(map.Comparer, StringComparer.OrdinalIgnoreCase)
                + "{"
                + String.Join(",", map.Select(pair => pair.Key + ":" + HeldShape(pair.Value)))
                + "}";
        var entry = value as Dictionary<string, object>;
        if (entry != null)
            return entry.Comparer.GetType().Name
                + "{"
                + String.Join(",", entry.Select(pair => pair.Key + ":" + HeldShape(pair.Value)))
                + "}";
        var list = value as Array;
        if (list != null)
            return value.GetType().Name + "[" + String.Join(",", list.Cast<object>().Select(HeldShape)) + "]";
        return value == null ? "null" : value.GetType().Name;
    }

    // A read answered from the held copy equals a read of the file in content, runtime types, comparers and order, for a
    // map with every kind of entry, and what a caller does to its copy reaches no later read. A map the copy cannot
    // match exactly is not held.
    private static void RunHeldMapCopy(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "held-map-copy");
        using (fixture.Storage)
        {
            PortableStorage storage = fixture.Storage;
            string id = fixture.SystemId,
                now = DateTime.UtcNow.ToString("o");
            string[] sources = HeldDocuments(fixture, "CopyMoved", "CopyReviewed", "CopyPlain");
            storage.OrganizeEvidence(id, sources[0], "DTA Training");
            storage.NormalizeEvidenceFilename(
                id,
                OrganizeTraining + Path.GetFileName(sources[0]),
                HeldTrainingName("CopyMoved")
            );
            QueueReleased(
                fixture,
                DocumentPath("CopyReleased"),
                Sha256(AddSharedFile(fixture, DocumentPath("CopyReleased"), "held copy"))
            );
            var map = MoveLedgerMap(storage, id);
            Dictionary<string, object> reviewed = map[sources[1]];
            reviewed["shareMoveReview"] = MoveReview(DocumentPath("CopyIntended"), "archive", "changed", now);
            reviewed["retireSource"] = DocumentPath("CopyOld");
            reviewed["retireAttempts"] = 2;
            reviewed["retireSha256"] = new string('a', 64);
            reviewed["oldCopies"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "retireSource", DocumentPath("CopyOlder") },
                    { "retireAttempts", 1 },
                },
                new Dictionary<string, object>
                {
                    { "shareMoveReview", MoveReview(DocumentPath("CopyLeft"), "old-copy-left", "kept", now) },
                },
            };
            InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            string moved = OrganizeTraining + HeldTrainingName("CopyMoved"),
                fromFile = Json.Serialize(MoveLedgerMap(storage, id)),
                shape = HeldShape(MoveLedgerMap(storage, id));
            Dictionary<string, Dictionary<string, object>> first = null,
                second = null,
                third = null;
            int reads = MapFileReads(() =>
            {
                using (HoldMap(storage))
                {
                    first = MoveLedgerMap(storage, id);
                    second = MoveLedgerMap(storage, id);
                    Assert(
                        Json.Serialize(second) == fromFile && HeldShape(second) == shape,
                        "A read answered from the held copy equals a read of the file:\n"
                            + HeldShape(second)
                            + "\n"
                            + shape
                    );
                    ((string[])second[moved]["aliases"])[0] = "changed";
                    ((Dictionary<string, object>)second[sources[1]]["shareMoveReview"])["reason"] = "changed";
                    ((Dictionary<string, object>)((object[])second[sources[1]]["oldCopies"])[0])["retireAttempts"] = 5;
                    ((object[])second[sources[1]]["oldCopies"])[1] = "changed";
                    second[sources[2]]["sha256"] = "changed";
                    second.Remove(moved);
                    first.Remove(sources[2]);
                    third = MoveLedgerMap(storage, id);
                }
            });
            Assert(
                reads == 1
                    && Json.Serialize(third) == fromFile
                    && HeldShape(third) == shape
                    && shape.Contains("aliases:String[]")
                    && shape.Contains("oldCopies:Object[]")
                    && shape.Contains("retireAttempts:Int32")
                    && shape.Contains("pending:Boolean")
                    && shape.StartsWith("map True{", StringComparison.Ordinal)
                    && Json.Serialize(MoveLedgerMap(storage, id)) == fromFile,
                "What a caller does to its copy of the map reaches no later read: " + reads + "\n" + HeldShape(third)
            );
            // A number that is not whole is none of the types a copy is made of, and a field an older release left on
            // an entry with no move is taken out by the read, which a copy cannot follow: neither map is held.
            foreach (string field in new[] { "heldTestNumber", "shareMoveHeld", "shareMoveUnrecorded" })
            {
                map = MoveLedgerMap(storage, id);
                map[sources[2]][field] =
                    field == "shareMoveHeld" ? "stale"
                    : field == "shareMoveUnrecorded" ? (object)true
                    : 1.5m;
                InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
                reads = MapFileReads(() =>
                {
                    using (HoldMap(storage))
                    {
                        first = MoveLedgerMap(storage, id);
                        second = MoveLedgerMap(storage, id);
                    }
                });
                Assert(
                    reads == 2
                        && Json.Serialize(first) == Json.Serialize(second)
                        && first[sources[2]].ContainsKey(field) == (field == "heldTestNumber"),
                    "A map a copy cannot match exactly is read from its file each time (" + field + "): " + reads
                );
                map = MoveLedgerMap(storage, id);
                map[sources[2]].Remove(field);
                InvokePrivate(storage, "WriteLocalEvidenceMap", id, map);
            }
            // A write drops the held copy as its first step: one that fails before it reaches the disk has dropped it.
            byte[] file = File.ReadAllBytes(EvidenceMapPath(storage, id));
            string failure = null;
            map = MoveLedgerMap(storage, id);
            map["Organizations/GOV/unwritable"] = new Dictionary<string, object>();
            reads = MapFileReads(() =>
            {
                using (HoldMap(storage))
                {
                    MoveLedgerMap(storage, id);
                    MoveLedgerMap(storage, id);
                    failure = RefusalMessage(() => InvokePrivate(storage, "WriteLocalEvidenceMap", id, map));
                    MoveLedgerMap(storage, id);
                }
            });
            Assert(
                failure != null && reads == 2 && File.ReadAllBytes(EvidenceMapPath(storage, id)).SequenceEqual(file),
                "A write that fails before it changes the file has already dropped the held copy: " + failure + reads
            );
            // A hold is of one map file. A second system of the same storage object has a map of the same length and
            // write time with one hash that differs: its read is from its own file, and so is the first system's next.
            string otherId = "held-map-copy-other",
                otherShare = Path.Combine(parent, otherId + "-share"),
                otherHash = new string('b', 64);
            Directory.CreateDirectory(otherShare);
            Assert(
                storage.MapForFullSession(otherId, otherShare, otherId + "-session"),
                "The second system is mapped."
            );
            storage.PublishWorkspace(otherId, ChangedEvidenceRequest());
            map = MoveLedgerMap(storage, id);
            map[sources[2]]["sha256"] = otherHash;
            InvokePrivate(storage, "WriteLocalEvidenceMap", otherId, map);
            var mapFile = new FileInfo(EvidenceMapPath(storage, id));
            var otherFile = new FileInfo(EvidenceMapPath(storage, otherId));
            File.SetLastWriteTimeUtc(otherFile.FullName, mapFile.LastWriteTimeUtc);
            otherFile.Refresh();
            reads = MapFileReads(() =>
            {
                using (HoldMap(storage))
                {
                    first = MoveLedgerMap(storage, id);
                    second = MoveLedgerMap(storage, otherId);
                    third = MoveLedgerMap(storage, id);
                }
            });
            Assert(
                reads == 3
                    && mapFile.Length == otherFile.Length
                    && mapFile.LastWriteTimeUtc == otherFile.LastWriteTimeUtc
                    && (string)second[sources[2]]["sha256"] == otherHash
                    && Json.Serialize(first) == fromFile
                    && Json.Serialize(third) == fromFile,
                "Another system's map is never answered from a hold: "
                    + reads
                    + " "
                    + (mapFile.Length - otherFile.Length)
                    + " "
                    + second[sources[2]]["sha256"]
            );
        }
    }
}
