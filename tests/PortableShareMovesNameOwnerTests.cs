using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A record that gives no hash, at a name that a moved file gave up or was meant to have and that another file has now
// (local-first PR 9a, PortableShareMovesNameOwner.cs): it stays with the file that has the name, in the Commit that does
// the move, in the ones after it, and in one that stops and is sent again. The fixture is in
// PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunShareMoveNameOwner(string parent)
    {
        foreach (string kind in new[] { "plain", "archive", "recorded", "both", "older", "local" })
            RunShareMoveNameUsedAgain(parent, kind, null, false);
        foreach (bool opened in new[] { false, true })
        foreach (
            string stop in new[]
            {
                "publication-prepared",
                "publication-manifest-committed",
                "move-names-kept",
                "move-retire-map-written",
                "publication-local-finalize",
            }
        )
        foreach (string kind in new[] { "plain", "both" })
            RunShareMoveNameUsedAgain(parent, kind, stop, opened);
        RunShareMoveNameUsedAgain(parent, "older", "move-retire-map-written", false);
        RunShareMoveNameUsedAgain(parent, "local", "move-retire-map-written", false);
        foreach (string kind in new[] { "chained", "review", "kept", "kept-first" })
        foreach (bool recorded in new[] { false, true })
            RunShareMoveNameTakenInRescan(parent, kind, recorded, null, false);
        foreach (string kind in new[] { "chained", "review", "kept" })
        foreach (string stop in new[] { "publication-prepared", "move-retire-map-written" })
            RunShareMoveNameTakenInRescan(parent, kind, false, stop, false);
        RunShareMoveNameTakenInRescan(parent, "review", false, "publication-manifest-committed", true);
        foreach (string stop in new[] { null, "move-names-kept", "move-retire-map-written" })
            RunShareMoveReviewedNameUsed(parent, stop);
        foreach (string stop in new[] { null, "publication-prepared", "move-names-kept", "move-retire-map-written" })
            RunShareMoveNameUsedByReviewed(parent, stop);
        RunShareMoveNameUsedByReviewed(parent, "publication-local-finalize");
        foreach (string stop in new[] { null, "move-retire-map-written", "publication-local-finalize" })
        foreach (bool recorded in new[] { false, true })
            RunShareMoveNameOfOlderReview(parent, stop, recorded);
        foreach (string stop in new[] { "publication-prepared", "publication-local-finalize" })
        foreach (string then in new[] { "renamed", "archived", "removed" })
        foreach (bool recorded in new[] { false, true })
            RunShareMoveNameOfNewerReview(parent, stop, then, recorded);
        foreach (
            string stop in new[] { "publication-prepared", "move-retire-map-written", "publication-local-finalize" }
        )
            RunShareMoveTwoKeptNames(parent, stop);
        foreach (bool organized in new[] { false, true })
            RunShareMoveUndoAtRecordedName(parent, organized);
        RunShareMoveUndoTakenName(parent);
    }

    // The next Commit, or, with stop, one that stops there and is then sent again, or sent after the system was opened.
    private static Dictionary<string, object> PublishAgain(MoveFixture fixture, string stop, bool opened)
    {
        if (stop == null)
            return Publish(fixture);
        string stopped = PublishStoppedAt(fixture, stop);
        Assert(stopped != null && stopped.Contains("Synthetic stop"), "The Commit stops at " + stop + ": " + stopped);
        if (opened)
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
        else
            fixture.Revision--;
        Dictionary<string, object> result = null;
        string failure = RefusalMessage(() => result = Publish(fixture));
        Assert(failure == null, "A Commit that stopped at " + stop + " is finished: " + failure);
        return result;
    }

    // One file is renamed to Bb and that is corrected to Cc before any Commit. Another file is then renamed to Bb, and
    // the page records it there with no hash, as Sync does. Commit moves both, and the record names the second file.
    // kind: "plain", neither file had a record; "archive", the first is archived instead of renamed again; "recorded",
    // the second had a record with no hash and is published once before; "both", the first is recorded at Cc with no
    // hash too; "older", the request still has the first file's record at Bb, with its hash, which follows that file;
    // "local", the first is a committed Document with a copy in the local copy. stop and opened: PublishAgain.
    private static void RunShareMoveNameUsedAgain(string parent, string kind, string stop, bool opened)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smo-" + kind + (stop == null ? "" : "-" + stop.Split('-').Last()) + (opened ? "-o" : "")
        );
        using (fixture.Storage)
        {
            Dictionary<string, object> document = CommitDocument(fixture, "Aa");
            string first = kind == "local" ? (string)document["path"] : OrganizeCyber + OrganizeName("First"),
                second = OrganizeCyber + OrganizeName("Xx"),
                between = OrganizeCyber + OrganizeName("Bb"),
                last = OrganizeCyber + OrganizeName("Cc");
            byte[] one = kind == "local"
                    ? File.ReadAllBytes(SharePath(fixture, first))
                    : AddSharedFile(fixture, first, "the file that gave the name up"),
                two = AddSharedFile(fixture, second, "the file that has the name now");
            Dictionary<string, object> record = null;
            if (kind == "recorded")
            {
                record = AddRecord(fixture, second, null);
                Publish(fixture);
            }
            Rename(fixture, first, OrganizeName("Bb"));
            if (kind == "archive")
                last = (string)Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, between))["archived"];
            else
                Rename(fixture, between, OrganizeName("Cc"));
            Dictionary<string, object> queued = Rename(fixture, second, OrganizeName("Bb"));
            if (kind == "local")
                document.Remove("sha256");
            if (kind == "local")
                PointArtifact(document, last);
            if (kind == "both")
                AddRecord(fixture, last, null);
            if (kind == "older")
                AddRecord(fixture, between, Sha256(one));
            if (record == null)
                AddRecord(fixture, between, null);
            else
                PointArtifact(record, between);
            bool named = kind == "both" || kind == "older" || kind == "local";
            Dictionary<string, object> result = PublishAgain(fixture, stop, opened);
            for (int commit = 1; commit <= (kind == "older" ? 1 : 3); commit++)
            {
                if (commit > 1)
                    result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    Equals(queued["queued"], true)
                        && published.Count(path => path == between) == 1
                        && published.Count(path => path == last) == (named ? 1 : 0)
                        && published.All(path => File.Exists(SharePath(fixture, path)))
                        && File.ReadAllBytes(SharePath(fixture, last)).SequenceEqual(one)
                        && File.ReadAllBytes(SharePath(fixture, between)).SequenceEqual(two)
                        && !File.Exists(SharePath(fixture, first))
                        && !File.Exists(SharePath(fixture, second))
                        && ReviewItems(fixture).Length == 0
                        && !LoggedMoves(fixture).Contains("not moved")
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                    "A record of the file that has a name now stays with it, not with the file that gave the name up ("
                        + kind
                        + (stop == null ? "" : (opened ? ", opened after a stop at " : ", sent again after ") + stop)
                        + ", Commit "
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

    // A Full Rescan run renames at once and leaves nothing in the local evidence map. It gives another file the name
    // Bb, and the page records that file there with no hash. kind: "chained", a move from First through Bb to Cc was
    // committed before; "review", the rename of First to Bb was left for review, as the file was locked; "kept", the
    // same and then Keep Where It Is, which does not send the page's record back to First; "kept-first", Keep Where It
    // Is came before the run. The record stays at Bb with the other file. recorded: First has a record with no hash as
    // well. stop and opened: PublishAgain.
    private static void RunShareMoveNameTakenInRescan(
        string parent,
        string kind,
        bool recorded,
        string stop,
        bool opened
    )
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smo-scan-"
                + kind
                + (recorded ? "-r" : "")
                + (stop == null ? "" : "-" + stop.Split('-').Last())
                + (opened ? "-o" : "")
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string first = OrganizeCyber + OrganizeName("First"),
                second = OrganizeCyber + OrganizeName("Xx"),
                name = OrganizeCyber + OrganizeName("Bb"),
                last = kind == "chained" ? OrganizeCyber + OrganizeName("Cc") : first;
            byte[] one = AddSharedFile(fixture, first, "the file with the earlier move"),
                two = AddSharedFile(fixture, second, "the file the run renames");
            Dictionary<string, object> record = recorded ? AddRecord(fixture, first, null) : null;
            if (recorded)
                Publish(fixture);
            Rename(fixture, first, OrganizeName("Bb"));
            if (kind == "chained")
            {
                Rename(fixture, name, OrganizeName("Cc"));
                if (recorded)
                    PointArtifact(record, last);
                Publish(fixture);
            }
            else
            {
                if (recorded)
                    PointArtifact(record, name);
                using (Lock(fixture, first))
                    Publish(fixture);
                Assert(ReviewOf(fixture, first) != null, "The locked file is left for review: " + LoggedMoves(fixture));
                if (recorded)
                    PointArtifact(record, first);
            }
            Dictionary<string, object> kept =
                kind == "kept-first" ? PostReview(fixture, "dismiss", first, first) : null;
            fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, second, OrganizeName("Bb"), true);
            AddRecord(fixture, name, null);
            if (kind == "kept")
            {
                fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
                kept = PostReview(fixture, "dismiss", first, first);
                Assert(!kept.ContainsKey("from"), "The page's record is not sent back: " + Json.Serialize(kept));
            }
            Dictionary<string, object> result = PublishAgain(fixture, stop, opened);
            for (int commit = 1; commit <= 2; commit++)
            {
                if (commit > 1)
                    result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    published.Count(path => path == name) == 1
                        && published.Count(path => path == last) == (recorded ? 1 : 0)
                        && File.ReadAllBytes(SharePath(fixture, last)).SequenceEqual(one)
                        && File.ReadAllBytes(SharePath(fixture, name)).SequenceEqual(two)
                        && (ReviewOf(fixture, first) != null) == (kind == "review"),
                    "A record of a file that a Full Rescan gave the name stays with it ("
                        + kind
                        + (recorded ? ", recorded" : "")
                        + (stop == null ? "" : ", stopped at " + stop)
                        + ", Commit "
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

    // The rename of a file to Bb was left for review, as the file was locked. Another file is then renamed to Bb, which
    // waits, and is recorded there with no hash. The Commit that moves it publishes that record at Bb, also when it
    // stops (stop) after its move left the local evidence map and the same request is sent again.
    private static void RunShareMoveReviewedNameUsed(string parent, string stop)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smo-reviewed" + (stop == null ? "" : "-" + stop.Split('-').Last())
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string first = OrganizeCyber + OrganizeName("First"),
                second = OrganizeCyber + OrganizeName("Xx"),
                name = OrganizeCyber + OrganizeName("Bb");
            byte[] one = AddSharedFile(fixture, first, "the file left for review"),
                two = AddSharedFile(fixture, second, "the file that gets the name");
            Rename(fixture, first, OrganizeName("Bb"));
            using (Lock(fixture, first))
                Publish(fixture);
            Dictionary<string, object> queued = Rename(fixture, second, OrganizeName("Bb"));
            AddRecord(fixture, name, null);
            Dictionary<string, object> result = PublishAgain(fixture, stop, false);
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                Equals(queued["queued"], true)
                    && published.Count(path => path == name) == 1
                    && !published.Contains(first)
                    && File.ReadAllBytes(SharePath(fixture, first)).SequenceEqual(one)
                    && File.ReadAllBytes(SharePath(fixture, name)).SequenceEqual(two)
                    && ReviewOf(fixture, first) != null,
                "A record of the file that got a reviewed name stays with it ("
                    + stop
                    + "): "
                    + MoveLines(result)
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    // As RunShareMoveNameUsedAgain, with the second file locked during the Commit: its rename to Bb is left for review,
    // and its record goes back to its old name with it, not to the file that gave Bb up. stop: that Commit stops there,
    // and the same request, which still names Bb, is sent again.
    private static void RunShareMoveNameUsedByReviewed(string parent, string stop)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smo-locked" + (stop == null ? "" : "-" + stop.Split('-').Last()));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string first = OrganizeCyber + OrganizeName("First"),
                second = OrganizeCyber + OrganizeName("Xx"),
                between = OrganizeCyber + OrganizeName("Bb"),
                last = OrganizeCyber + OrganizeName("Cc");
            byte[] one = AddSharedFile(fixture, first, "the file that gave the name up"),
                two = AddSharedFile(fixture, second, "the locked file that was meant to have it");
            Rename(fixture, first, OrganizeName("Bb"));
            Rename(fixture, between, OrganizeName("Cc"));
            Rename(fixture, second, OrganizeName("Bb"));
            Dictionary<string, object> record = AddRecord(fixture, between, null);
            string stopped = null;
            using (Lock(fixture, second))
                if (stop == null)
                    Publish(fixture);
                else
                    stopped = PublishStoppedAt(fixture, stop);
            if (stop != null)
                fixture.Revision--;
            for (int commit = 1; commit <= 2; commit++)
            {
                if (commit == 2)
                    PointArtifact(record, second);
                string failure = stop == null && commit == 1 ? null : RefusalMessage(() => Publish(fixture));
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    (stop == null || (stopped != null && stopped.Contains("Synthetic stop")))
                        && failure == null
                        && published.Count(path => path == second) == 1
                        && !published.Contains(between)
                        && !published.Contains(last)
                        && File.ReadAllBytes(SharePath(fixture, last)).SequenceEqual(one)
                        && File.ReadAllBytes(SharePath(fixture, second)).SequenceEqual(two)
                        && ReviewItems(fixture).Length == 1
                        && ReviewOf(fixture, second) != null
                        && Logged(fixture, "COMMIT FILE MOVE REVIEW") == 1,
                    "The record of a file whose move is left for review goes back with it ("
                        + stop
                        + ", Commit "
                        + commit
                        + "): "
                        + failure
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // The rename of a file to Bb was left for review long ago. Another file, recorded with no hash, is renamed to Bb and
    // then to Cc, and the page saved its record at Bb only. The Commit points that record at Cc, and so does the same
    // request sent again, after that Commit stopped (stop) or finished: the older review does not take the record.
    // recorded: the file left for review has a record with no hash as well.
    private static void RunShareMoveNameOfOlderReview(string parent, string stop, bool recorded)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smo-older-review" + (stop == null ? "" : "-" + stop.Split('-').Last()) + (recorded ? "-r" : "")
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string first = OrganizeCyber + OrganizeName("First"),
                second = OrganizeCyber + OrganizeName("Xx"),
                between = OrganizeCyber + OrganizeName("Bb"),
                last = OrganizeCyber + OrganizeName("Cc");
            byte[] one = AddSharedFile(fixture, first, "the file renamed twice"),
                two = AddSharedFile(fixture, second, "the file left for review");
            Dictionary<string, object> record = AddRecord(fixture, first, null),
                reviewed = recorded ? AddRecord(fixture, second, null) : null;
            Publish(fixture);
            Rename(fixture, second, OrganizeName("Bb"));
            if (recorded)
                PointArtifact(reviewed, between);
            using (Lock(fixture, second))
                Publish(fixture);
            if (recorded)
                PointArtifact(reviewed, second);
            Rename(fixture, first, OrganizeName("Bb"));
            PointArtifact(record, between);
            Rename(fixture, between, OrganizeName("Cc"));
            string stopped = stop == null ? null : PublishStoppedAt(fixture, stop);
            if (stop == null)
                Publish(fixture);
            else
                fixture.Revision--;
            for (int commit = 1; commit <= 2; commit++)
            {
                string failure = RefusalMessage(() => Publish(fixture));
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    (stop == null || (stopped != null && stopped.Contains("Synthetic stop")))
                        && failure == null
                        && published.Count(path => path == last) == 1
                        && published.Count(path => path == second) == (recorded ? 1 : 0)
                        && !published.Contains(between)
                        && File.ReadAllBytes(SharePath(fixture, last)).SequenceEqual(one)
                        && File.ReadAllBytes(SharePath(fixture, second)).SequenceEqual(two)
                        && ReviewOf(fixture, second) != null,
                    "An older review does not take the record of a file that had the name since ("
                        + stop
                        + (recorded ? ", recorded" : "")
                        + ", sent again "
                        + commit
                        + "): "
                        + failure
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // A file was renamed to Bb and then to Cc, and is recorded at Cc. A second file, recorded with no hash, is renamed
    // to Bb and recorded there, but is locked: its rename is left for review and that Commit stops (stop). Before the
    // next Commit the first file moves on (then), so it has no record at Cc either. The record at Bb is still the
    // second file's and goes back to its old name. The first file is moved to Cc by the Commit that stops, or, for a stop
    // before the records are written, by one before it. recorded: it had a record before it was renamed.
    private static void RunShareMoveNameOfNewerReview(string parent, string stop, string then, bool recorded)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smo-newer-" + then + "-" + stop.Split('-').Last() + (recorded ? "-r" : "")
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string first = OrganizeCyber + OrganizeName("First"),
                second = OrganizeCyber + OrganizeName("Xx"),
                between = OrganizeCyber + OrganizeName("Bb"),
                last = OrganizeCyber + OrganizeName("Cc"),
                now = last;
            byte[] one = AddSharedFile(fixture, first, "the file that moves on"),
                two = AddSharedFile(fixture, second, "the locked file");
            Dictionary<string, object> reviewed = AddRecord(fixture, second, null),
                record = recorded ? AddRecord(fixture, first, null) : null;
            Publish(fixture);
            Rename(fixture, first, OrganizeName("Bb"));
            Rename(fixture, between, OrganizeName("Cc"));
            if (recorded)
                PointArtifact(record, last);
            else
                record = AddRecord(fixture, last, null);
            if (stop == "publication-prepared")
                Publish(fixture);
            Rename(fixture, second, OrganizeName("Bb"));
            PointArtifact(reviewed, between);
            string stopped;
            using (Lock(fixture, second))
                stopped = PublishStoppedAt(fixture, stop);
            fixture.Revision--;
            if (then == "renamed")
            {
                now = OrganizeCyber + OrganizeName("Dd");
                Rename(fixture, last, OrganizeName("Dd"));
            }
            if (then == "archived")
                now = (string)Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, last))["archived"];
            if (then == "removed")
                fixture.Artifacts.Remove(record);
            else
                PointArtifact(record, now);
            string failure = RefusalMessage(() => Publish(fixture));
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && failure == null
                    && published.Count(path => path == second) == 1
                    && !published.Contains(between)
                    && published.Count(path => path == now) == (then == "removed" ? 0 : 1)
                    && File.ReadAllBytes(SharePath(fixture, now)).SequenceEqual(one)
                    && File.ReadAllBytes(SharePath(fixture, second)).SequenceEqual(two)
                    && ReviewItems(fixture).Length == 1
                    && ReviewOf(fixture, second) != null,
                "The record of a file left for review goes back with it when the file that gave the name up moved on ("
                    + stop
                    + ", "
                    + then
                    + (recorded ? ", recorded" : "")
                    + "): "
                    + failure
                    + " | "
                    + LoggedMoves(fixture)
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    // A file is renamed to Bb, to Dd and to Cc, and the page saved its record at Dd only. A second file, recorded with no
    // hash, is renamed to Bb and recorded there, but is locked. The Commit stops, and the same request is sent again
    // twice: each time the first record goes to Cc and the second one back to its old name.
    private static void RunShareMoveTwoKeptNames(string parent, string stop)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smo-two-kept-" + stop.Split('-').Last());
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string first = OrganizeCyber + OrganizeName("First"),
                second = OrganizeCyber + OrganizeName("Xx"),
                between = OrganizeCyber + OrganizeName("Bb"),
                later = OrganizeCyber + OrganizeName("Dd"),
                last = OrganizeCyber + OrganizeName("Cc");
            byte[] one = AddSharedFile(fixture, first, "the file renamed three times"),
                two = AddSharedFile(fixture, second, "the locked file");
            Dictionary<string, object> record = AddRecord(fixture, first, null),
                reviewed = AddRecord(fixture, second, null);
            Publish(fixture);
            Rename(fixture, first, OrganizeName("Bb"));
            Rename(fixture, between, OrganizeName("Dd"));
            PointArtifact(record, later);
            Rename(fixture, later, OrganizeName("Cc"));
            Rename(fixture, second, OrganizeName("Bb"));
            PointArtifact(reviewed, between);
            string stopped;
            using (Lock(fixture, second))
                stopped = PublishStoppedAt(fixture, stop);
            fixture.Revision--;
            for (int commit = 1; commit <= 2; commit++)
            {
                string failure = RefusalMessage(() => Publish(fixture));
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    stopped != null
                        && stopped.Contains("Synthetic stop")
                        && failure == null
                        && published.Count(path => path == last) == 1
                        && published.Count(path => path == second) == 1
                        && !published.Contains(between)
                        && !published.Contains(later)
                        && File.ReadAllBytes(SharePath(fixture, last)).SequenceEqual(one)
                        && File.ReadAllBytes(SharePath(fixture, second)).SequenceEqual(two),
                    "Two kept names of one file do not take the record of a file left for review ("
                        + stop
                        + ", sent again "
                        + commit
                        + "): "
                        + failure
                        + " | "
                        + LoggedMoves(fixture)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // The page has recorded a file at the name of its waiting move, then renames it, cannot save the records and renames
    // it back, as the Document Renamer does. The name it goes back to is not taken by the file's own record: the move
    // back is queued, and Commit moves the file to where the record names it. organized: the first move is an organize,
    // else a rename.
    private static void RunShareMoveUndoAtRecordedName(string parent, bool organized)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smo-undo" + (organized ? "-org" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Aa");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                waiting = organized ? OrganizeTraining + OrganizeName("Loose") : OrganizeCyber + OrganizeName("Bb"),
                renamed = waiting.Substring(0, waiting.LastIndexOf('/') + 1) + OrganizeName("Cc");
            byte[] bytes = AddSharedFile(fixture, loose, "renamed and renamed back before Commit");
            if (organized)
                Organize(fixture, loose, "DTA Training");
            else
                Rename(fixture, loose, OrganizeName("Bb"));
            AddRecord(fixture, waiting, null);
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            Dictionary<string, object> forth = Rename(fixture, waiting, OrganizeName("Cc")),
                back = Rename(fixture, renamed, Path.GetFileName(waiting));
            Assert(
                forth.ContainsKey("queued")
                    && back.ContainsKey("queued")
                    && !back.ContainsKey("collision")
                    && (string)back["renamed"] == waiting,
                "A waiting move goes back to the name its own record has: "
                    + Json.Serialize(forth)
                    + " | "
                    + Json.Serialize(back)
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && published.Count(path => path == waiting) == 1
                    && !published.Contains(renamed)
                    && !File.Exists(SharePath(fixture, renamed))
                    && File.ReadAllBytes(SharePath(fixture, waiting)).SequenceEqual(bytes),
                "Commit moves the file to the name its record has: "
                    + MoveLines(result)
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    // A waiting move does not go back to a name it had when something else has it now: another file whose rename waits,
    // a record of another Document, or a file on the system folder, also when a record names the moving file ("found").
    private static void RunShareMoveUndoTakenName(string parent)
    {
        foreach (string by in new[] { "move", "record", "file", "found" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "smo-undo-" + by);
            using (fixture.Storage)
            {
                CommitDocument(fixture, "Aa");
                string loose = OrganizeCyber + OrganizeName("Loose"),
                    other = OrganizeCyber + OrganizeName("Xx"),
                    name = OrganizeCyber + OrganizeName("Bb"),
                    renamed = OrganizeCyber + OrganizeName("Cc");
                AddSharedFile(fixture, loose, "renamed twice");
                AddSharedFile(fixture, other, "the other file");
                Dictionary<string, object> record = by == "found" ? AddRecord(fixture, loose, null) : null;
                if (record != null)
                    Publish(fixture);
                Rename(fixture, loose, OrganizeName("Bb"));
                Rename(fixture, name, OrganizeName("Cc"));
                if (by == "move")
                    Rename(fixture, other, OrganizeName("Bb"));
                if (by == "file" || by == "found")
                    File.Move(SharePath(fixture, other), SharePath(fixture, name));
                if (record != null)
                    PointArtifact(record, renamed);
                AddRecord(fixture, name, by == "record" ? Sha256(TaggedPdf("another Document")) : null);
                fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
                Dictionary<string, object> back = Rename(fixture, renamed, OrganizeName("Bb"));
                Assert(
                    back.ContainsKey("collision")
                        && Equals(back["collision"], true)
                        && (string)back["existing"] == name
                        && (string)back["renamed"] == renamed,
                    "A name something else has is not given back (" + by + "): " + Json.Serialize(back)
                );
            }
        }
    }
}
