using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Archive of a committed Document through the move ledger (local-first PR 8c): the Archive route and the evidence
// batch queue the move and change nothing on the system folder; Commit applies it. A Full Rescan run still moves at
// once. The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    // System-folder operations that only read.
    private static readonly string[] ShareReadTouches = { "path", "hash", "read" };

    internal static void RunShareMoveArchive(string parent)
    {
        RunShareMoveArchiveRoutes(parent);
        RunShareMoveArchiveEmptyMap(parent);
        RunShareMoveArchiveBuckets(parent);
        RunShareMoveArchiveFullRescan(parent);
        RunShareMoveArchiveCases(parent);
    }

    private static string[] Touches(Action action, string shared)
    {
        ShareTouchProbe.Start();
        try
        {
            action();
        }
        catch
        {
            ShareTouchProbe.Stop(shared);
            throw;
        }
        return ShareTouchProbe.Stop(shared);
    }

    private static Dictionary<string, object> ArchiveBatch(MoveFixture fixture, string path, string sha256)
    {
        var item = new Dictionary<string, object> { { "action", "archive" }, { "path", path } };
        if (sha256 != null)
            item["sha256"] = sha256;
        var outcome =
            (Dictionary<string, object>)
                (
                    (object[])
                        Json.DeserializeObject(
                            fixture.Storage.EvidenceActionBatch(
                                fixture.SystemId,
                                Encoding.UTF8.GetBytes(Json.Serialize(new object[] { item })),
                                () => true
                            )
                        )
                )[0];
        Assert(Equals(outcome["ok"], true), "The archive batch item succeeds: " + Json.Serialize(outcome));
        return (Dictionary<string, object>)outcome["result"];
    }

    // The single route (a user-panel archive, with the recorded hash) and the batch (archive-user) queue the move with
    // no system-folder operation while the verified local copy is there; Read-Only keeps P until Commit applies it.
    private static void RunShareMoveArchiveRoutes(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive");
        using (fixture.Storage)
        {
            Dictionary<string, object> panel = CommitDocument(fixture, "Panel"),
                user = CommitDocument(fixture, "UserBatch");
            string panelSource = (string)panel["path"],
                userSource = (string)user["path"],
                panelTarget = ArchivePath(fixture, panel),
                userTarget = ArchivePath(fixture, user);
            byte[] panelBytes = File.ReadAllBytes(SharePath(fixture, panelSource));
            Dictionary<string, object> single = null,
                batch = null;
            string[] touches = Touches(
                () =>
                {
                    single = Decode(
                        fixture.Storage.ArchiveEvidence(
                            fixture.SystemId,
                            panelSource,
                            "",
                            false,
                            (string)panel["sha256"]
                        )
                    );
                    batch = ArchiveBatch(fixture, userSource, null);
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                (string)single["archived"] == panelTarget
                    && Equals(single["queued"], true)
                    && !single.ContainsKey("legacyHash")
                    && (string)batch["archived"] == userTarget
                    && Equals(batch["queued"], true)
                    && touches.Length == 0
                    && File.Exists(SharePath(fixture, panelSource))
                    && !File.Exists(SharePath(fixture, panelTarget))
                    && (string)map[panelTarget]["shareSource"] == panelSource
                    && (string)map[panelTarget]["shareMoveAction"] == "archive"
                    && (string)map[panelTarget]["shareMoveBucket"] == fixture.Today
                    && Equals(map[panelTarget]["shareMoveRecordsNamedSource"], true)
                    && (string)map[userTarget]["shareSource"] == userSource
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { panelSource, userSource }),
                "An archive of a committed Document with its local copy queues the move and touches nothing on the system folder: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(single)
            );
            PointArtifact(panel, panelTarget);
            PointArtifact(user, userTarget);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                File.ReadAllBytes(SharePath(fixture, panelTarget)).SequenceEqual(panelBytes)
                    && !File.Exists(SharePath(fixture, panelSource))
                    && File.Exists(SharePath(fixture, userTarget))
                    && !File.Exists(SharePath(fixture, userSource))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { panelTarget, userTarget })
                    && MoveCount(result, "applied") == 2
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit applies the queued archives: Q holds the Document and P is gone: "
                    + Json.Serialize(result.ContainsKey("moves") ? result["moves"] : null)
            );
        }
    }

    // A computer with no local copy (an empty map): archive-file (the request's hash, record already dropped) and
    // archive-deleted-user (no hash; the last committed records have it) make no system-folder operation at all, and a
    // file no record names is hashed once from the system folder (a read, never a write) with a LEGACY HASH line.
    private static void RunShareMoveArchiveEmptyMap(string parent)
    {
        MoveFixture fixture = NewMoveFixture(Path.Combine(parent, "share-move-archive-other"), "system-1");
        PortableStorage first = fixture.Storage;
        Dictionary<string, object> released = CommitDocument(fixture, "Released"),
            deleted = CommitDocument(fixture, "Deleted");
        string stray = DocumentPath("Stray");
        byte[] strayBytes = AddSharedFile(fixture, stray, "stray on the system folder");
        first.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
        first.Dispose();
        using (
            var other = new PortableStorage(
                "DOMAIN\\other",
                Path.Combine(Path.GetDirectoryName(fixture.Shared), "other", "mappings.json")
            )
        )
        {
            Assert(
                other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                "The second computer takes Full Access."
            );
            fixture.Storage = other;
            other.VerifyLatest(fixture.SystemId, "system-1");
            string releasedSource = (string)released["path"],
                deletedSource = (string)deleted["path"],
                releasedSha = (string)released["sha256"];
            // The page drops both from the working records before the Commit runs their archives.
            fixture.Artifacts.Clear();
            other.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            fixture.Revision--;
            Dictionary<string, object> file = null,
                gone = null,
                legacy = null;
            string[] quiet = Touches(
                () =>
                {
                    file = Decode(other.ArchiveEvidence(fixture.SystemId, releasedSource, "", false, releasedSha));
                    gone = Decode(other.ArchiveEvidence(fixture.SystemId, deletedSource));
                },
                fixture.Shared
            );
            string[] counted = Touches(
                () => legacy = Decode(other.ArchiveEvidence(fixture.SystemId, stray)),
                fixture.Shared
            );
            var map = MoveLedgerMap(other, fixture.SystemId);
            string strayTarget = TodayArchive(fixture, stray);
            Assert(
                quiet.Length == 0
                    && counted.Length > 0
                    && counted.All(touch => ShareReadTouches.Contains(touch.Substring(0, touch.IndexOf(' '))))
                    && Equals(file["queued"], true)
                    && Equals(gone["queued"], true)
                    && Equals(legacy["legacyHash"], true)
                    && (string)legacy["archived"] == strayTarget
                    && map.Values.All(entry => entry.ContainsKey("shareMoveOnly"))
                    && LedgerCount(map) == 3
                    && (string)map[(string)gone["archived"]]["shareMoveSha256"] == (string)deleted["sha256"]
                    && (string)map[strayTarget]["shareMoveSha256"] == Sha256(strayBytes)
                    && !Equals(map[(string)file["archived"]]["shareMoveRecordsNamedSource"], true)
                    && File.Exists(SharePath(fixture, releasedSource))
                    && File.Exists(SharePath(fixture, stray)),
                "Archives on a computer with an empty map queue moves; only an unrecorded file is read, once: "
                    + String.Join(", ", quiet.Concat(counted))
            );
            // Asked again under another active name in the same organization, the waiting archive is found without
            // looking on the system folder, and is reported as still waiting for Commit (queued).
            Dictionary<string, object> again = Decode(
                other.ArchiveEvidence(fixture.SystemId, "Organizations/GOV/" + Path.GetFileName(stray))
            );
            Assert(
                Equals(again["alreadyCompleted"], true)
                    && again.ContainsKey("queued")
                    && Equals(again["queued"], true)
                    && (string)again["archived"] == strayTarget,
                "A completed-archive lookup finds the same organization's waiting archive: " + Json.Serialize(again)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, (string)file["archived"]))
                    && !File.Exists(SharePath(fixture, releasedSource))
                    && File.Exists(SharePath(fixture, (string)gone["archived"]))
                    && !File.Exists(SharePath(fixture, deletedSource))
                    && File.ReadAllBytes(SharePath(fixture, strayTarget)).SequenceEqual(strayBytes)
                    && !File.Exists(SharePath(fixture, stray))
                    && MoveCount(result, "applied") == 3
                    && Logged(fixture, "LEGACY HASH: " + stray + " hashed from the system folder to queue archive") == 1
                    && !File.Exists(MoveAuditFile(fixture)),
                "Commit applies archive-file, archive-deleted-user and the unrecorded archive, with one LEGACY HASH line: "
                    + Json.Serialize(result.ContainsKey("moves") ? result["moves"] : null)
                    + " "
                    + LoggedMoves(fixture)
            );
        }
    }

    // The date bucket, Superseded (dated more than five years ago) and the permanent SAAR Archive, worked out locally.
    private static void RunShareMoveArchiveBuckets(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive-buckets");
        using (fixture.Storage)
        {
            string current = DocumentPath("Current"),
                old = "Organizations/GOV/GOV DoD Cyber Cert/Sample_Old_(GOV)_DoD_Cyber_Cert_02JAN2019.pdf.zip",
                saar = "Organizations/GOV/GOV SAAR/Sample_Saar_(GOV)_SAAR_GEN_02JAN2026.pdf.zip";
            var expected = new Dictionary<string, string>
            {
                { current, TodayArchive(fixture, current) },
                { old, "Organizations/GOV/GOV Archive/Superseded/" + Path.GetFileName(old) },
                { saar, "Organizations/GOV/GOV SAAR Archive/" + Path.GetFileName(saar) },
            };
            var hashes = expected.Keys.ToDictionary(
                path => path,
                path => Sha256(AddSharedFile(fixture, path, "bucket " + path))
            );
            var archived = new Dictionary<string, string>();
            string[] touches = Touches(
                () =>
                {
                    foreach (string path in expected.Keys)
                        archived[path] = (string)
                            Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, path, "", false, hashes[path]))[
                                "archived"
                            ];
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                expected.All(item => archived[item.Key] == item.Value)
                    && touches.Length == 0
                    && (string)map[expected[old]]["shareMoveBucket"] == "Superseded"
                    && (string)map[expected[saar]]["shareMoveBucket"] == "Permanent SAAR",
                "Archive buckets are chosen locally: " + Json.Serialize(archived) + " " + String.Join(", ", touches)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                expected.All(item =>
                    File.Exists(SharePath(fixture, item.Value)) && !File.Exists(SharePath(fixture, item.Key))
                )
                    && MoveCount(result, "applied") == 3,
                "Commit moves each file to its bucket: "
                    + Json.Serialize(result.ContainsKey("moves") ? result["moves"] : null)
            );
        }
    }

    // Inside a Full Rescan run the archive moves on the system folder at once (PR 9 scope), with no ledger entry,
    // through the single route and the batch.
    private static void RunShareMoveArchiveFullRescan(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-archive-full");
        using (fixture.Storage)
        {
            Dictionary<string, object> single = CommitDocument(fixture, "FullSingle"),
                batch = CommitDocument(fixture, "FullBatch");
            string singleSource = (string)single["path"],
                batchSource = (string)batch["path"];
            Dictionary<string, object> moved = Decode(
                fixture.Storage.ArchiveEvidence(fixture.SystemId, singleSource, "", false, null, true)
            );
            var item = new Dictionary<string, object>
            {
                { "action", "archive" },
                { "path", batchSource },
                { "fullRescanRun", true },
            };
            var outcome =
                (Dictionary<string, object>)
                    (
                        (object[])
                            Json.DeserializeObject(
                                fixture.Storage.EvidenceActionBatch(
                                    fixture.SystemId,
                                    Encoding.UTF8.GetBytes(Json.Serialize(new object[] { item })),
                                    () => true
                                )
                            )
                    )[0];
            string batchMoved = (string)((Dictionary<string, object>)outcome["result"])["archived"];
            Assert(
                (string)moved["archived"] == ArchivePath(fixture, single)
                    && !moved.ContainsKey("queued")
                    && File.Exists(SharePath(fixture, (string)moved["archived"]))
                    && !File.Exists(SharePath(fixture, singleSource))
                    && batchMoved == ArchivePath(fixture, batch)
                    && File.Exists(SharePath(fixture, batchMoved))
                    && !File.Exists(SharePath(fixture, batchSource))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "An archive inside a Full Rescan run still moves at once: " + Json.Serialize(moved)
            );
        }
    }
}
