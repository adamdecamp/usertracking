using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A file that Archive recovery brings back and that gets another name while it waits (PortableRestoreActiveNames.cs),
// and what Archive recovery finds in the local evidence map of such a file. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string TakenBack = "the file from the Archive goes to ";

    private static void RunRestoreActiveNames(string parent)
    {
        foreach (bool known in new[] { false, true })
        foreach (RestoreRecord names in Enum.GetValues(typeof(RestoreRecord)))
            RunRestoreDeclined(parent, names, known);
        RunRestoreDeclinedSettled(parent);
        RunRestoreDeclinedStopped(parent);
        RunRestoreLeftOut(parent);
        RunRestoreTwoRecords(parent);
        RunRestoreLeftover(parent);
        RunRestoreNameTaken(parent);
        RunRestoreNameReused(parent);
        RunRestoreNameReusedLater(parent);
        RunRestoreNameReusedInRun(parent);
        RunRestoreNamesKept(parent);
        RunRestoreOldCopyInUse(parent);
        RunRestoreReplaced(parent);
    }

    // known: a Document this computer committed, whose file somebody then moved into the Archive.
    private static void NewRestoreOf(
        MoveFixture fixture,
        string tag,
        RestoreRecord names,
        bool known,
        out Dictionary<string, object> record,
        out string source,
        out string target
    )
    {
        if (!known)
        {
            NewRestore(fixture, tag, names, out record, out source, out target);
            return;
        }
        record = CommitDocument(fixture, tag);
        target = (string)record["path"];
        source = RestoreArchive + Path.GetFileName(target);
        Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, source)));
        File.Move(SharePath(fixture, target), SharePath(fixture, source));
        if (names != RestoreRecord.Target)
        {
            PointArtifact(
                record,
                names == RestoreRecord.Archived ? source : OrganizeTraining + Path.GetFileName(target)
            );
            SaveRecords(fixture);
        }
        QueueRestore(fixture, (string)record["path"], source, target);
    }

    // The scan normalizes the name of the file it lists at target.
    private static string RenameRestored(MoveFixture fixture, string source, string target)
    {
        string renamed = OrganizeCyber + "Renamed_" + Path.GetFileName(target);
        Decode(fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, target, Path.GetFileName(renamed), true));
        Assert(WaitsAsRestore(fixture, source, renamed), "The rename keeps the restore.");
        return renamed;
    }

    private static string RecordPathsText(MoveFixture fixture)
    {
        return String.Join(" | ", fixture.Artifacts.Select(item => (string)item["path"] + " " + item["sha256"]));
    }

    private static string PublishedPathsText(Dictionary<string, object> result)
    {
        var users = (object[])((Dictionary<string, object>)result["manifest"])["users"];
        return String.Join(
            " | ",
            users
                .Cast<Dictionary<string, object>>()
                .SelectMany(user => (object[])user["artifacts"])
                .Cast<Dictionary<string, object>>()
                .Select(item => (string)item["path"] + " " + item["sha256"])
        );
    }

    // The operator applies the review without the new name, so the record has the place that recovery gave. The file goes
    // there and does not get the declined name. A Commit with the review open changes neither a file nor a record.
    private static void RunRestoreDeclined(string parent, RestoreRecord names, bool known)
    {
        MoveFixture fixture = NewMoveFixture(parent, "declined-" + (int)names + known);
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            NewRestoreOf(fixture, "Declined", names, known, out record, out source, out target);
            string before = RecordPathsText(fixture),
                renamed = RenameRestored(fixture, source, target);
            SaveSyncReview(fixture);
            Dictionary<string, object> open = Publish(fixture);
            Assert(
                MoveCount(open, "held") == 1
                    && MoveCount(open, "applied") + MoveCount(open, "reviewed") == 0
                    && MoveLines(open) == ""
                    && PublishedPathsText(open) == before
                    && WaitsAsRestore(fixture, source, renamed),
                "A Commit with the review open changes no record: " + before + " -> " + PublishedPathsText(open)
            );
            PointArtifact(record, target);
            ClearSyncReview(fixture);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") + MoveCount(result, "held") == 0
                    && MoveLines(result)
                        == "COMMIT FILE MOVE CHANGED: " + TakenBack + target + ", as its record says, not to " + renamed
                    && File.Exists(SharePath(fixture, target))
                    && !File.Exists(SharePath(fixture, renamed))
                    && !File.Exists(SharePath(fixture, source))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { target })
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ConfirmMoves(fixture, target) == "yes"
                    && ConfirmMoves(fixture, renamed) == "no",
                "A declined name does not lose the restore: " + LoggedMoves(fixture)
            );
        }
    }

    // A Full Rescan starts before that Commit. The file keeps its way back, and the run does not rename it again.
    private static void RunRestoreDeclinedSettled(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "declined-settled");
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            NewRestore(fixture, "Settled", RestoreRecord.Archived, out record, out source, out target);
            string renamed = RenameRestored(fixture, source, target);
            PointArtifact(record, target);
            SaveRecords(fixture);
            PortableStorage.FailAfterStageForTests = "settle-lines-kept";
            string stopped = RefusalMessage(() => StartFullRescan(fixture));
            PortableStorage.FailAfterStageForTests = null;
            Assert(
                stopped != null && WaitsAsRestore(fixture, source, renamed),
                "A settle step that stops after its line changes no move: " + stopped
            );
            StartFullRescan(fixture);
            string refused = "";
            try
            {
                fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, target, Path.GetFileName(renamed), true);
            }
            catch (InvalidDataException error)
            {
                refused = error.Message;
            }
            Assert(
                WaitsAsRestore(fixture, source, target)
                    && ConfirmMoves(fixture, renamed) == "no"
                    && refused.StartsWith(
                        "An earlier move of this file still waits for Commit.",
                        StringComparison.Ordinal
                    ),
                "The settle step keeps the restore under the recorded name: "
                    + refused
                    + Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId))
            );
            SaveSyncReview(fixture);
            AssertRestored(fixture, source, target);
            Assert(
                Logged(
                    fixture,
                    "FILE MOVE CHANGED BEFORE FULL RESCAN: "
                        + TakenBack
                        + target
                        + ", as its record says, not to "
                        + renamed
                ) == 1
                    && Logged(fixture, "FILE MOVE CANCELLED BEFORE FULL RESCAN: ") == 0,
                "It has one line: " + String.Join(" | ", AuditActions(fixture))
            );
        }
    }

    // The Commit that takes the name back stops, and is sent again or finished after the system was opened.
    private static void RunRestoreDeclinedStopped(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "declined-stopped");
        using (fixture.Storage)
        {
            string[] stops =
            {
                "moves-staging",
                "move-copy",
                "move-lines-kept",
                "publication-prepared",
                "publication-manifest-committed",
                "move-retire",
                "move-retire-map-written",
            };
            for (int index = 0; index < 2 * stops.Length; index++)
            {
                Dictionary<string, object> record;
                string source,
                    target;
                NewRestore(fixture, "Stop" + index, RestoreRecord.Archived, out record, out source, out target);
                string renamed = RenameRestored(fixture, source, target);
                PointArtifact(record, target);
                SaveRecords(fixture);
                StopCommit(fixture, stops[index / 2]);
                if (index % 2 == 1)
                    fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                else
                    fixture.Revision--; // The same request again.
                Publish(fixture);
                Assert(
                    !File.Exists(SharePath(fixture, source))
                        && !File.Exists(SharePath(fixture, renamed))
                        && File.Exists(SharePath(fixture, target))
                        && ReadOnlyPaths(fixture).Contains(target)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0
                        && Logged(fixture, "COMMIT FILE MOVE CHANGED: " + TakenBack + target) == 1,
                    "A Commit that stopped at " + stops[index / 2] + " is finished: " + LoggedMoves(fixture)
                );
            }
        }
    }

    // A matched document that Apply leaves out of the records, as its user has one as new: the record that the file was
    // brought back for still gives its place, so the file goes there and does not get the user's name.
    private static void RunRestoreLeftOut(string parent)
    {
        foreach (RestoreRecord names in new[] { RestoreRecord.Target, RestoreRecord.Archived })
        {
            MoveFixture fixture = NewMoveFixture(parent, "left-out-" + (int)names);
            using (fixture.Storage)
            {
                Dictionary<string, object> record;
                string source,
                    target;
                NewRestore(fixture, "Matched", names, out record, out source, out target);
                SaveSyncReview(fixture);
                string name = "Relabeled_" + Path.GetFileName(target);
                Decode(
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        target,
                        "GOV",
                        "DoD Cyber Cert",
                        name,
                        (string)record["sha256"],
                        true
                    )
                );
                InvokePrivate(fixture.Storage, "LeaveRelabelUnrecorded", fixture.SystemId, OrganizeCyber + name, name);
                PointArtifact(record, target);
                ClearSyncReview(fixture);
                Dictionary<string, object> result = Publish(fixture);
                Assert(
                    MoveCount(result, "applied") == 1
                        && MoveLines(result).StartsWith("COMMIT FILE MOVE CHANGED: ", StringComparison.Ordinal)
                        && File.Exists(SharePath(fixture, target))
                        && !File.Exists(SharePath(fixture, source))
                        && !File.Exists(SharePath(fixture, OrganizeCyber + name))
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { target }),
                    "The file goes to the place that its record gives: " + LoggedMoves(fixture)
                );
            }
        }
    }

    // Two records of one archived file.
    private static void RunRestoreTwoRecords(string parent)
    {
        // One names its place, one the Archive: the move waits for the review as if both named the Archive.
        foreach (bool apply in new[] { true, false })
        {
            MoveFixture fixture = NewMoveFixture(parent, "two-records" + apply);
            using (fixture.Storage)
            {
                string target = DocumentPath("Both"),
                    source = RestoreArchive + Path.GetFileName(target),
                    sha256 = Sha256(AddSharedFile(fixture, source, "restore both"));
                RecordFile(fixture, target, sha256);
                Dictionary<string, object> archived = RecordFile(fixture, source, sha256);
                Publish(fixture);
                QueueRestore(fixture, target, source, target);
                SaveSyncReview(fixture);
                Dictionary<string, object> open = Publish(fixture);
                Assert(
                    MoveCount(open, "held") == 1
                        && MoveCount(open, "reviewed") == 0
                        && MoveLines(open) == ""
                        && PublishedPathsText(open) == RecordPathsText(fixture)
                        && ConfirmMoves(fixture, target) == "yes",
                    "The move waits with the review: " + Json.Serialize(open["moves"]) + LoggedMoves(fixture)
                );
                ClearSyncReview(fixture);
                if (apply)
                {
                    PointArtifact(archived, target);
                    AssertRestored(fixture, source, target);
                    continue;
                }
                Dictionary<string, object> dropped = Publish(fixture);
                Assert(
                    MoveCount(dropped, "reviewed") == 1
                        && File.Exists(SharePath(fixture, source))
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { source, source }),
                    "Without the review the operator decides: " + LoggedMoves(fixture)
                );
            }
        }
        // The new name was approved for one record only: the file has one name, so the other record follows. After a stop
        // the same request is sent again, or the records are saved again as they were and the system is opened.
        string[] stops = { "publication-manifest-committed", "move-retire", "move-retire-map-written" };
        for (int index = -1; index < 2 * stops.Length; index++)
        {
            string stop = index < 0 ? null : stops[index / 2];
            MoveFixture fixture = NewMoveFixture(parent, "two-names" + index);
            using (fixture.Storage)
            {
                string target = DocumentPath("Both"),
                    source = RestoreArchive + Path.GetFileName(target),
                    sha256 = Sha256(AddSharedFile(fixture, source, "restore both"));
                RecordFile(fixture, target, sha256);
                Dictionary<string, object> approved = RecordFile(fixture, target, sha256);
                Publish(fixture);
                QueueRestore(fixture, target, source, target);
                string renamed = RenameRestored(fixture, source, target);
                PointArtifact(approved, renamed);
                if (stop != null)
                {
                    StopCommit(fixture, stop);
                    fixture.Revision--;
                    if (index % 2 == 1)
                    {
                        SaveRecords(fixture);
                        Dictionary<string, object> opened = Decode(
                            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1")
                        );
                        Assert(
                            PublishedPathsText(opened)
                                == String.Join(" | ", new[] { 1, 2 }.Select(_ => renamed + " " + sha256)),
                            "The records saved after a stop at " + stop + " follow: " + PublishedPathsText(opened)
                        );
                    }
                }
                Publish(fixture);
                Assert(
                    File.Exists(SharePath(fixture, renamed))
                        && !File.Exists(SharePath(fixture, target))
                        && !File.Exists(SharePath(fixture, source))
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { renamed, renamed })
                        && ReviewItems(fixture).Length == 0
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                    "Both records have the approved name: " + LoggedMoves(fixture)
                );
            }
        }
    }

    // The Commit stopped after it copied the file to the approved name, and that record is gone since. The next Commit
    // brings the file to the name that the other record gives, and removes the copy.
    private static void RunRestoreLeftover(string parent)
    {
        foreach (string stop in new[] { "move-copy", "publication-prepared" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "leftover" + stop.Length);
            using (fixture.Storage)
            {
                // Only a list of published files can prove that nothing needs the copy.
                CommitDocument(fixture, "First");
                string target = DocumentPath("Both"),
                    source = RestoreArchive + Path.GetFileName(target),
                    sha256 = Sha256(AddSharedFile(fixture, source, "restore both"));
                RecordFile(fixture, target, sha256);
                Dictionary<string, object> approved = RecordFile(fixture, target, sha256);
                Publish(fixture);
                QueueRestore(fixture, target, source, target);
                string renamed = RenameRestored(fixture, source, target);
                PointArtifact(approved, renamed);
                StopCommit(fixture, stop);
                Assert(File.Exists(SharePath(fixture, renamed)), "The stopped Commit left its copy.");
                fixture.Artifacts.Remove(approved);
                Publish(fixture);
                Assert(
                    File.Exists(SharePath(fixture, target))
                        && !File.Exists(SharePath(fixture, renamed))
                        && !File.Exists(SharePath(fixture, source)),
                    "The file is at its one name only: " + LoggedMoves(fixture)
                );
            }
        }
    }

    // Another file of the run got the name that the restored one gave up: the record goes back to the archived file. Also
    // when another Full Rescan starts before that Commit.
    private static void RunRestoreNameTaken(string parent)
    {
        foreach (bool rescan in new[] { false, true })
            RunRestoreNameTakenCase(parent, rescan);
    }

    private static void RunRestoreNameTakenCase(string parent, bool rescan)
    {
        MoveFixture fixture = NewMoveFixture(parent, "name-taken" + rescan);
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            NewRestore(fixture, "Taken", RestoreRecord.Archived, out record, out source, out target);
            string renamed = RenameRestored(fixture, source, target),
                other = OrganizeCyber + "Other_" + Path.GetFileName(target);
            AddSharedFile(fixture, other, "restore other");
            Dictionary<string, object> answer = Decode(
                fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, other, Path.GetFileName(target), true)
            );
            Assert(Equals(answer["queued"], true), "The other file gets the name: " + Json.Serialize(answer));
            PointArtifact(record, target);
            if (rescan)
            {
                SaveRecords(fixture);
                string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
                StartFullRescan(fixture);
                answer = RecoverActive(fixture, target, Path.GetFileName(target));
                Assert(
                    RestoreRows(answer).Length + RestoreRows(answer, "errors").Length == 0
                        && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries,
                    "The Full Rescan leaves both moves to Commit: "
                        + Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId))
                );
            }
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "reviewed") == 1
                    && MoveCount(result, "applied") == 1
                    && (string)ReviewOf(fixture, source)["reason"]
                        == "another file has the name " + target + " that the record gives"
                    && File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, renamed))
                    && !File.Exists(SharePath(fixture, other))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { source }),
                "The record keeps its own file: " + LoggedMoves(fixture)
            );
        }
    }

    private static void AssertOwnFiles(
        MoveFixture fixture,
        string first,
        string firstSha256,
        string second,
        string secondSha256,
        string what
    )
    {
        Assert(
            ReadOnlyPaths(fixture).SequenceEqual(new[] { first, second })
                && SharedSha256(fixture, first) == firstSha256
                && SharedSha256(fixture, second) == secondSha256,
            what + ": " + String.Join(" | ", ReadOnlyPaths(fixture)) + LoggedMoves(fixture)
        );
    }

    // The record names the approved name, and before the Commit another file arrives at the name the restored one had. The
    // next Full Rescan lists that file, and its record gives no hash: it stays with its file. Also when that Commit stops
    // and the same request is sent again.
    private static void RunRestoreNameReused(string parent)
    {
        foreach (string stop in new[] { null, "publication-manifest-committed", "move-retire-map-written" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "reused" + (stop ?? "").Length);
            using (fixture.Storage)
            {
                Dictionary<string, object> record;
                string source,
                    target;
                NewRestore(fixture, "Reused", RestoreRecord.Target, out record, out source, out target);
                string renamed = RenameRestored(fixture, source, target);
                PointArtifact(record, renamed);
                SaveRecords(fixture);
                string other = Sha256(AddSharedFile(fixture, target, "restore other"));
                StartFullRescan(fixture);
                Assert(
                    ScanPaths(RunRestorePipeline(fixture))
                        .OrderBy(path => path)
                        .SequenceEqual(new[] { renamed, target }),
                    "The Full Rescan lists both files."
                );
                RecordFile(fixture, target, null);
                if (stop != null)
                {
                    StopCommit(fixture, stop);
                    fixture.Revision--;
                }
                Publish(fixture);
                AssertOwnFiles(
                    fixture,
                    renamed,
                    (string)record["sha256"],
                    target,
                    other,
                    "The record of the file that arrived stays with it"
                );
                Publish(fixture);
                AssertOwnFiles(fixture, renamed, (string)record["sha256"], target, other, "The next Commit keeps it");
            }
        }
    }

    // The Document's second record gives no hash and followed in a Commit that stopped after it wrote the records. Another
    // file arrives at the earlier name, and the same request is sent again: it decides as that Commit did.
    private static void RunRestoreNameReusedLater(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "reused-later");
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            NewRestore(fixture, "Later", RestoreRecord.Target, out record, out source, out target);
            string renamed = RenameRestored(fixture, source, target);
            PointArtifact(record, renamed);
            RecordFile(fixture, target, null);
            StopCommit(fixture, "publication-manifest-committed");
            fixture.Revision--;
            AddSharedFile(fixture, target, "restore other");
            Publish(fixture);
            Assert(
                ReadOnlyPaths(fixture).SequenceEqual(new[] { renamed, renamed })
                    && !File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, target)),
                "The Commit that is sent again keeps its records: " + LoggedMoves(fixture)
            );
        }
    }

    // In one run: another file gets the name that the restored one had, and a Commit with the review open moves it there.
    // Its record gives no hash. apply: the restored file's new name is approved too; else its record stays as it was, and
    // the restore is cancelled.
    private static void RunRestoreNameReusedInRun(string parent)
    {
        foreach (RestoreRecord names in new[] { RestoreRecord.Archived, RestoreRecord.Elsewhere })
        foreach (bool relabel in new[] { false, true })
        foreach (bool apply in new[] { true, false })
        {
            MoveFixture fixture = NewMoveFixture(parent, "in-run" + (int)names + relabel + apply);
            using (fixture.Storage)
            {
                Dictionary<string, object> record;
                string source,
                    target;
                NewRestore(fixture, "Reused", names, out record, out source, out target);
                string sha256 = (string)record["sha256"],
                    path = (string)record["path"],
                    renamed = OrganizeCyber + "Renamed_" + Path.GetFileName(target),
                    other = OrganizeCyber + "Other_" + Path.GetFileName(target),
                    otherSha256 = Sha256(AddSharedFile(fixture, other, "restore other"));
                if (relabel)
                    fixture.Storage.RelabelUserEvidence(
                        fixture.SystemId,
                        target,
                        "GOV",
                        "DoD Cyber Cert",
                        Path.GetFileName(renamed),
                        sha256,
                        true
                    );
                else
                    RenameRestored(fixture, source, target);
                Decode(
                    fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, other, Path.GetFileName(target), true)
                );
                SaveSyncReview(fixture);
                Dictionary<string, object> open = Publish(fixture);
                Assert(
                    MoveCount(open, "applied") == 1 && MoveCount(open, "held") == 1,
                    "The other file gets the name while the restore waits: " + Json.Serialize(open["moves"])
                );
                ClearSyncReview(fixture);
                RecordFile(fixture, target, null);
                if (apply)
                    PointArtifact(record, renamed);
                Dictionary<string, object> result = Publish(fixture);
                if (apply)
                {
                    AssertOwnFiles(fixture, renamed, sha256, target, otherSha256, "Each record has its file");
                    continue;
                }
                Assert(
                    MoveCount(result, "applied") + MoveCount(result, "reviewed") == 0
                        && MoveLines(result)
                            == "COMMIT FILE MOVE CANCELLED: "
                                + (
                                    names == RestoreRecord.Archived
                                        ? "records still name " + source
                                        : "no record names " + renamed
                                )
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { path, target })
                        && SharedSha256(fixture, target) == otherSha256
                        && SharedSha256(fixture, source) == sha256,
                    "The restore is cancelled and the other record stays: " + LoggedMoves(fixture)
                );
            }
        }
    }

    // The names stay with every move that is chained, the map says so with its version, and a damaged list is refused.
    private static void RunRestoreNamesKept(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "restored-names-kept");
        using (fixture.Storage)
        {
            Dictionary<string, object> record;
            string source,
                target;
            NewRestore(fixture, "Kept", RestoreRecord.Target, out record, out source, out target);
            string renamed = RenameRestored(fixture, source, target),
                archive = "Organizations/GOV/GOV Archive/Superseded/" + Path.GetFileName(target);
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                renamed,
                archive,
                "archive",
                "Superseded",
                (string)record["sha256"],
                true
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                ((object[])map[archive]["shareMoveRestoredNames"])
                    .Cast<string>()
                    .SequenceEqual(new[] { target, renamed })
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 5,
                "An archive of the file keeps its names: " + Json.Serialize(map)
            );
            foreach (
                object damaged in new object[] { new object[0], new object[] { 1 }, new object[] { "../out.pdf" } }
            )
            {
                map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                object kept = map[archive]["shareMoveRestoredNames"];
                map[archive]["shareMoveRestoredNames"] = damaged;
                InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
                bool refused = false;
                try
                {
                    MoveLedgerMap(fixture.Storage, fixture.SystemId);
                }
                catch (Exception error)
                {
                    refused = (error.InnerException ?? error) is InvalidDataException;
                }
                Assert(refused, "A damaged list of names is refused: " + Json.Serialize(damaged));
                map[archive]["shareMoveRestoredNames"] = kept;
                InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            }
            // The records were not changed for the archive: the file goes back to the last name they give, as a plain
            // restore, and the record at the name before follows.
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            map[archive]["shareMoveUnrecorded"] = true;
            map[archive]["shareMoveReservedFrom"] = archive + ".zip";
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            RecordFile(fixture, renamed, (string)record["sha256"]);
            SaveRecords(fixture);
            StartFullRescan(fixture);
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                WaitsAsRestore(fixture, source, renamed)
                    && ConfirmMoves(fixture, target) == "yes"
                    && ((object[])map[renamed]["shareMoveRestoredNames"]).Single().Equals(target)
                    && new[] { "shareMoveUnrecorded", "shareMoveReservedFrom", "shareMoveBucket" }.All(field =>
                        !map[renamed].ContainsKey(field)
                    ),
                "It is a plain restore again: " + Json.Serialize(map)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.Exists(SharePath(fixture, renamed))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { renamed, renamed }),
                "The restore is done: " + LoggedMoves(fixture)
            );
        }
    }

    // The archived file is the old copy of a Document whose own file is still at its place, and the same file has a second
    // record. The Document's entry and record stay, and the restore waits for the operator's answer about the old copy.
    private static void RunRestoreOldCopyInUse(string parent)
    {
        foreach (bool listed in new[] { true, false })
        {
            MoveFixture fixture = NewMoveFixture(parent, "old-copy-in-use" + listed);
            using (fixture.Storage)
            {
                Dictionary<string, object> first = CommitDocument(fixture, "First");
                string own = (string)first["path"],
                    file = Path.GetFileName(own),
                    source = RestoreArchive + file,
                    target = OrganizeTraining + file,
                    sha256 = (string)first["sha256"];
                Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, source)));
                File.Copy(SharePath(fixture, own), SharePath(fixture, source));
                var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                map[own]["retireSource"] = source;
                map[own]["retireAttempts"] = listed ? 4 : 1;
                InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
                if (listed)
                    using (Pin(fixture, source))
                        Publish(fixture);
                Dictionary<string, object> second = RecordFile(fixture, source, sha256);
                second["kind"] = "DTA Training";
                SaveRecords(fixture);
                StartFullRescan(fixture);
                Dictionary<string, object> item = RecoverItem("user-1", file, source, sha256);
                item["kind"] = "DTA Training";
                string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
                Dictionary<string, object> answer = RecoverItems(fixture, item);
                Assert(
                    RestoreRows(answer).Length == 0
                        && (string)RestoreRows(answer, "errors").Single()["message"]
                            == "This archived file is the old copy of a document that is at another place. In the Recovery"
                                + " Center, choose Dismiss for it. If it has no Dismiss button there, Commit first and"
                                + " look again. Then run a Full Rescan again."
                        // The Recovery Center shows Dismiss for this kind only (RecoveryPanel.tsx).
                        && ReviewItems(fixture).Count(row => (string)row["kind"] == "old-copy") == (listed ? 1 : 0)
                        && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries,
                    "The old copy of a Document in use is not taken: " + Json.Serialize(answer)
                );
                Publish(fixture);
                Assert(
                    ReadOnlyPaths(fixture).SequenceEqual(new[] { own, source })
                        && (string)ReviewItems(fixture).Single()["kind"] == "old-copy",
                    "Both records keep their files, and the old copy is listed: " + LoggedMoves(fixture)
                );
                PostReview(fixture, "dismiss", own, source);
                StartFullRescan(fixture);
                answer = RecoverItems(fixture, item);
                Assert(IsQueuedRestore(answer, source, target), "It is taken then: " + Json.Serialize(answer));
                PointArtifact(second, target);
                AssertRestored(fixture, source, target);
                Assert(
                    File.Exists(SharePath(fixture, own)) && ReadOnlyPaths(fixture).SequenceEqual(new[] { own, target }),
                    "Each record has its file."
                );
            }
        }
    }

    // The file was replaced on the system folder and its record got the new hash, then it was put into the Archive: this
    // computer's receipt still has the first hash. inArchive: the map has an entry at the archived file as well.
    private static void RunRestoreReplaced(string parent)
    {
        foreach (bool inArchive in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, "restore-replaced" + inArchive);
            using (fixture.Storage)
            {
                Dictionary<string, object> record = CommitDocument(fixture, "Replaced");
                string target = (string)record["path"],
                    source = RestoreArchive + Path.GetFileName(target);
                record["sha256"] = Sha256(AddSharedFile(fixture, source, "restore replaced"));
                File.Delete(SharePath(fixture, target));
                Publish(fixture);
                if (inArchive)
                {
                    var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                    map[source] = map[target]
                        .Where(field => field.Key != "aliases" && field.Key != "evidenceAliases")
                        .ToDictionary(field => field.Key, field => field.Value);
                    map[source]["destination"] = source;
                    map[source]["sha256"] = map[source]["publishedSha256"] = record["sha256"];
                    map[source]["localPath"] = MapText(map[target], "localPath").Replace("Sample_", "Beside_Sample_");
                    InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
                }
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                QueueRestore(fixture, target, source, target);
                SaveSyncReview(fixture);
                AssertRestored(fixture, source, target);
                Publish(fixture);
                Assert(
                    ReadOnlyPaths(fixture).SequenceEqual(new[] { target })
                        && SharedSha256(fixture, target) == (string)record["sha256"]
                        && MapText(MoveLedgerMap(fixture.Storage, fixture.SystemId)[target], "publishedSha256")
                            == (string)record["sha256"],
                    "The receipt has the hash of the file that came back."
                );
            }
        }
    }
}
