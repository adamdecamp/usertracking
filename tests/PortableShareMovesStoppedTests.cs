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

    // As above, but the stopped Commit had removed the old file, so the archive is done. The newer record at the old name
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
