using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// The move ledger (local-first PR 8a): a queued move of a committed Document changes only the local evidence map, reads
// see the logical state, Read-Only never reads the local copy, a Full Rescan is refused at run start while moves wait,
// and Commit refuses while ledger entries exist (this release cannot apply them). All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static Dictionary<string, Dictionary<string, object>> MoveLedgerMap(
        PortableStorage storage,
        string systemId
    )
    {
        return (Dictionary<string, Dictionary<string, object>>)InvokePrivate(storage, "ReadLocalEvidenceMap", systemId);
    }

    private static string QueueMove(
        PortableStorage storage,
        string systemId,
        string source,
        string destination,
        string action,
        string bucket,
        string sha256,
        bool recordsNamedSource
    )
    {
        return (string)InvokePrivate(
            storage,
            "QueueShareMove",
            systemId,
            source,
            destination,
            action,
            bucket,
            sha256,
            recordsNamedSource
        );
    }

    private static string EvidenceMapPath(PortableStorage storage, string systemId)
    {
        return (string)InvokePrivate(
            storage,
            "SystemFile",
            storage.LocalWorkspacePath(systemId),
            "workspace-evidence.json"
        );
    }

    private static int EvidenceMapVersion(PortableStorage storage, string systemId)
    {
        string text = (string)InvokePrivate(
            storage,
            "ReadProtectedLocalJson",
            EvidenceMapPath(storage, systemId),
            "workspace-evidence",
            100L * 1024 * 1024
        );
        return Convert.ToInt32(((Dictionary<string, object>)Json.DeserializeObject(text))["version"]);
    }

    private static Dictionary<string, object> Decode(string text)
    {
        return (Dictionary<string, object>)Json.DeserializeObject(text);
    }

    private static string[] Strings(object value)
    {
        return value == null ? new string[0] : ((IEnumerable)value).Cast<object>().Select(Convert.ToString).ToArray();
    }

    private static string RefusalMessage(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception error)
        {
            return error.GetType().Name + ": " + error.Message;
        }
    }

    private static int LedgerCount(Dictionary<string, Dictionary<string, object>> map)
    {
        return map.Values.Count(item => item.ContainsKey("shareSource"));
    }

    // Writes the map with one entry changed, reads it back and restores it. Returns the read's refusal, or null.
    private static string MapEntryRejection(
        PortableStorage storage,
        string systemId,
        string key,
        Action<Dictionary<string, object>> change
    )
    {
        string mapPath = EvidenceMapPath(storage, systemId),
            mapText =
                (string)InvokePrivate(
                    storage,
                    "ReadProtectedLocalJson",
                    mapPath,
                    "workspace-evidence",
                    100L * 1024 * 1024
                );
        var map = MoveLedgerMap(storage, systemId);
        change(map[key]);
        InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, map);
        string failure = RefusalMessage(() => MoveLedgerMap(storage, systemId));
        InvokePrivate(storage, "WriteProtectedLocalJson", mapPath, "workspace-evidence", mapText);
        InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, MoveLedgerMap(storage, systemId));
        return failure;
    }

    private static Dictionary<string, object> MoveReview(string intended, string action, string reason, string atUtc)
    {
        return new Dictionary<string, object>
        {
            { "intended", intended },
            { "action", action },
            { "reason", reason },
            { "atUtc", atUtc },
        };
    }

    private static int WaitingMoveStatus(PortableStorage storage, string systemId, out bool evidenceWorkPending)
    {
        Dictionary<string, object> status = Decode(
            storage.WorkspaceStatus(systemId, Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}"))
        );
        evidenceWorkPending = Equals(status["evidenceWorkPending"], true);
        return Convert.ToInt32(status["pendingMoveCount"]);
    }

    internal static void RunShareMoveLedger(string parent)
    {
        const string name = "Sample_Pat_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf";
        byte[] pdf = TaggedPdf("share move ledger");
        string canonical = "Organizations/GOV/GOV DoD Cyber Cert/" + name,
            source = canonical + ".zip",
            systemId = "share-move-ledger",
            today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            archived = "Organizations/GOV/GOV Archive/" + today + "/" + name + ".zip",
            shared;
        using (PortableStorage storage = ChangedEvidenceStorage(parent, systemId, out shared))
        {
            string organizationRoot = Path.Combine(storage.LocalWorkspacePath(systemId), "Organizations", "GOV"),
                completeZip = Path.Combine(organizationRoot, "GOV Complete", name + ".zip"),
                sharedSource = Path.Combine(shared, source.Replace('/', Path.DirectorySeparatorChar)),
                sharedArchived = Path.Combine(shared, archived.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllBytes(Path.Combine(organizationRoot, name), pdf);
            storage.OrganizeEvidence(systemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
            storage.CompressEvidence(systemId, canonical);
            var artifact = new Dictionary<string, object>
            {
                { "kind", "DoD Cyber Cert" },
                { "filename", name + ".zip" },
                { "path", source },
                { "sha256", Sha256(File.ReadAllBytes(LocalEvidenceFile(storage, systemId, source))) },
            };
            storage.PublishWorkspace(systemId, ChangedEvidenceRequest(artifact));
            byte[] committed = File.ReadAllBytes(sharedSource);
            Assert(
                File.Exists(completeZip) && File.ReadAllBytes(completeZip).SequenceEqual(committed),
                "The ledger fixture needs a committed Document with the same bytes in Complete and in the system folder."
            );
            Assert(
                EvidenceMapVersion(storage, systemId) == 1,
                "With no ledger entry the evidence map stays version 1."
            );

            // Queue, then the same move again from P and from Q, through the helper and the archive route.
            ShareTouchProbe.Start();
            string queued = QueueMove(storage, systemId, source, archived, "archive", today, null, true),
                again = QueueMove(storage, systemId, source, null, "archive", null, null, true);
            Dictionary<string, object> viaSource = Decode(storage.ArchiveEvidence(systemId, source)),
                viaKey = Decode(storage.ArchiveEvidence(systemId, archived));
            string[] touches = ShareTouchProbe.Stop(shared);
            Assert(
                queued == archived
                    && again == archived
                    && (string)viaSource["archived"] == archived
                    && (string)viaKey["archived"] == archived
                    && Equals(viaSource["queued"], true),
                "The same archive queued again from P or Q returns the same Q."
            );
            Assert(
                touches.Length == 0,
                "Queueing a move and repeating it makes no system-folder operation: " + String.Join(", ", touches)
            );
            var map = MoveLedgerMap(storage, systemId);
            Dictionary<string, object> entry = map[archived];
            Assert(
                LedgerCount(map) == 1
                    && !map.ContainsKey(source)
                    && (string)entry["shareSource"] == source
                    && Strings(entry["aliases"]).Contains(source)
                    && (string)entry["shareMoveSha256"] == (string)entry["publishedSha256"]
                    && (string)entry["shareMoveBucket"] == today
                    && !map.Values.Any(item => Equals(item["pending"], true))
                    && File.Exists(sharedSource)
                    && !File.Exists(sharedArchived)
                    && EvidenceMapVersion(storage, systemId) == 2,
                "One ledger entry keyed at Q holds P, the map is version 2 and the system folder is unchanged."
            );

            // Reads: Q and P read the verified local copy, with the system-folder file locked against any read.
            Func<string, string> lockedRead = relative =>
            {
                using (new FileStream(sharedSource, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    try
                    {
                        return storage.ReadRelativeFile(systemId, relative).SequenceEqual(committed)
                            ? null
                            : "different bytes";
                    }
                    catch (Exception error)
                    {
                        return error.GetType().Name + ": " + error.Message;
                    }
                }
            };
            string failure = lockedRead(archived);
            Assert(failure == null, "Q reads the verified local copy while its move waits: " + failure);
            failure = lockedRead(source);
            Assert(failure == null, "The old name P reads the same bytes: " + failure);
            Assert(
                storage.EvidenceExists(systemId, archived).Contains("\"exists\":true"),
                "evidence-exists finds Q while its move waits."
            );
            File.Move(completeZip, completeZip + ".away");
            try
            {
                Assert(
                    storage.ReadRelativeFile(systemId, archived).SequenceEqual(committed),
                    "Without the local copy, Q reads the system-folder file still at P."
                );
            }
            finally
            {
                File.Move(completeZip + ".away", completeZip);
            }
            Assert(
                String.Equals(
                    storage.EvidenceLocation(systemId, archived),
                    Path.GetFullPath(sharedSource),
                    StringComparison.OrdinalIgnoreCase
                )
                    && (string)Decode(storage.EvidenceLocationResult(systemId, archived))["movesAtCommit"] == archived,
                "Open File Location shows P, where the file is until Commit, and names Q."
            );

            bool workPending;
            Assert(
                WaitingMoveStatus(storage, systemId, out workPending) == 1 && workPending,
                "The local status reports the waiting move as evidence work."
            );

            // Rework refuses a file whose archive waits, on Q and on P, as it refuses any archived file, and inside a
            // Full Rescan run any file whose move waits (RefuseWaitingShareMove); Normalize refuses the archived
            // name. None changes anything. A relabel of a waiting archive is chained instead
            // (PortableShareMovesArchiveCasesTests.cs), and so is Rework of a file with any other waiting move
            // (PortableShareMovesReworkTests.cs).
            const string archivedRefusal =
                "InvalidDataException: Only active evidence or REWORK-marked evidence can be normalized.";
            string otherName = "Sample_Pat_Other_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                entryBefore = Json.Serialize(MoveLedgerMap(storage, systemId)[archived]);
            string[] waitingRefusals = new[] { archived, source }
                .SelectMany(target =>
                    new[]
                    {
                        RefusalMessage(() => storage.NormalizeEvidenceFilename(systemId, target, otherName)),
                        RefusalMessage(() => storage.MoveEvidenceToRework(systemId, target)),
                        RefusalMessage(() => storage.MoveEvidenceToRework(systemId, target, true)),
                    }
                )
                .ToArray();
            Assert(
                waitingRefusals.SequenceEqual(
                    new[]
                    {
                        archivedRefusal,
                        ReworkArchivedRefusal,
                        ReworkWaitingRefusal,
                        archivedRefusal,
                        ReworkArchivedRefusal,
                        ReworkWaitingRefusal,
                    }
                )
                    && File.ReadAllBytes(sharedSource).SequenceEqual(committed)
                    && Json.Serialize(MoveLedgerMap(storage, systemId)[archived]) == entryBefore,
                "Normalize and Rework refuse the archived name, and Rework in a run a file whose move waits: "
                    + String.Join(" | ", waitingRefusals)
            );

            // A Full Rescan is refused when a run starts; scan?full=1 and locations?full=1 inside a run are not, and list
            // the waiting move as done (PortableShareMovesListingTests.cs).
            const string refusal = "InvalidDataException: Commit the 1 waiting file move before a Full Rescan.";
            string[] refusals =
            {
                RefusalMessage(() => storage.RunSyncPipeline(systemId, "ledger-rules", true, null, false)),
                RefusalMessage(() => storage.ProcessReworkRetention(systemId, "ledger-rules", true)),
                RefusalMessage(() => storage.RestoreActiveEvidence(systemId, Encoding.UTF8.GetBytes("{\"items\":[]}"))),
            };
            Assert(
                refusals.All(message => message == refusal),
                "Every Full Rescan start is refused while a move waits: " + String.Join(" | ", refusals)
            );
            failure =
                RefusalMessage(() => storage.ListEvidenceLocations(systemId, null, true))
                ?? RefusalMessage(() => storage.ScanWithJournal(systemId, "ledger-rules", true));
            Assert(failure == null, "Listing the system folder inside a Full Rescan run is not refused: " + failure);

            // A status record without the move counts (an older release saved records next to this map) does not
            // hide the waiting move: the count is read from the map.
            string statePath = (string)InvokePrivate(
                storage,
                "LocalWorkspaceStatePath",
                storage.LocalWorkspacePath(systemId)
            );
            Dictionary<string, object> stateRecord = Decode(
                (string)InvokePrivate(storage, "ReadProtectedLocalJson", statePath, "workspace-state", 1024L * 1024)
            );
            foreach (string field in new[] { "pendingMoveCount", "moveReviewCount", "retirePendingCount" })
                stateRecord.Remove(field);
            InvokePrivate(
                storage,
                "WriteProtectedLocalJson",
                statePath,
                "workspace-state",
                Json.Serialize(stateRecord)
            );
            int countFromMap = WaitingMoveStatus(storage, systemId, out workPending);
            Assert(
                countFromMap == 1
                    && workPending
                    && (int)InvokePrivate(storage, "PendingShareMoveCount", systemId) == 1
                    && RefusalMessage(() => storage.ProcessReworkRetention(systemId, "ledger-rules", true)) == refusal,
                "A status record without move counts still reports the move and refuses a Full Rescan."
            );
            InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, MoveLedgerMap(storage, systemId));

            // Map validation: every malformed ledger field is an invalid map, never a FormatException.
            string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var rejections = new Dictionary<string, string>
            {
                {
                    "bucket on a relabel",
                    MapEntryRejection(storage, systemId, archived, e => e["shareMoveAction"] = "relabel")
                },
                {
                    "unknown bucket",
                    MapEntryRejection(storage, systemId, archived, e => e["shareMoveBucket"] = "Elsewhere")
                },
                {
                    "bad request time",
                    MapEntryRejection(storage, systemId, archived, e => e["shareMoveRequestedUtc"] = "soon")
                },
                {
                    "fields without source",
                    MapEntryRejection(storage, systemId, archived, e => e.Remove("shareSource"))
                },
                {
                    "source equals key",
                    MapEntryRejection(storage, systemId, archived, e => e["shareSource"] = archived)
                },
                {
                    "text flag",
                    MapEntryRejection(storage, systemId, archived, e => e["shareMoveRecordsNamedSource"] = "yes")
                },
                {
                    "text move-only flag",
                    MapEntryRejection(storage, systemId, archived, e => e["shareMoveOnly"] = "maybe")
                },
                {
                    "text attempts",
                    MapEntryRejection(
                        storage,
                        systemId,
                        archived,
                        e =>
                        {
                            e["retireSource"] = source + ".old.zip";
                            e["retireAttempts"] = "two";
                        }
                    )
                },
                {
                    "attempts without old copy",
                    MapEntryRejection(storage, systemId, archived, e => e["retireAttempts"] = 1)
                },
                {
                    "review action",
                    MapEntryRejection(
                        storage,
                        systemId,
                        archived,
                        e => e["shareMoveReview"] = MoveReview(source, "delete", "missing on the system folder", now)
                    )
                },
                {
                    "review reason length",
                    MapEntryRejection(
                        storage,
                        systemId,
                        archived,
                        e => e["shareMoveReview"] = MoveReview(source, "archive", new string('r', 501), now)
                    )
                },
                {
                    "review time",
                    MapEntryRejection(
                        storage,
                        systemId,
                        archived,
                        e =>
                            e["shareMoveReview"] = MoveReview(
                                source,
                                "archive",
                                "missing on the system folder",
                                "later"
                            )
                    )
                },
            };
            string[] accepted = rejections
                .Where(pair =>
                    pair.Value == null || !pair.Value.StartsWith("InvalidDataException: A local evidence-map")
                )
                .Select(pair => pair.Key + ": " + (pair.Value ?? "accepted"))
                .ToArray();
            Assert(
                accepted.Length == 0,
                "Malformed ledger fields are refused as an invalid map: " + String.Join(" | ", accepted)
            );
            failure = MapEntryRejection(
                storage,
                systemId,
                archived,
                e => e["shareMoveReview"] = MoveReview(source, "old-copy-left", "old copy left in place", now)
            );
            Assert(failure == null, "A well-formed review entry is accepted: " + failure);

            // Commit with waiting moves is covered in PortableShareMovesCommitTests.cs.

            // Chain P -> Q -> R, then move back to P, which cancels the move.
            string relabeled =
                    "Organizations/GOV/GOV DoD Cyber Cert/Sample_Pat_Renamed_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                chained = QueueMove(storage, systemId, archived, relabeled, "relabel", null, null, true);
            map = MoveLedgerMap(storage, systemId);
            entry = map[relabeled];
            Assert(
                chained == relabeled
                    && LedgerCount(map) == 1
                    && !map.ContainsKey(archived)
                    && (string)entry["shareSource"] == source
                    && Strings(entry["aliases"]).Contains(source)
                    && Strings(entry["aliases"]).Contains(archived)
                    && (string)entry["shareMoveAction"] == "relabel"
                    && !entry.ContainsKey("shareMoveBucket"),
                "A chained move leaves one entry R that still moves from P."
            );
            string back = QueueMove(storage, systemId, relabeled, source, "relabel", null, null, true);
            map = MoveLedgerMap(storage, systemId);
            entry = map[source];
            Assert(
                back == source
                    && LedgerCount(map) == 0
                    && !entry.ContainsKey("shareSource")
                    && entry.ContainsKey("publishedSha256")
                    && EvidenceMapVersion(storage, systemId) == 1
                    && WaitingMoveStatus(storage, systemId, out workPending) == 0,
                "A move back to P cancels the move and the map returns to version 1."
            );
            failure = lockedRead(source);
            Assert(failure == null, "After the cancel, P reads its committed local copy again: " + failure);

            // A write route on an old name of a committed Document never gets its local copy: archived is still an
            // alias of the entry at P, and the Complete copy exists.
            failure = RefusalMessage(() => storage.EvidenceLocation(systemId, archived));
            Assert(
                Strings(MoveLedgerMap(storage, systemId)[source]["aliases"]).Contains(archived)
                    && File.Exists(completeZip)
                    && failure != null
                    && failure.StartsWith("FileNotFoundException"),
                "Write resolution of a committed alias does not return the local copy: " + (failure ?? "resolved")
            );

            // With every other kind of evidence work clear, one waiting move alone is evidence work.
            object review = InvokePrivate(
                storage,
                "BeginLocalWorkspaceReview",
                systemId,
                storage.LocalWorkspacePath(systemId)
            );
            InvokePrivate(storage, "CompleteLocalWorkspaceReview", review);
            int noMove = WaitingMoveStatus(storage, systemId, out workPending);
            bool pendingWithoutMove = workPending;
            QueueMove(storage, systemId, source, archived, "archive", today, null, true);
            int oneMove = WaitingMoveStatus(storage, systemId, out workPending);
            bool pendingWithMove = workPending;
            QueueMove(storage, systemId, archived, source, "archive", null, null, true);
            int cancelled = WaitingMoveStatus(storage, systemId, out workPending);
            Assert(
                noMove == 0 && !pendingWithoutMove && oneMove == 1 && pendingWithMove && cancelled == 0 && !workPending,
                "A waiting move alone makes evidence work pending, and its cancel clears it."
            );

            // The Organize route moves a file back to P's folder: the move is cancelled, not a clash with itself.
            string organizedAway = "Organizations/GOV/GOV User Agreement/" + name + ".zip";
            QueueMove(storage, systemId, source, organizedAway, "organize", null, null, true);
            // Asked again from P while the move waits: nothing moved yet, so the answer says queued (at Commit).
            Dictionary<string, object> organizedAgain = Decode(
                storage.OrganizeEvidence(systemId, source, "User Agreement")
            );
            Assert(
                (string)organizedAgain["organized"] == organizedAway
                    && Equals(organizedAgain["alreadyCompleted"], true)
                    && Equals(organizedAgain["queued"], true),
                "An organize asked again while its move waits is answered as queued: " + Json.Serialize(organizedAgain)
            );
            Dictionary<string, object> organizedBack = Decode(
                storage.OrganizeEvidence(systemId, organizedAway, "DoD Cyber Cert")
            );
            map = MoveLedgerMap(storage, systemId);
            Assert(
                (string)organizedBack["organized"] == source
                    && Equals(organizedBack["cancelled"], true)
                    && Equals(organizedBack["queued"], true)
                    && !organizedBack.ContainsKey("collision")
                    && LedgerCount(map) == 0
                    && map.ContainsKey(source)
                    && !map.ContainsKey(organizedAway)
                    && !map[source].ContainsKey("shareSource"),
                "Organize back to P's folder cancels the move: " + Json.Serialize(organizedBack)
            );

            // A newer map version is refused, as an older launcher refuses version 2, one from before PR 9b version 3
            // (a waiting rework, PortableShareMovesReworkTests.cs), and one from before PR 9d version 4 (a held move,
            // PortableSyncRunTests.cs).
            string mapPath = EvidenceMapPath(storage, systemId),
                mapText =
                    (string)InvokePrivate(
                        storage,
                        "ReadProtectedLocalJson",
                        mapPath,
                        "workspace-evidence",
                        100L * 1024 * 1024
                    );
            InvokePrivate(
                storage,
                "WriteProtectedLocalJson",
                mapPath,
                "workspace-evidence",
                "{\"version\":5,\"items\":[]}"
            );
            failure = RefusalMessage(() => MoveLedgerMap(storage, systemId));
            InvokePrivate(storage, "WriteProtectedLocalJson", mapPath, "workspace-evidence", mapText);
            Assert(
                failure == "InvalidDataException: The local evidence map version is unsupported.",
                "A map version this launcher does not know is refused: " + failure
            );

            // An old copy waiting to be removed (retireSource) is not a waiting move and never blocks a Full Rescan.
            map = MoveLedgerMap(storage, systemId);
            map[source]["retireSource"] =
                "Organizations/GOV/GOV DoD Cyber Cert/Sample_Pat_Old_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
            InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, map);
            Assert(
                WaitingMoveStatus(storage, systemId, out workPending) == 0
                    && (int)InvokePrivate(storage, "PendingShareMoveCount", systemId) == 0
                    && EvidenceMapVersion(storage, systemId) == 2
                    && RefusalMessage(() => storage.ProcessReworkRetention(systemId, "ledger-rules", true)) == null,
                "An old copy waiting to be removed is not counted as a waiting move and does not block a Full Rescan."
            );
            map = MoveLedgerMap(storage, systemId);
            map[source].Remove("retireSource");
            InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, map);

            // Move-only entries: two Documents with the same filename and no local copy.
            string sameName = "Sample_Same_(GOV)_DoD_Cyber_Cert_05JAN2026.pdf.zip",
                sameA = "Organizations/GOV/GOV SAAR/" + sameName,
                sameB = "Organizations/GOV/GOV User Agreement/" + sameName,
                archiveA = "Organizations/GOV/GOV Archive/" + today + "/" + sameName,
                archiveB =
                    "Organizations/GOV/GOV Archive/" + today + "/Sample_Same_(GOV)_DoD_Cyber_Cert_05JAN2026_1.pdf.zip";
            byte[] sameBytes = TaggedPdf("move only");
            Directory.CreateDirectory(Path.Combine(shared, "Organizations", "GOV", "GOV SAAR"));
            File.WriteAllBytes(Path.Combine(shared, "Organizations", "GOV", "GOV SAAR", sameName), sameBytes);
            ShareTouchProbe.Start();
            QueueMove(storage, systemId, sameA, archiveA, "archive", today, Sha256(sameBytes), false);
            QueueMove(storage, systemId, sameB, archiveB, "archive", today, new string('b', 64), false);
            touches = ShareTouchProbe.Stop(shared);
            map = MoveLedgerMap(storage, systemId);
            Dictionary<string, object> onlyA = map[archiveA],
                onlyB = map[archiveB];
            var aliasesByLocalPath = (IDictionary)InvokePrivate(storage, "LocalEvidenceAliases", systemId);
            Assert(
                touches.Length == 0
                    && Equals(onlyA["shareMoveOnly"], true)
                    && Equals(onlyB["shareMoveOnly"], true)
                    && !onlyA.ContainsKey("publishedSha256")
                    && (string)onlyA["sha256"] == Sha256(sameBytes)
                    && Equals(onlyA["shareMoveRecordsNamedSource"], false)
                    && (string)onlyA["localPath"] != (string)onlyB["localPath"]
                    && ((string)onlyA["localPath"]).StartsWith("Organizations/GOV/GOV Complete/.moves/")
                    && !aliasesByLocalPath.Keys.Cast<object>().Any(key => Convert.ToString(key).Contains("/.moves/")),
                "Move-only entries pass map validation, use distinct sentinels and stay out of the localPath lookup."
            );
            Assert(
                storage.ReadRelativeFile(systemId, archiveA).SequenceEqual(sameBytes),
                "A move-only Q reads the system-folder file still at P."
            );
            failure = RefusalMessage(() =>
                QueueMove(
                    storage,
                    systemId,
                    "Organizations/GOV/GOV SAAR/No_Hash.pdf.zip",
                    archiveA + ".x.pdf.zip",
                    "archive",
                    today,
                    null,
                    false
                )
            );
            Assert(
                failure != null && failure.Contains("expected SHA-256"),
                "A move with no expected hash is refused: " + failure
            );
            Assert(
                QueueMove(storage, systemId, archiveA, sameA, "archive", today, null, false) == sameA
                    && QueueMove(storage, systemId, archiveB, sameB, "archive", today, null, false) == sameB
                    && LedgerCount(MoveLedgerMap(storage, systemId)) == 0,
                "Moving a move-only entry back to P drops it."
            );

            // Archive and Organize on Q and on its old name P give one ledger entry and no pending entry; an archive
            // name held by another waiting move's source makes the archive take the next _N name.
            string looseName = "Sample_Lee_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip",
                loose = "Organizations/GOV/" + looseName,
                organized = "Organizations/GOV/GOV DoD Cyber Cert/" + looseName,
                day = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                archiveName = "Organizations/GOV/GOV Archive/" + day + "/" + looseName;
            QueueMove(storage, systemId, loose, organized, "organize", null, new string('c', 64), true);
            QueueMove(
                storage,
                systemId,
                archiveName,
                "Organizations/GOV/GOV DoD Cyber Cert/Sample_Lee_Other_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip",
                "relabel",
                null,
                new string('d', 64),
                true
            );
            ShareTouchProbe.Start();
            Dictionary<string, object> organizeKey = Decode(
                    storage.OrganizeEvidence(systemId, organized, "DoD Cyber Cert")
                ),
                organizeOld = Decode(storage.OrganizeEvidence(systemId, loose, "DoD Cyber Cert")),
                archiveKey = Decode(storage.ArchiveEvidence(systemId, organized)),
                archiveOld = Decode(storage.ArchiveEvidence(systemId, loose));
            touches = ShareTouchProbe.Stop(shared);
            map = MoveLedgerMap(storage, systemId);
            // The route works out its own date bucket. Past midnight UTC the held name is a day behind, so no _N.
            string routeArchived = (string)archiveKey["archived"],
                bucketDay = map.ContainsKey(routeArchived) ? (string)map[routeArchived]["shareMoveBucket"] : day,
                nextArchiveName =
                    "Organizations/GOV/GOV Archive/"
                    + bucketDay
                    + "/"
                    + (bucketDay == day ? "Sample_Lee_(GOV)_DoD_Cyber_Cert_04JAN2026_1.pdf.zip" : looseName);
            Assert(
                (string)organizeKey["organized"] == organized
                    && Equals(organizeKey["alreadyCompleted"], true)
                    && (string)organizeOld["organized"] == organized
                    && (string)archiveKey["archived"] == nextArchiveName
                    && (string)archiveOld["archived"] == nextArchiveName
                    && map.Values.Count(item => item.ContainsKey("shareSource") && (string)item["shareSource"] == loose)
                        == 1
                    && (string)map[nextArchiveName]["shareSource"] == loose
                    && !map.Values.Any(item => Equals(item["pending"], true))
                    && touches.Length == 0,
                "Archive and Organize hits reach the ledger, never the local-intake branch, and take a free _N name: "
                    + String.Join(", ", touches)
                    + " "
                    + (string)archiveKey["archived"]
            );

            // Organize of a local intake file whose canonical name a waiting move still holds reports a collision.
            string heldName = "Sample_Kim_(GOV)_DoD_Cyber_Cert_06JAN2026.pdf",
                held = "Organizations/GOV/GOV DoD Cyber Cert/" + heldName;
            QueueMove(
                storage,
                systemId,
                held,
                "Organizations/GOV/GOV Archive/" + today + "/" + heldName,
                "archive",
                today,
                new string('e', 64),
                true
            );
            File.WriteAllBytes(Path.Combine(organizationRoot, heldName), TaggedPdf("held name"));
            Dictionary<string, object> collision = Decode(
                storage.OrganizeEvidence(systemId, "Organizations/GOV/" + heldName, "DoD Cyber Cert")
            );
            Assert(
                Equals(collision["collision"], true)
                    && (string)collision["existing"] == held
                    && File.Exists(Path.Combine(organizationRoot, heldName)),
                "A name a waiting move holds is occupied for a local Organize: " + Json.Serialize(collision)
            );

            // A pending local file is read with no system-folder operation and no fence read.
            string pendingName = "Sample_Ray_(GOV)_DoD_Cyber_Cert_07JAN2026.pdf";
            byte[] pendingBytes = TaggedPdf("pending local read");
            File.WriteAllBytes(Path.Combine(organizationRoot, pendingName), pendingBytes);
            string pendingPath = (string)
                Decode(storage.OrganizeEvidence(systemId, "Organizations/GOV/" + pendingName, "DoD Cyber Cert"))[
                    "organized"
                ];
            ShareTouchProbe.Start();
            byte[] pendingRead = storage.ReadRelativeFile(systemId, pendingPath);
            touches = ShareTouchProbe.Stop(shared);
            Assert(
                pendingRead.SequenceEqual(pendingBytes) && touches.Length == 0,
                "A pending local file reads with the lease held in memory, never the fence: "
                    + String.Join(", ", touches)
            );

            // A waiting move's destination Q is taken too: a local Organize or Normalize to Q reports a collision, the
            // ledger entry stays, and a local registration at a ledger name is refused.
            string waitingName = "Sample_Joe_(GOV)_DoD_Cyber_Cert_08JAN2026.pdf",
                waitingSource = "Organizations/GOV/GOV SAAR/" + waitingName,
                waitingKey = "Organizations/GOV/GOV DoD Cyber Cert/" + waitingName;
            QueueMove(storage, systemId, waitingSource, waitingKey, "organize", null, new string('f', 64), true);
            string ledgerBefore = Json.Serialize(MoveLedgerMap(storage, systemId)[waitingKey]);
            File.WriteAllBytes(Path.Combine(organizationRoot, waitingName), TaggedPdf("waiting destination"));
            Dictionary<string, object> organizeToQ = Decode(
                    storage.OrganizeEvidence(systemId, "Organizations/GOV/" + waitingName, "DoD Cyber Cert")
                ),
                normalizeToQ = Decode(storage.NormalizeEvidenceFilename(systemId, pendingPath, waitingName));
            failure = RefusalMessage(() =>
                InvokePrivate(
                    storage,
                    "RegisterLocalEvidenceInMap",
                    MoveLedgerMap(storage, systemId),
                    storage.LocalWorkspacePath(systemId),
                    Path.Combine(organizationRoot, waitingName),
                    waitingSource,
                    null,
                    new string('a', 64)
                )
            );
            map = MoveLedgerMap(storage, systemId);
            Assert(
                Equals(organizeToQ["collision"], true)
                    && (string)organizeToQ["existing"] == waitingKey
                    && Equals(normalizeToQ["collision"], true)
                    && (string)normalizeToQ["existing"] == waitingKey
                    && failure == "InvalidDataException: Another file already has the name this file needs."
                    && Json.Serialize(map[waitingKey]) == ledgerBefore
                    && File.Exists(Path.Combine(organizationRoot, waitingName))
                    && storage.ReadRelativeFile(systemId, pendingPath).SequenceEqual(pendingBytes),
                "A waiting move's Q is occupied for local files: "
                    + Json.Serialize(organizeToQ)
                    + " "
                    + Json.Serialize(normalizeToQ)
                    + " "
                    + failure
            );

            // An entry keyed at a name owns it: a pending file at a waiting move's old name P is not routed to the move.
            byte[] shadowBytes = TaggedPdf("pending file at P");
            File.WriteAllBytes(Path.Combine(organizationRoot, "Sample_Shadow.pdf"), shadowBytes);
            map[waitingSource] = new Dictionary<string, object>
            {
                { "destination", waitingSource },
                { "localPath", "Organizations/GOV/Sample_Shadow.pdf" },
                { "sha256", Sha256(shadowBytes) },
                { "pending", true },
            };
            InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, map);
            byte[] shadowRead = null;
            failure = RefusalMessage(() => shadowRead = storage.ReadRelativeFile(systemId, waitingSource));
            bool shadowMoves = Decode(storage.EvidenceLocationResult(systemId, waitingSource))
                .ContainsKey("movesAtCommit");
            map = MoveLedgerMap(storage, systemId);
            map.Remove(waitingSource);
            InvokePrivate(storage, "WriteLocalEvidenceMap", systemId, map);
            Assert(
                failure == null && shadowRead.SequenceEqual(shadowBytes) && !shadowMoves,
                "A pending entry at P reads its own file, not the moved Document: " + failure
            );
            QueueMove(storage, systemId, waitingKey, waitingSource, "organize", null, null, true);

            // Read-Only (no lease held here): never the local copy.
            QueueMove(storage, systemId, source, archived, "archive", today, null, true);
            storage.ReleaseLease(systemId, systemId + "-session");
            Assert(
                Refused<FileNotFoundException>(() => storage.ReadRelativeFile(systemId, pendingPath))
                    && storage.EvidenceExists(systemId, pendingPath).Contains("\"exists\":false")
                    && Refused<FileNotFoundException>(() => storage.ReadRelativeFile(systemId, archived))
                    && storage.ReadRelativeFile(systemId, source).SequenceEqual(committed),
                "Without a lease, reads use the system folder only."
            );
            failure = lockedRead(source);
            Assert(
                failure != null && failure.StartsWith("IOException"),
                "Without a lease, P is read from the system folder, not from the local copy: " + (failure ?? "read")
            );
        }
    }
}
