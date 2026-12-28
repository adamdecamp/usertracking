using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A move of a file no record names that a stopped Commit did (PortableShareMovesSettle.cs), when the files are not
// what that Commit left: the new name holds other bytes by the time the system is opened, or the old name holds
// another file by the time a record is made there. Each is decided from the files as they are then, so the same
// request sent again and one sent after the system was opened end the same. The fixture is in
// PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunShareMoveSettle(string parent)
    {
        foreach (bool reopened in new[] { false, true })
            RunShareMoveSettleNewNameReplaced(parent, reopened);
        RunShareMoveSettleNewNameTakenElsewhere(parent);
        RunShareMoveSettleNewNameLocked(parent);
        foreach (bool pdf in new[] { false, true })
            RunShareMoveSettleOtherContainer(parent, pdf);
        foreach (bool reopened in new[] { false, true })
        foreach (
            string again in new[]
            {
                null,
                "publication-prepared",
                "publication-manifest-committed",
                "move-names-kept",
                "move-retire-map-written",
            }
        )
            RunShareMoveSettleReplacedAfterOpen(parent, reopened, again);
        foreach (bool archive in new[] { false, true })
        foreach (bool reopened in new[] { false, true })
        foreach (string left in new[] { "other", "other-bare", "none" })
        foreach (
            string again in new[]
            {
                null,
                "moves-staging",
                "publication-prepared",
                "publication-manifest-committed",
                "move-retire",
                "move-retire-map-written",
            }
        )
            if (again == null || (left == "other" && !archive))
                RunShareMoveSettleMovedFileReplaced(parent, archive, reopened, left, again, false);
        foreach (bool reopened in new[] { false, true })
        foreach (string left in new[] { "other-bare", "none" })
            RunShareMoveSettleMovedFileReplaced(parent, false, reopened, left, null, true);
        foreach (bool reopened in new[] { false, true })
            RunShareMoveSettleRecordedFileReplaced(parent, reopened);
        RunShareMoveSettleOldCopyOfPdfRecord(parent);
        RunShareMoveSettleRecordedNameFollowed(parent);
        RunShareMoveSettleOldNameFilledAgain(parent);
        RunShareMoveSettleArchivePutBack(parent);
        RunShareMoveSettleCommittedFileReplaced(parent);
        RunShareMoveSettleOldNameLocked(parent);
        foreach (bool hashed in new[] { false, true })
            RunShareMoveSettleRecordedElsewhere(parent, hashed);
        foreach (string state in new[] { "same", "bare", "changed", "locked", "loose", "unwritten" })
            RunShareMoveSettleReviewDoneElsewhere(parent, state);
        RunShareMoveSettleReviewOfOtherFile(parent);
    }

    private static byte[] OtherZipFor(string relative, string tag)
    {
        return TimestampedEvidenceZip(Path.GetFileName(relative).Replace(".pdf.zip", ".pdf"), TaggedPdf(tag), 5);
    }

    // The Commit stops with its records written and both files in place, and the file at the new name is then
    // overwritten by hand. The move is not done any more: the old file is the only one with the Document's bytes. A
    // record made at the old name stays there, the move is left for review, and no line says that it was done.
    // reopened: the system is opened before the record is made.
    private static void RunShareMoveSettleNewNameReplaced(string parent, bool reopened)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-new-replaced" + (reopened ? "-open" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, new name overwritten"),
                other = OtherZipFor(target, "another file at the new name");
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "publication-manifest-committed", true);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes),
                "The Commit stops with the file copied: " + stopped
            );
            File.WriteAllBytes(SharePath(fixture, target), other);
            if (reopened)
            {
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                Assert(
                    LedgerCount(map) == 1
                        && (string)map[target]["shareSource"] == loose
                        && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0
                        && ReviewItems(fixture).Length == 0,
                    "Opening the system leaves a move waiting whose new name holds other bytes: " + Json.Serialize(map)
                );
            }
            AddRecord(fixture, loose, Sha256(bytes));
            // The second Commit is the page's next one, with the records as the first left them.
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    MoveCount(result, "applied") == 0
                        && MoveCount(result, "reviewed") == (commit == 1 ? 1 : 0)
                        && (commit > 1 || MoveLines(result).Contains("name taken on the system folder"))
                        && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0
                        && published.Count(path => path == loose) == 1
                        && !published.Contains(target)
                        && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                        && ReviewOf(fixture, loose) != null,
                    "A move whose new name holds other bytes is left for review, and the record keeps the old name (Commit "
                        + commit
                        + (reopened ? ", with the system opened again" : "")
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // After the same stop another operator renames the copy at the new name and commits, then puts another file at
    // that name, records it and commits. This computer opens the system: its move is not done, and the record it
    // makes at the old name stays with the file there. The other operator's record and file are not changed.
    private static void RunShareMoveSettleNewNameTakenElsewhere(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-new-elsewhere");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose"),
                third = OrganizeTraining + OrganizeName("Third");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, new name taken elsewhere"),
                other = null;
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "publication-manifest-committed", true);
            OtherOperator(
                fixture,
                parent,
                elsewhere =>
                {
                    Assert(
                        Equals(Rename(elsewhere, target, OrganizeName("Third"))["queued"], true),
                        "The other operator renames the copy."
                    );
                    Publish(elsewhere);
                    other = AddSharedFile(elsewhere, target, "the other operator's file at the new name");
                    AddRecord(elsewhere, target, Sha256(other));
                    Publish(elsewhere);
                }
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && File.ReadAllBytes(SharePath(fixture, third)).SequenceEqual(bytes)
                    && LedgerCount(map) == 1
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0,
                "Opening the system leaves a move waiting whose new name another operator gave another file: "
                    + Json.Serialize(map)
            );
            AddRecord(fixture, loose, Sha256(bytes));
            Dictionary<string, object> result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                MoveCount(result, "applied") == 0
                    && MoveCount(result, "reviewed") == 1
                    && MoveLines(result).Contains("name taken on the system folder")
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0
                    && published.Count(path => path == target) == 1
                    && published.Count(path => path == loose) == 1
                    && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                    && File.ReadAllBytes(SharePath(fixture, third)).SequenceEqual(bytes),
                "The record made at the old name stays with the file there: "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    // The file at the new name is open in another program when the system is opened: it cannot be read, so the move is
    // not settled, the system still opens, and the next Commit finishes the move once the file is free.
    private static void RunShareMoveSettleNewNameLocked(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-new-locked");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, new name open elsewhere");
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "move-retire", true);
            using (Lock(fixture, target))
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0,
                "Opening the system leaves a move waiting whose new name cannot be read: " + LoggedMoves(fixture)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && !File.Exists(SharePath(fixture, loose))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "The next Commit finishes the move: " + MoveLines(result) + " | " + LoggedMoves(fixture)
            );
        }
    }

    // A recorded file with no local copy here is a collision's Exact Duplicate, and the incoming file is kept: the old
    // file is archived and dropped from the records. The Commit stops with the old file removed, and the system is
    // opened. In a Full Rescan run the incoming file, another ZIP around the same PDF, takes the old name at once and
    // is recorded there with no hash. It is not the old copy, whose bytes are those of the archived file: the record
    // stays with it and the file is not removed. pdf: the dropped record gave the hash of the PDF in the ZIP.
    private static void RunShareMoveSettleOtherContainer(string parent, bool pdf)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-container" + (pdf ? "-pdf" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string old = OrganizeCyber + OrganizeName("Kept"),
                incoming = OrganizeCyber + OrganizeName("Incoming"),
                tag = "an exact duplicate, the incoming file kept";
            byte[] bytes = AddSharedFile(fixture, old, tag),
                again = OtherZipFor(old, tag);
            string recorded = pdf ? Sha256(TaggedPdf(tag)) : Sha256(bytes);
            Dictionary<string, object> dropped = AddRecord(fixture, old, recorded);
            Publish(fixture);
            string moved = (string)
                Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, old, "", false, recorded, false, true))[
                    "archived"
                ];
            fixture.Artifacts.Remove(dropped);
            string stopped = PublishStoppedAt(fixture, "move-retire");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && !File.Exists(SharePath(fixture, old))
                    && File.ReadAllBytes(SharePath(fixture, moved)).SequenceEqual(bytes)
                    && map.ContainsKey(moved)
                    && (string)map[moved]["retireSource"] == old,
                "The Commit stops with the old file removed, and opening the system finds the move done: "
                    + stopped
                    + " | "
                    + Json.Serialize(map)
            );
            File.WriteAllBytes(SharePath(fixture, incoming), again);
            fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, incoming, OrganizeName("Kept"), true);
            AddRecord(fixture, old, null);
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    MoveCount(result, "reviewed") == 0
                        && published.Count(path => path == old) == 1
                        && !published.Contains(moved)
                        && File.Exists(SharePath(fixture, old))
                        && File.ReadAllBytes(SharePath(fixture, old)).SequenceEqual(again)
                        && File.ReadAllBytes(SharePath(fixture, moved)).SequenceEqual(bytes)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0
                        && !LoggedMoves(fixture).Contains("left in place"),
                    "The kept incoming file, another ZIP around the same PDF, keeps its record and is not removed (Commit "
                        + commit
                        + (pdf ? ", the dropped record gave the PDF's hash" : "")
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // A Commit that changed no record did the move, removed the old file and stopped, and the system is opened: the
    // local copy still tracks the old name. Another file is then put there and recorded with no hash. That file is
    // not the old copy, which is gone: the record stays with it, and nothing lists it or says it was left in place.
    // again: where the Commit that has the record stops; the same request is then sent again. reopened: the system is
    // opened once more before it is.
    private static void RunShareMoveSettleReplacedAfterOpen(string parent, bool reopened, string again)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "sms-after-open" + (reopened ? "-open" : "") + (again == null ? "" : "-" + again.Split('-').Last())
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, opened, then replaced"),
                other = OtherZipFor(loose, "another file at the old name");
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "move-retire", true);
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && !File.Exists(SharePath(fixture, loose))
                    && map.ContainsKey(target)
                    && (string)map[target]["retireSource"] == loose,
                "Opening the system finds the move done and tracks the old name: " + Json.Serialize(map)
            );
            File.WriteAllBytes(SharePath(fixture, loose), other);
            AddRecord(fixture, loose, null);
            if (again != null)
            {
                stopped = PublishStoppedAt(fixture, again);
                fixture.Revision--;
            }
            else if (reopened)
            {
                fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
                fixture.Revision--;
            }
            if (reopened)
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    stopped != null
                        && stopped.Contains("Synthetic stop")
                        && MoveCount(result, "reviewed") == 0
                        && published.Count(path => path == loose) == 1
                        && !published.Contains(target)
                        && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(other)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0
                        && !LoggedMoves(fixture).Contains("left in place"),
                    "A record of another file put at a tracked old name stays there, and the file is not listed (Commit "
                        + commit
                        + (again == null ? "" : ", sent again after a stop at " + again)
                        + (reopened ? ", with the system opened again" : "")
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + Json.Serialize(ReviewItems(fixture))
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // A Commit that changed no record did the move, removed the old file and stopped. The file at the new name is then
    // overwritten by hand ("other": and recorded there with no hash, as the page records a file that Sync found;
    // "other-bare": with no record) or removed ("none"). The move is done and is not turned back to the old name, where
    // no file is: no published record names a path with no file, nothing is left for review, the file at the new name
    // is not touched, and one line says that it is not the file that was moved. archive: an archive instead of an
    // organize. reopened: the system is opened before the next Commit. again: where that Commit stops as well; the same
    // request sent again finishes it. edited: the Commit that stopped had changed a record, so the records file in the
    // system folder is newer than the local copy's starting point when the same request is sent again.
    private static void RunShareMoveSettleMovedFileReplaced(
        string parent,
        bool archive,
        bool reopened,
        string left,
        string again,
        bool edited
    )
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "sms-gone"
                + (archive ? "-a" : "-o")
                + (reopened ? "-r" : "")
                + "-"
                + left.Replace("other", "x")
                + (edited ? "-e" : "")
                + (again == null ? "" : "-" + again.Split('-').Last())
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, the moved file replaced");
            string target = archive
                ? (string)Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, loose))["archived"]
                : (string)Organize(fixture, loose, "DTA Training")["organized"];
            byte[] other = OtherZipFor(target, "another file at the new name");
            string stopped = PublishStoppedAt(fixture, "move-retire", !edited);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && !File.Exists(SharePath(fixture, loose))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes),
                "The Commit stops with the file moved and the old file removed: " + stopped
            );
            if (left == "none")
                File.Delete(SharePath(fixture, target));
            else
                File.WriteAllBytes(SharePath(fixture, target), other);
            if (left == "other")
                AddRecord(fixture, target, null);
            if (again != null)
                stopped = PublishStoppedAt(fixture, again);
            else if (reopened && !edited)
                fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            if (again != null || reopened || edited)
                fixture.Revision--;
            if (reopened)
            {
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                Assert(
                    again == "move-retire-map-written" || Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0,
                    "Opening the system does not settle a move whose new name holds another file: "
                        + LoggedMoves(fixture)
                );
            }
            string line =
                "COMMIT FILE MOVE ALREADY DONE: "
                + loose
                + " → "
                + target
                + (archive ? " (archive)" : " (organize)")
                + ": a Commit that stopped had moved the file there; "
                + (left == "none" ? "no file has that name now" : "another file has that name now");
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                string[] files = ArchiveFiles(fixture);
                Assert(
                    stopped != null
                        && stopped.Contains("Synthetic stop")
                        && MoveCount(result, "applied") == 0
                        && MoveCount(result, "reviewed") == 0
                        && published.All(path => File.Exists(SharePath(fixture, path)))
                        && published.Count(path => path == target) == (left == "other" ? 1 : 0)
                        && !published.Contains(loose)
                        && !File.Exists(SharePath(fixture, loose))
                        && (
                            left == "none"
                                ? !File.Exists(SharePath(fixture, target))
                                : File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                        )
                        && files.Length == (archive && left != "none" ? 1 : 0)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0
                        && Logged(fixture, "COMMIT FILE MOVE REVIEW") == 0
                        && Logged(fixture, "COMMIT FILE MOVES APPLIED") == 0
                        && Logged(fixture, line) == 1
                        && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 1,
                    "A move that a stopped Commit did is not turned back when its file was replaced since (Commit "
                        + commit
                        + ", "
                        + left
                        + (archive ? ", archive" : "")
                        + (reopened ? ", with the system opened again" : "")
                        + (edited ? ", after a Commit that changed a record" : "")
                        + (again == null ? "" : ", sent again after a stop at " + again)
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + Json.Serialize(ReviewItems(fixture))
                        + " | "
                        + String.Join(", ", published)
                        + " | "
                        + String.Join(", ", files)
                );
            }
        }
    }

    // The same for a file that a record names, with no local copy here: the stopped Commit wrote the record at the new
    // name and removed the old file, the file at the new name is overwritten by hand, and the same request is sent
    // again. The record is not turned back to the old name, where no file is, and nothing is left for review. Opening
    // the system first finds the move done from the records in the system folder.
    private static void RunShareMoveSettleRecordedFileReplaced(string parent, bool reopened)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-gone-rec" + (reopened ? "-r" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string old = OrganizeCyber + OrganizeName("Kept"),
                target = OrganizeTraining + OrganizeName("Kept");
            byte[] bytes = AddSharedFile(fixture, old, "recorded, moved, then replaced"),
                other = OtherZipFor(target, "another file at the new name");
            Dictionary<string, object> record = AddRecord(fixture, old, Sha256(bytes));
            Publish(fixture);
            Assert(Equals(Organize(fixture, old, "DTA Training")["queued"], true), "The organize is queued.");
            PointArtifact(record, target);
            string stopped = PublishStoppedAt(fixture, "move-retire");
            fixture.Revision--;
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && !File.Exists(SharePath(fixture, old))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes),
                "The Commit stops with the file moved and the old file removed: " + stopped
            );
            File.WriteAllBytes(SharePath(fixture, target), other);
            if (reopened)
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    MoveCount(result, "applied") == 0
                        && MoveCount(result, "reviewed") == 0
                        && published.Count(path => path == target) == 1
                        && !published.Contains(old)
                        && published.All(path => File.Exists(SharePath(fixture, path)))
                        && !File.Exists(SharePath(fixture, old))
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0
                        && Logged(fixture, "COMMIT FILE MOVE REVIEW") == 0
                        && Logged(fixture, "COMMIT FILE MOVES APPLIED") == 0
                        && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 1,
                    "A recorded move that a stopped Commit did is not turned back when its file was replaced since (Commit "
                        + commit
                        + (reopened ? ", with the system opened again" : "")
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + Json.Serialize(ReviewItems(fixture))
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // A recorded file with no local copy here, whose record gives the hash of the PDF in the ZIP, is organized. The
    // Commit stops with its records written and both files in place, and the system is opened: the move is done, and
    // the local copy tracks the old copy with the recorded hash, which is not the hash of the file itself. The next
    // Commit still knows the old copy by the bytes of the file at the new name, and removes it.
    private static void RunShareMoveSettleOldCopyOfPdfRecord(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-pdf-record");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string old = OrganizeCyber + OrganizeName("Kept"),
                target = OrganizeTraining + OrganizeName("Kept"),
                tag = "recorded by the hash of its PDF";
            byte[] bytes = AddSharedFile(fixture, old, tag);
            Dictionary<string, object> record = AddRecord(fixture, old, Sha256(TaggedPdf(tag)));
            Publish(fixture);
            Assert(Equals(Organize(fixture, old, "DTA Training")["queued"], true), "The organize is queued.");
            PointArtifact(record, target);
            string stopped = PublishStoppedAt(fixture, "publication-manifest-committed");
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && File.ReadAllBytes(SharePath(fixture, old)).SequenceEqual(bytes)
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && map.ContainsKey(target)
                    && (string)map[target]["retireSource"] == old
                    && (string)map[target]["retireSha256"] == Sha256(TaggedPdf(tag)),
                "Opening the system finds the move done and tracks the old copy with the recorded hash: "
                    + stopped
                    + " | "
                    + Json.Serialize(map)
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                MoveCount(result, "retired") == 1
                    && published.Count(path => path == target) == 1
                    && !published.Contains(old)
                    && !File.Exists(SharePath(fixture, old))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReviewItems(fixture).Length == 0
                    && !LoggedMoves(fixture).Contains("left in place"),
                "The old copy of a file recorded by its PDF's hash is removed after the system was opened: "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
                    + " | "
                    + Json.Serialize(ReviewItems(fixture))
            );
        }
    }

    // A recorded file is organized, and the Commit stops with its records written. The page still has the old name
    // and sends its record there: the record follows the file, and the old copy is removed. The same bytes are then
    // put back at the old name by hand, and the page sends the old name again. The old name of a file that a record
    // named is not one a record stays at with a file put there since (only that of a file no record named is,
    // ShareMoveName.Moved): the record follows the moved file again, and the file put back is not touched.
    private static void RunShareMoveSettleRecordedNameFollowed(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-recorded-name");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string old = OrganizeCyber + OrganizeName("Kept"),
                target = OrganizeTraining + OrganizeName("Kept");
            byte[] bytes = AddSharedFile(fixture, old, "recorded, its old name used again");
            Dictionary<string, object> record = AddRecord(fixture, old, Sha256(bytes));
            Publish(fixture);
            Assert(Equals(Organize(fixture, old, "DTA Training")["queued"], true), "The organize is queued.");
            PointArtifact(record, target);
            string stopped = PublishStoppedAt(fixture, "publication-manifest-committed");
            fixture.Revision--;
            PointArtifact(record, old);
            Dictionary<string, object> result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && MoveCount(result, "applied") == 1
                    && published.Count(path => path == target) == 1
                    && !published.Contains(old)
                    && !File.Exists(SharePath(fixture, old)),
                "A record at the old name of a move the stopped Commit did follows the file: "
                    + MoveLines(result)
                    + " | "
                    + String.Join(", ", published)
            );
            File.WriteAllBytes(SharePath(fixture, old), bytes);
            for (int commit = 1; commit <= 2; commit++)
            {
                result = Publish(fixture);
                published = ReadOnlyPaths(fixture);
                Assert(
                    MoveCount(result, "reviewed") == 0
                        && published.Count(path => path == target) == 1
                        && !published.Contains(old)
                        && File.ReadAllBytes(SharePath(fixture, old)).SequenceEqual(bytes)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0,
                    "A record sent again at the old name of a recorded file follows the moved file (Commit "
                        + commit
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // Publishes while reached runs at each stop point of the Commit.
    private static Dictionary<string, object> PublishWatched(MoveFixture fixture, Action<string> reached)
    {
        PortableStorage.StageReachedForTests = reached;
        try
        {
            return Publish(fixture);
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
        }
    }

    // A Commit that changed no record did the move, removed the old file and stopped, and the file at the new name was
    // then overwritten by hand. While the same request is sent again, the moved file's bytes are put back at the old
    // name, after Commit planned the move and before it removes old copies. The new name does not hold the file, so
    // the one at the old name is no old copy of it: it stays, here and at the next Commit.
    private static void RunShareMoveSettleOldNameFilledAgain(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-filled");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, replaced, back at the old name");
            string target = (string)Organize(fixture, loose, "DTA Training")["organized"];
            string stopped = PublishStoppedAt(fixture, "move-retire", true);
            byte[] other = OtherZipFor(target, "another file at the new name");
            File.WriteAllBytes(SharePath(fixture, target), other);
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = PublishWatched(
                    fixture,
                    stage =>
                    {
                        if (stage == "move-names-kept")
                            File.WriteAllBytes(SharePath(fixture, loose), bytes);
                    }
                );
                Assert(
                    stopped != null
                        && stopped.Contains("Synthetic stop")
                        && MoveCount(result, "applied") == 0
                        && MoveCount(result, "reviewed") == 0
                        && File.Exists(SharePath(fixture, loose))
                        && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                        && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 1
                        && LoggedMoves(fixture).Contains("another file has that name now")
                        && ReviewItems(fixture).Length == 0,
                    "A file put at the old name of a move whose new name holds another file is not removed (Commit "
                        + commit
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    // A Document this computer committed is not in the records any more, and its file is archived, which Commit does
    // with no record. That Commit changed no record, did the archive, removed the old file and stopped; the archived
    // file was then overwritten by hand. The local copy still has the Document, so the Commit sent again puts it
    // back under the next free archive name instead of finishing the move with the other file.
    private static void RunShareMoveSettleArchivePutBack(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-put-back");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            Dictionary<string, object> dropped = CommitDocument(fixture, "Dropped");
            string source = (string)dropped["path"];
            fixture.Artifacts.Remove(dropped);
            Publish(fixture);
            Dictionary<string, object> queued = Decode(
                fixture.Storage.ArchiveEvidence(
                    fixture.SystemId,
                    source,
                    "",
                    false,
                    (string)dropped["sha256"],
                    false,
                    true
                )
            );
            string target = (string)queued["archived"],
                again = target.Replace(".pdf.zip", "_1.pdf.zip");
            string stopped = PublishStoppedAt(fixture, "move-retire", true);
            byte[] moved = File.ReadAllBytes(SharePath(fixture, target)),
                other = OtherZipFor(target, "another file at the archive name");
            File.WriteAllBytes(SharePath(fixture, target), other);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                Equals(queued["queued"], true)
                    && stopped != null
                    && stopped.Contains("Synthetic stop")
                    && !File.Exists(SharePath(fixture, source))
                    && MoveCount(result, "applied") == 1
                    && MoveCount(result, "healed") == 1
                    && MoveCount(result, "reviewed") == 0
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                    && File.Exists(SharePath(fixture, again))
                    && File.ReadAllBytes(SharePath(fixture, again)).SequenceEqual(moved)
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "An archive whose file was replaced is put back from the local copy under the next free name: "
                    + Json.Serialize(queued)
                    + " | "
                    + stopped
                    + " | "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
                    + " | "
                    + String.Join(", ", ArchiveFiles(fixture))
            );
        }
    }

    // A Document this computer committed is organized, and the Commit that wrote its record at the new name and removed
    // the old file stopped. The file at the new name was then overwritten by hand, and the same request is sent again.
    // The move is finished as it is, and the local evidence map keeps no size and time of the file at the new name as
    // those of the Document: that file is not the one Commit put there.
    private static void RunShareMoveSettleCommittedFileReplaced(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-gone-own");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Recorded");
            string source = (string)artifact["path"],
                target = (string)Organize(fixture, source, "DTA Training")["organized"];
            PointArtifact(artifact, target);
            string stopped = PublishStoppedAt(fixture, "move-retire");
            byte[] other = OtherZipFor(target, "another file at the new name");
            File.WriteAllBytes(SharePath(fixture, target), other);
            fixture.Revision--;
            Dictionary<string, object> result = Publish(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && !File.Exists(SharePath(fixture, source))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                    && MoveCount(result, "reviewed") == 0
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 1
                    && LoggedMoves(fixture).Contains("another file has that name now")
                    && map.ContainsKey(target)
                    && !map[target].ContainsKey("sharedLength")
                    && !map[target].ContainsKey("sharedLastWriteUtcTicks"),
                "The size and time of another file at the new name are not kept as the Document's: "
                    + stopped
                    + " | "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
                    + " | "
                    + Json.Serialize(map)
            );
        }
    }

    // A stopped Commit did the move, the system was opened, and another file was put at the old name and recorded
    // there. That record stays with its file. While Commit removes old copies, the file cannot be read: Commit cannot
    // tell that it is not the old copy, so the old name stays listed. Once the file can be read, the next Commit
    // finds that it is another file, and nothing is listed.
    private static void RunShareMoveSettleOldNameLocked(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-old-locked");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, opened, replaced, then locked"),
                other = OtherZipFor(loose, "another file at the old name");
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "move-retire", true);
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            File.WriteAllBytes(SharePath(fixture, loose), other);
            AddRecord(fixture, loose, null);
            FileStream locked = null;
            Dictionary<string, object> result;
            try
            {
                result = PublishWatched(
                    fixture,
                    stage =>
                    {
                        if (stage == "publication-manifest-committed")
                            locked = Lock(fixture, loose);
                    }
                );
            }
            finally
            {
                if (locked != null)
                    locked.Dispose();
            }
            string[] published = ReadOnlyPaths(fixture);
            Dictionary<string, object> review = ReviewOf(fixture, target);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && locked != null
                    && published.Count(path => path == loose) == 1
                    && !published.Contains(target)
                    && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(other)
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && review != null
                    && (string)review["action"] == "retire-skipped"
                    && (string)review["source"] == loose,
                "An old name whose file cannot be read while old copies are removed stays listed: "
                    + MoveLines(result)
                    + " | "
                    + Json.Serialize(ReviewItems(fixture))
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    // A rename of a file no record names waits here. Another operator does the same rename, records the file under its
    // new name and commits. Opening the system here finds the move done from those records and from the file at the new
    // name, with no journal of a Commit of this computer; the next Commit has nothing to move.
    private static void RunShareMoveSettleRecordedElsewhere(string parent, bool hashed)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-rec-else" + (hashed ? "-h" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeCyber + OrganizeName("LooseA"),
                line =
                    "COMMIT FILE MOVE ALREADY DONE: "
                    + loose
                    + " → "
                    + target
                    + " (rename): the records in the system folder name the new path";
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, renamed and recorded by another operator");
            Rename(fixture, loose, OrganizeName("LooseA"));
            OtherOperator(
                fixture,
                parent,
                elsewhere =>
                {
                    Rename(elsewhere, loose, OrganizeName("LooseA"));
                    AddRecord(elsewhere, target, hashed ? Sha256(bytes) : null);
                    Publish(elsewhere);
                }
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                LedgerCount(map) == 0 && map.ContainsKey(target) && (string)map[target]["retireSource"] == loose,
                "Opening the system finds a move done that another operator did and recorded: " + Json.Serialize(map)
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                MoveCount(result, "applied") == 0
                    && MoveCount(result, "reviewed") == 0
                    && published.Count(path => path == target) == 1
                    && !File.Exists(SharePath(fixture, loose))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && Logged(fixture, line) == 1
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 1
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReviewItems(fixture).Length == 0,
                "The next Commit has nothing to move, and one line says so: "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }

    // A rename left for review here is then done by another operator, whose record gives no hash. Opening the system
    // finds that move done and drops the review, with one line. state: "same", a file that a record with no hash
    // names, as after a Sync, which was locked at this computer's Commit; "bare", the same with review data that does
    // not say whether a record named the file; "changed", that file was changed by hand, so its hash is not the one
    // this computer knows; "locked", the file at the new name cannot be read when the system is opened, so the review
    // stays through a Commit and goes the next time the system is opened; "loose", a file no record named; "unwritten", as
    // "same", with the line of the review not in the audit log yet, so the line that the move was done replaces it.
    private static void RunShareMoveSettleReviewDoneElsewhere(string parent, string state)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-rev-" + state);
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string source = OrganizeCyber + OrganizeName("Found"),
                target = OrganizeCyber + OrganizeName("FoundA");
            byte[] bytes = AddSharedFile(fixture, source, "found, its rename left for review");
            Dictionary<string, object> record = state == "loose" ? null : AddRecord(fixture, source, null);
            if (record != null)
                Publish(fixture);
            Rename(fixture, source, OrganizeName("FoundA"));
            if (record != null)
                PointArtifact(record, target);
            if (state == "changed")
            {
                bytes = OtherZipFor(source, "changed by hand");
                File.WriteAllBytes(SharePath(fixture, source), bytes);
                Publish(fixture);
            }
            else
                using (Lock(fixture, source))
                    if (state == "unwritten")
                        PublishWithBusyLog(fixture);
                    else
                        Publish(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                map.ContainsKey(source)
                    && File.Exists(MoveAuditFile(fixture)) == (state == "unwritten")
                    && Equals(ReviewOf(fixture, source)["recordsNamedSource"], record != null)
                    && ReadOnlyPaths(fixture).Contains(source) == (record != null),
                "The rename is left for review: " + LoggedMoves(fixture)
            );
            if (state == "bare")
            {
                ((Dictionary<string, object>)map[source]["shareMoveReview"]).Remove("recordsNamedSource");
                InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            }
            FileStream locked = null;
            try
            {
                OtherOperator(
                    fixture,
                    parent,
                    elsewhere =>
                    {
                        Rename(elsewhere, source, OrganizeName("FoundA"));
                        if (record != null)
                            PointArtifact(record, target);
                        else
                            record = AddRecord(elsewhere, target, null);
                        Publish(elsewhere);
                        Assert(
                            ReadOnlyPaths(elsewhere).Contains(target)
                                && !File.Exists(SharePath(elsewhere, source))
                                && File.ReadAllBytes(SharePath(elsewhere, target)).SequenceEqual(bytes),
                            "The other operator does the rename: " + LoggedMoves(elsewhere)
                        );
                        if (state == "locked")
                            locked = Lock(elsewhere, target);
                    }
                );
            }
            finally
            {
                if (locked != null)
                    locked.Dispose();
            }
            if (state == "locked")
            {
                Assert(
                    ReviewOf(fixture, source) != null,
                    "A review whose new name holds a file that cannot be read stays: "
                        + Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId))
                );
                Publish(fixture);
                Assert(
                    ReviewOf(fixture, source) != null && ReadOnlyPaths(fixture).Contains(target),
                    "A Commit made while that review stays keeps the record at the new name: "
                        + String.Join(", ", ReadOnlyPaths(fixture))
                );
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            }
            Assert(
                ReviewItems(fixture).Length == 0,
                "Opening the system drops the review of a move that another operator did ("
                    + state
                    + "): "
                    + Json.Serialize(ReviewItems(fixture))
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                published.Count(path => path == target) == 1
                    && !published.Contains(source)
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 1
                    && Logged(fixture, "COMMIT FILE MOVE REVIEW") == (state == "unwritten" ? 0 : 1)
                    && ReviewItems(fixture).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "The next Commit keeps the record with the file, and one line says that the move was done ("
                    + state
                    + "): "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    // A rename of a recorded file is left for review here because the file was locked. Another operator puts another
    // file at the new name and records that one with no hash instead of this file, which stays where it is. Opening the
    // system does not take that record for this move: the review stays, and no line says that the move was done.
    private static void RunShareMoveSettleReviewOfOtherFile(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "sms-rev-other");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string source = OrganizeCyber + OrganizeName("Found"),
                target = OrganizeCyber + OrganizeName("FoundA");
            byte[] bytes = AddSharedFile(fixture, source, "found, its rename left for review"),
                other = null;
            Dictionary<string, object> record = AddRecord(fixture, source, null);
            Publish(fixture);
            Rename(fixture, source, OrganizeName("FoundA"));
            PointArtifact(record, target);
            using (Lock(fixture, source))
                Publish(fixture);
            OtherOperator(
                fixture,
                parent,
                elsewhere =>
                {
                    other = AddSharedFile(elsewhere, target, "another operator's file at the new name");
                    PointArtifact(record, target);
                    Publish(elsewhere);
                }
            );
            for (int commit = 0; commit <= 1; commit++)
            {
                if (commit == 1)
                    Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    ReviewOf(fixture, source) != null
                        && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0
                        && published.Count(path => path == target) == 1
                        && !published.Contains(source)
                        && File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(bytes)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other),
                    "A record of another file at the new name does not end the review (Commit "
                        + commit
                        + "): "
                        + LoggedMoves(fixture)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }
}
