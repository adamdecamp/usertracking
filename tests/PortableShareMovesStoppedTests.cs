using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// What a Commit that stopped between two writes left (PortableShareMovesStopped.cs). The move sweep stops at the same
// points and finishes in every way (PortableShareMovesSweepTests.cs). The fixture is in
// PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunShareMoveStopped(string parent)
    {
        foreach (bool retention in new[] { false, true })
        foreach (
            string stop in new[]
            {
                "manifest-write-before-checksum",
                "manifest-write",
                "publication-manifest-committed",
                "move-retire",
            }
        )
            RunShareMoveStoppedArchiveOpen(parent, stop, retention);
        foreach (string stop in new[] { "manifest-write", "publication-manifest-committed" })
        foreach (string opened in new[] { "", "locked", "finished" })
        foreach (bool restored in new[] { false, true })
            RunShareMoveStoppedNewerRecord(parent, stop, opened, restored);
        foreach (bool replaced in new[] { false, true })
            RunShareMoveStoppedNewerRecordFileGone(parent, replaced);
        foreach (string kind in new[] { "dropped", "relabel", "archive" })
        {
            foreach (string then in new[] { "", "scan", "back", "back-opened" })
            foreach (bool opened in new[] { false, true })
                RunShareMoveStoppedRestore(parent, kind, opened, then);
            foreach (string then in new[] { "stopped", "renamed", "relabelled" })
                RunShareMoveStoppedRestore(parent, kind, true, then);
            foreach (string at in RestoredCommitStops)
            foreach (bool opened in new[] { false, true })
                RunShareMoveStoppedRestore(parent, kind, opened, "at " + at);
            RunShareMoveStoppedRestore(parent, kind, true, "job move-copy");
        }
        foreach (bool recorded in new[] { false, true })
            RunShareMovePutBack(parent, recorded);
        foreach (string stop in new[] { null, "move-retire-map-written", "publication-local-finalize" })
            RunShareMoveEndedPutBack(parent, stop);
        RunShareMoveStoppedOtherRecords(parent);
        RunShareMoveStoppedOvertaken(parent);
        foreach (string stop in new[] { "publication-evidence-verified", "receipt-section-written" })
        foreach (string kept in new[] { "", "replaced", "recorded", "other-key" })
            RunShareMoveStoppedCopy(parent, stop, kept);
    }

    // A recorded file with a local copy is archived and dropped from the records, and the Commit stops at stop. bytes:
    // those of the file. Returns its last artifact, which names the old name; archived: the new name.
    private static Dictionary<string, object> StopDroppedArchive(
        MoveFixture fixture,
        string stop,
        out string archived,
        out byte[] bytes
    )
    {
        CommitDocument(fixture, "Stays");
        Dictionary<string, object> dropped = CommitDocument(fixture, "Dropped");
        string source = (string)dropped["path"];
        bytes = File.ReadAllBytes(SharePath(fixture, source));
        archived = (string)
            Decode(
                fixture.Storage.ArchiveEvidence(
                    fixture.SystemId,
                    source,
                    "",
                    false,
                    (string)dropped["sha256"],
                    true,
                    true
                )
            )["archived"];
        fixture.Artifacts.Remove(dropped);
        SaveRecords(fixture);
        StopCommit(fixture, stop);
        return dropped;
    }

    // Another operator adds a user with these Documents and commits; then this computer opens the system again.
    private static void OtherUserCommitted(MoveFixture fixture, string parent, params object[] artifacts)
    {
        OtherOperator(
            fixture,
            parent,
            other =>
            {
                var database =
                    (Dictionary<string, object>)
                        Decode(other.Storage.VerifyLatest(other.SystemId, "system-1"))["manifest"];
                var users = (object[])database["users"];
                var user = (Dictionary<string, object>)Json.DeserializeObject(Json.Serialize(users[0]));
                user["id"] = "user-2";
                user["last"] = "Second";
                user["email"] = "second@example.mil";
                user["artifacts"] = artifacts;
                database["users"] = users.Concat(new object[] { user }).ToArray();
                PublishDatabase(other, database);
            }
        );
    }

    private static Dictionary<string, object> PublishDatabase(MoveFixture fixture, object database)
    {
        var request = new Dictionary<string, object> { { "database", database }, { "csv", "" } };
        return Decode(
            fixture.Storage.PublishWorkspace(fixture.SystemId, Encoding.UTF8.GetBytes(Json.Serialize(request)))
        );
    }

    // Commits the records as this computer has them once the system is opened, and returns their paths.
    private static string[] PublishOpened(MoveFixture fixture)
    {
        PublishDatabase(fixture, Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"))["manifest"]);
        return ReadOnlyPaths(fixture);
    }

    // The Commit that archived a dropped file stops with the records written. Newer records in the system folder then
    // name the file at its old name again: another operator recorded it there, or (restored) a backup was restored. The
    // file and that record stay at the old name, one line says so, and the copy in the Archive is removed. opened: this
    // computer opened the system before that, while another program had the archived file open ("locked"), so the move
    // still waited, or with nothing in the way ("finished"), so the move was taken for done.
    private static void RunShareMoveStoppedNewerRecord(string parent, string stop, string opened, bool restored)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "stopped-newer-" + stop.Split('-').Last() + "-" + opened + (restored ? "-r" : "")
        );
        using (fixture.Storage)
        {
            string archived;
            byte[] bytes;
            Dictionary<string, object> dropped = StopDroppedArchive(fixture, stop, out archived, out bytes);
            string source = (string)dropped["path"],
                what = stop + ", " + opened + (restored ? ", restored" : ", recorded") + "): ";
            if (opened != "")
                using (opened == "locked" ? Lock(fixture, archived) : null)
                    fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            if (restored)
            {
                foreach (string backup in RepairBackups(fixture.Storage, fixture.SystemId))
                {
                    fixture.Storage.Restore(fixture.SystemId, "system-1", backup);
                    if (ReadOnlyPaths(fixture).Contains(source))
                        break;
                }
                Assert(ReadOnlyPaths(fixture).Contains(source), "A backup names the old name (" + what);
            }
            else
                OtherUserCommitted(fixture, parent, dropped);
            for (int commit = 1; commit <= 2; commit++)
            {
                string[] paths = PublishOpened(fixture);
                string log = LoggedMoves(fixture);
                Assert(
                    paths.Count(path => path == source) == 1
                        && !paths.Contains(archived)
                        && File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(bytes)
                        && ArchiveFiles(fixture).Length == 0
                        && ReviewItems(fixture).Length == 0
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && log.Contains("COMMIT FILE MOVE CANCELLED: records still name " + source)
                        && !log.Contains("ALREADY DONE")
                        && !log.Contains("APPLIED"),
                    "A file that newer records name at its old name stays there (Commit "
                        + commit
                        + ", "
                        + what
                        + String.Join(", ", paths)
                        + " | "
                        + String.Join(", ", ArchiveFiles(fixture))
                        + " | "
                        + log
                );
            }
        }
    }

    // Where the first Commit after a restore can stop before its records are written: its first journal, a copy of another
    // move, its lines, and its second journal, which comes after the map.
    private static readonly string[] RestoredCommitStops =
    {
        "moves-staging",
        "move-copy",
        "move-lines-kept",
        "publication-prepared",
    };

    // The newest backup whose records name path, or (named false) do not.
    private static string BackupWith(MoveFixture fixture, string path, bool named)
    {
        return RepairBackups(fixture.Storage, fixture.SystemId)
            .First(backup =>
                Json.Serialize(
                        (
                            (Dictionary<string, object>)
                                InvokePrivate(
                                    fixture.Storage,
                                    "VerifySnapshot",
                                    Directory.GetFiles(fixture.Shared, backup, SearchOption.AllDirectories)[0]
                                )
                        )["database"]
                    )
                    .Contains(Json.Serialize(path).Trim('"')) == named
            );
    }

    // A Document is archived and dropped from the records ("dropped"), or archived or relabelled with its record, and the
    // Commit stops with the records written. Then a backup that names the old name is restored: the record and the file
    // stay there, one line says so, and the copy at the new name goes, whether or not the system was opened before
    // (opened). then: what comes between:
    // - "scan": a Full Rescan, which lists the Document at its old name;
    // - "back", "back-opened": it was the wrong backup. The one that the restore made is restored as well, and the
    //   move stays done, with the file at its new name only. The system is opened between the two, or not;
    // - "stopped": another Commit stops before the restore;
    // - "at " and a stop point: the first Commit after the restore stops there, while another file waits to be moved;
    // - "job " and a stop point: the same, for a background Commit, which then goes on in another launcher;
    // - "renamed": the moved file gets another waiting move before the restore;
    // - "relabelled": the restored Document gets one after it, and goes to that name.
    private static void RunShareMoveStoppedRestore(string parent, string kind, bool opened, string then)
    {
        string what = kind + (opened ? ", opened, " : ", ") + then;
        MoveFixture fixture = NewMoveFixture(
            parent,
            "stopped-restore-"
                + kind
                + (opened ? "-o-" : "-")
                + (
                    then.Length == 0
                        ? "once"
                        : then.Replace("at ", "").Replace("move-", "").Replace("publication-", "").Replace(' ', '-')
                )
        );
        using (fixture.Storage)
        {
            string moved;
            byte[] bytes;
            Dictionary<string, object> artifact;
            if (kind == "dropped")
                artifact = StopDroppedArchive(fixture, "publication-manifest-committed", out moved, out bytes);
            else
            {
                CommitDocument(fixture, "Stays");
                artifact = CommitDocument(fixture, "Dropped");
                string from = (string)artifact["path"];
                bytes = File.ReadAllBytes(SharePath(fixture, from));
                moved = kind == "archive" ? ArchivePath(fixture, artifact) : DocumentPath("Relabelled");
                Queue(fixture, from, moved, kind, (string)artifact["sha256"]);
                PointArtifact(artifact, moved);
                SaveRecords(fixture);
                StopCommit(fixture, "publication-manifest-committed");
                PointArtifact(artifact, from);
            }
            string source = (string)artifact["path"],
                place = source;
            // The rename of a recorded file is left for review by the restore, whose records do not name that file.
            int reviews = then == "renamed" && kind != "dropped" ? 1 : 0;
            if (opened)
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            if (then == "renamed")
                Queue(fixture, moved, moved.Replace("/Sample_", "/Renamed_"), "rename", null);
            if (then == "stopped")
                StopOpenedCommit(fixture, "moves-staging");
            fixture.Storage.Restore(fixture.SystemId, "system-1", BackupWith(fixture, source, true));
            if (then == "back-opened")
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            if (then.StartsWith("back", StringComparison.Ordinal))
            {
                fixture.Storage.Restore(fixture.SystemId, "system-1", BackupWith(fixture, source, false));
                place = moved;
            }
            if (then.Contains(' '))
            {
                string released = DocumentPath("Released");
                QueueReleased(fixture, released, Sha256(AddSharedFile(fixture, released, "a file that waits too")));
                if (then.StartsWith("job ", StringComparison.Ordinal))
                    ResumeOpenedJob(fixture, parent, then.Split(' ')[1]);
                else
                    StopOpenedCommit(fixture, then.Split(' ')[1]);
            }
            if (then == "scan")
            {
                RunFullRescan(fixture);
                var rows = RowsOf(fixture, () => FullScanItems(fixture.Storage, fixture.SystemId, null));
                Assert(
                    rows.ContainsKey(source) && !rows.ContainsKey(moved),
                    "A Full Rescan lists the Document at its old name (" + what + "): " + String.Join(", ", rows.Keys)
                );
            }
            if (then == "relabelled")
            {
                place = DocumentPath("Next");
                Queue(fixture, source, place, "relabel", (string)artifact["sha256"]);
                PointArtifact(artifact, place);
                if (kind == "dropped")
                    fixture.Artifacts.Add(artifact);
                SaveRecords(fixture);
            }
            for (int commit = 1; commit <= 2; commit++)
            {
                string[] paths = PublishOpened(fixture),
                    files = Directory
                        .GetFiles(
                            Path.Combine(fixture.Shared, "Organizations"),
                            "*.pdf.zip",
                            SearchOption.AllDirectories
                        )
                        .Where(file => File.ReadAllBytes(file).SequenceEqual(bytes))
                        .Select(file => file.Substring(fixture.Shared.Length + 1).Replace('\\', '/'))
                        .ToArray();
                string log = LoggedMoves(fixture);
                Assert(
                    files.SequenceEqual(new[] { place })
                        && paths.Length == (kind == "dropped" && place == moved ? 1 : 2)
                        && (paths.Length == 1 || paths.Contains(place))
                        && ReviewItems(fixture).Length == reviews
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && log.Contains("CANCELLED: records still name " + source)
                            == (place != moved && (opened || then != "scan"))
                        && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name " + source) <= 1
                        && AuditActions(fixture)
                            .Any(line => line.Contains("BEFORE FULL RESCAN") && line.Contains(source))
                            == (then == "scan" && !opened),
                    "The file is only where the records say ("
                        + what
                        + ", Commit "
                        + commit
                        + "): "
                        + String.Join(", ", paths)
                        + " | "
                        + String.Join(", ", files)
                        + " | "
                        + log
                        + " | "
                        + Json.Serialize(ReviewItems(fixture))
                );
            }
            // The job case ends with another launcher than it began with.
            fixture.Storage.Dispose();
        }
    }

    // As PublishOpened, for a Commit that stops.
    private static void StopOpenedCommit(MoveFixture fixture, string at)
    {
        bool stopped = false;
        SweepWatch(
            stage =>
            {
                if (stage != at)
                    return;
                stopped = true;
                throw new IOException(SweepStop);
            },
            () => RefusalMessage(() => PublishOpened(fixture))
        );
        Assert(stopped, "The Commit stops at " + at + ".");
    }

    // As StopOpenedCommit, for a background Commit, which fails from there on at each try. Another launcher on this
    // computer then finishes it.
    private static void ResumeOpenedJob(MoveFixture fixture, string parent, string at)
    {
        string session = fixture.SystemId + "-session";
        var database =
            (Dictionary<string, object>)Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"))["manifest"];
        ((Dictionary<string, object>)((object[])database["users"])[0])["middle"] = "Edited";
        byte[] request = Encoding.UTF8.GetBytes(
            Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "" } })
        );
        fixture.Storage.SaveSystemState(fixture.SystemId, request);
        PortableStorage.CommitJob job = fixture.Storage.CreateCommitJob(fixture.SystemId, request);
        Assert(fixture.Storage.HandOffLeaseToCommitJob(fixture.SystemId, session, job), "The job gets the lease.");
        bool stopped = false;
        PortableStorage.CommitJobRunResult run = null;
        SweepWatch(
            stage =>
            {
                stopped = stopped || stage == at;
                if (!stopped)
                    return;
                throw new IOException(SweepStop);
            },
            () => run = RunCommitJobWith(fixture.Storage, fixture.SystemId, 0)
        );
        Assert(
            stopped && run.Outcome != PortableStorage.CommitJobRunOutcome.Completed,
            "The job stops at " + at + ": " + run.Outcome
        );
        fixture.Storage.Dispose();
        fixture.Storage = new PortableStorage(
            "DOMAIN\\" + fixture.SystemId,
            Path.Combine(parent, fixture.SystemId, "mappings.json")
        );
        fixture.Storage.MapForCommitJob(fixture.SystemId, fixture.Shared);
        run = RunCommitJobWith(fixture.Storage, fixture.SystemId, 60);
        Assert(
            run.Outcome == PortableStorage.CommitJobRunOutcome.Completed,
            "The job goes on: " + run.Outcome + " " + run.Message
        );
        Assert(
            fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, session),
            "This computer takes Full Access again."
        );
    }

    // This computer archived a Document, dropped from the records or with its record (recorded), and the Commit ended.
    // Another operator then puts the same file back at the old name and records it there with its hash. The next Commit
    // of this computer leaves that record at that file.
    private static void RunShareMovePutBack(string parent, bool recorded)
    {
        MoveFixture fixture = NewMoveFixture(parent, "archive-put-back" + (recorded ? "-recorded" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Stays");
            Dictionary<string, object> document = CommitDocument(fixture, "Dropped"),
                back = new Dictionary<string, object>(document);
            string source = (string)document["path"],
                archived = ArchivePath(fixture, document);
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                source,
                archived,
                "archive",
                fixture.Today,
                (string)document["sha256"],
                recorded
            );
            if (recorded)
                PointArtifact(document, archived);
            else
                fixture.Artifacts.Remove(document);
            Publish(fixture);
            Assert(!File.Exists(SharePath(fixture, source)), "The archive ended.");
            File.WriteAllBytes(SharePath(fixture, source), bytes);
            OtherUserCommitted(fixture, parent, back);
            var database =
                (Dictionary<string, object>)
                    Decode(fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"))["manifest"];
            ((Dictionary<string, object>)((object[])database["users"])[0])["middle"] = "Edited";
            PublishDatabase(fixture, database);
            string[] paths = ReadOnlyPaths(fixture);
            Assert(
                paths.Count(path => path == source) == 1
                    && paths.Count(path => path == archived) == (recorded ? 1 : 0)
                    && File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(bytes)
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(bytes),
                "A record of a file that was put back stays with it (" + recorded + "): " + String.Join(", ", paths)
            );
        }
    }

    // A released file with no local copy is archived: the old file is removed, and the Commit ends, or it stops at stop,
    // near its end. Another operator then puts the same file back at the old name and records it there with its hash. The
    // archive stays done: the file in the Archive stays, also after later Commits, and so does the one that was put back.
    private static void RunShareMoveEndedPutBack(string parent, string stop)
    {
        MoveFixture fixture = NewMoveFixture(parent, "archive-ended-" + (stop ?? "whole").Split('-').Last());
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Stays");
            string source = DocumentPath("Released"),
                archived = TodayArchive(fixture, source);
            byte[] bytes = AddSharedFile(fixture, source, "released, and put back after its archive");
            QueueReleased(fixture, source, Sha256(bytes));
            if (stop == null)
                Publish(fixture);
            else
                StopCommit(fixture, stop);
            Assert(
                !File.Exists(SharePath(fixture, source)) && File.Exists(SharePath(fixture, archived)),
                "The archive ended (" + stop + ")."
            );
            File.WriteAllBytes(SharePath(fixture, source), bytes);
            Dictionary<string, object> back = AddRecord(fixture, source, Sha256(bytes));
            fixture.Artifacts.Remove(back);
            OtherUserCommitted(fixture, parent, back);
            for (int commit = 1; commit <= 2; commit++)
            {
                string[] paths = PublishOpened(fixture);
                Assert(
                    paths.Count(path => path == source) == 1
                        && !paths.Contains(archived)
                        && File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(bytes)
                        && File.Exists(SharePath(fixture, archived))
                        && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(bytes)
                        && ReviewItems(fixture).Length == 0
                        && !LoggedMoves(fixture).Contains("CANCELLED"),
                    "An archive that ended stays done when the file is put back (Commit "
                        + commit
                        + ", "
                        + (stop ?? "no stop")
                        + "): "
                        + String.Join(", ", paths)
                        + " | "
                        + String.Join(", ", ArchiveFiles(fixture))
                        + " | "
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    // As RunShareMoveStoppedNewerRecord, but the stopped Commit had removed the old file, so the archive is done. The newer record at the old name
    // would name no file, and follows the file to the Archive. replaced: another operator put another file at the old
    // name and recorded it there with no hash. That record stays with that file.
    private static void RunShareMoveStoppedNewerRecordFileGone(string parent, bool replaced)
    {
        MoveFixture fixture = NewMoveFixture(parent, "stopped-newer-gone" + (replaced ? "-other" : ""));
        using (fixture.Storage)
        {
            string archived;
            byte[] bytes,
                other = null;
            Dictionary<string, object> dropped = StopDroppedArchive(fixture, "move-retire", out archived, out bytes);
            string source = (string)dropped["path"];
            Assert(!File.Exists(SharePath(fixture, source)), "The stopped Commit removed the old file.");
            if (replaced)
            {
                other = AddSharedFile(fixture, source, "another operator's file at the old name");
                dropped.Remove("sha256");
            }
            OtherUserCommitted(fixture, parent, dropped);
            string[] paths = PublishOpened(fixture);
            Assert(
                paths.Count(path => path == (replaced ? source : archived)) == 1
                    && !paths.Contains(replaced ? archived : source)
                    && (
                        replaced
                            ? File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(other)
                            : !File.Exists(SharePath(fixture, source))
                    )
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(bytes)
                    && ReviewItems(fixture).Length == 0
                    && !LoggedMoves(fixture).Contains("CANCELLED"),
                "The archive stays done, and a newer record at the old name "
                    + (replaced ? "stays with another file there: " : "follows the file: ")
                    + String.Join(", ", paths)
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }

    private static bool AnyMoveDone(MoveFixture fixture)
    {
        return ((object[])PublicationJournal(fixture)["moves"])
            .Cast<Dictionary<string, object>>()
            .Any(move => Equals(move["committed"], true));
    }

    // The archive of a file that no record names is copied, the Commit stops before it writes the records, and another
    // operator commits other records. Opening the system does not take the move for done: this computer's records were
    // never written. The next Commit does it.
    private static void RunShareMoveStoppedOtherRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "stopped-other-records");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Stays");
            string source = DocumentPath("Released"),
                archived = TodayArchive(fixture, source);
            byte[] bytes = AddSharedFile(fixture, source, "released, and copied by a Commit that stopped");
            QueueReleased(fixture, source, Sha256(bytes));
            StopCommit(fixture, "publication-prepared");
            OtherUserCommitted(fixture, parent);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                ((object[])PublicationJournal(fixture)["moves"]).Length == 1
                    && !AnyMoveDone(fixture)
                    && MapText(map[archived], "shareSource") == source,
                "Records that another operator wrote do not show the move done: "
                    + Json.Serialize(PublicationJournal(fixture))
                    + " | "
                    + Json.Serialize(map)
            );
            string[] paths = PublishOpened(fixture);
            Assert(
                paths.Length == 1
                    && !File.Exists(SharePath(fixture, source))
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(bytes)
                    && ReviewItems(fixture).Length == 0
                    && !LoggedMoves(fixture).Contains("ALREADY DONE"),
                "The next Commit archives the file: " + String.Join(", ", paths) + " | " + LoggedMoves(fixture)
            );
        }
    }

    // A recorded file is archived with its record, and the Commit stops with the records written. The page's records
    // are then the ones from before, and another operator drops the record. The move followed a record, so it is not left
    // to the next Commit as one that no record follows: it becomes a review, which says that another Commit changed it.
    private static void RunShareMoveStoppedOvertaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "stopped-overtaken");
        using (fixture.Storage)
        {
            Dictionary<string, object> moved = CommitDocument(fixture, "Moved");
            string source = (string)moved["path"],
                archived = ArchivePath(fixture, moved);
            int before = fixture.Revision - 1;
            Queue(fixture, source, archived, "archive", (string)moved["sha256"]);
            PointArtifact(moved, archived);
            StopCommit(fixture, "publication-manifest-committed");
            Assert(AnyMoveDone(fixture), "The stopped Commit wrote its records with the move done.");
            PointArtifact(moved, source);
            fixture.Revision = before;
            SaveRecords(fixture);
            OtherOperator(
                fixture,
                parent,
                other =>
                {
                    other.Artifacts.Clear();
                    Publish(other);
                }
            );
            Dictionary<string, object> review = ReviewOf(fixture, source);
            Assert(
                review != null && (string)review["reason"] == "changed by another Commit",
                "A move that follows a record and that another operator overtook is left for review: "
                    + Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId))
            );
        }
    }

    // A released file is copied to the Archive and its receipt is written; then the Commit stops, and the move is
    // cancelled. The next Commit removes the copy only when it is proven not needed. kept: why it is not: "replaced",
    // another file has its name by now; "recorded", the records in the system folder name it, though not the ones of
    // this Commit; "other-key", the receipt for its name is that of another move.
    private static void RunShareMoveStoppedCopy(string parent, string stop, string kept)
    {
        MoveFixture fixture = NewMoveFixture(parent, "stopped-copy-" + stop.Split('-').Last() + "-" + kept);
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Stays");
            string source = DocumentPath("Copied"),
                archived = TodayArchive(fixture, source);
            byte[] bytes = AddSharedFile(fixture, source, "copied by a Commit that stopped"),
                copy = bytes;
            QueueReleased(fixture, source, Sha256(bytes));
            StopCommit(fixture, stop);
            Assert(
                File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(bytes),
                "The stopped Commit made its copy."
            );
            Queue(fixture, archived, source, "relabel", null);
            if (kept == "replaced")
                copy = AddSharedFile(fixture, archived, "another file at the name of the copy");
            if (kept == "other-key")
                ChangeReceiptKey(fixture, archived);
            if (kept == "recorded")
            {
                Dictionary<string, object> record = AddRecord(fixture, archived, Sha256(bytes));
                fixture.Artifacts.Remove(record);
                OtherUserCommitted(fixture, parent, record);
            }
            Publish(fixture);
            string found = String.Join(", ", ArchiveFiles(fixture));
            Assert(
                File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(bytes)
                    && File.Exists(SharePath(fixture, archived)) == (kept != "")
                    && (kept == "" || File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(copy)),
                "The copy that a stop at "
                    + stop
                    + " left is removed only when it is not needed ("
                    + kept
                    + "): "
                    + found
            );
        }
    }

    // Gives the receipt for relative, in its organization's section on the system folder, the key of another move.
    private static void ChangeReceiptKey(MoveFixture fixture, string relative)
    {
        int changed = 0;
        foreach (
            string file in Directory.GetFiles(
                Path.Combine(fixture.Shared, "System"),
                "published-*.json",
                SearchOption.AllDirectories
            )
        )
        {
            var section = Json.DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
            if (section == null || !section.ContainsKey("items"))
                continue;
            foreach (Dictionary<string, object> item in ((object[])section["items"]).Cast<Dictionary<string, object>>())
                if (item.ContainsKey("operationKey") && (string)item["path"] == relative)
                {
                    item["operationKey"] = Sha256(Encoding.UTF8.GetBytes("another move"));
                    changed++;
                }
            File.WriteAllText(file, Json.Serialize(section));
        }
        Assert(changed > 0, "The section has the receipt of the copy.");
    }

    // A recorded file is archived and dropped from the records, and the Commit stops as it writes them. Another program
    // has the archived file open while the system is opened again, so it cannot be checked then. The move waits: there is
    // no review and no line says that the file was not moved. The next Commit finishes it, with the file in the Archive
    // only. retention: Archive Preflight queued the archive.
    private static void RunShareMoveStoppedArchiveOpen(string parent, string stop, bool retention)
    {
        MoveFixture fixture = NewMoveFixture(parent, "stopped-open-" + stop + (retention ? "-r" : ""));
        using (fixture.Storage)
        {
            Dictionary<string, object> stays = CommitDocument(fixture, "Stays"),
                dropped = CommitDocument(fixture, "Dropped");
            string source = (string)dropped["path"];
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            Dictionary<string, object> answer = retention
                ? (Dictionary<string, object>)
                    InvokePrivate(
                        fixture.Storage,
                        "ArchiveRetentionFile",
                        fixture.SystemId,
                        fixture.Shared,
                        SharePath(fixture, source),
                        true,
                        "Permanent SAAR",
                        "Permanent SAAR",
                        true,
                        (Func<string, bool>)(taken => false)
                    )
                : Decode(
                    fixture.Storage.ArchiveEvidence(
                        fixture.SystemId,
                        source,
                        "",
                        false,
                        (string)dropped["sha256"],
                        true,
                        true
                    )
                );
            string archived = (string)answer["archived"];
            fixture.Artifacts.Remove(dropped);
            SaveRecords(fixture);
            StopCommit(fixture, stop);
            using (new FileStream(SharePath(fixture, archived), FileMode.Open, FileAccess.Read, FileShare.None))
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                map.ContainsKey(archived)
                    && MapText(map[archived], "shareSource") == source
                    && ReviewItems(fixture).Length == 0,
                "An archived file that is open while the system is opened after a stop at "
                    + stop
                    + " leaves its move waiting: "
                    + Json.Serialize(map)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && !File.Exists(SharePath(fixture, source))
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(bytes)
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { (string)stays["path"] })
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReviewItems(fixture).Length == 0
                    && !LoggedMoves(fixture).Contains("changed by another Commit"),
                "The next Commit finishes the archive that stopped at "
                    + stop
                    + ", with the file in the Archive only: "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }
}
