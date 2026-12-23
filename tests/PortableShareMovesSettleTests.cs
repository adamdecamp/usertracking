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
}
