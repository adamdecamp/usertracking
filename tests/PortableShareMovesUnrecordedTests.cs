using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

// Organize and Rename of a file on the system folder that no record names (local-first PR 9a,
// PortableShareMovesOrganize.cs and PortableShareMoveSource.cs): the move is queued with one read of the file and
// nothing is written there; Commit applies it with neither name in the records, and does not read the whole file again
// while its size and time are unchanged. Also the size and time in the local evidence map, and new paths that are too
// long. The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunShareMoveUnrecorded(string parent)
    {
        RunShareMoveUnrecordedApplied(parent);
        RunShareMoveUnrecordedRefusals(parent);
        RunShareMoveUnrecordedReviews(parent);
        RunShareMoveUnrecordedRecords(parent);
        foreach (string back in new[] { null, "zip", "new", "hash" })
        foreach (bool archived in new[] { false, true })
            RunShareMoveUnrecordedBackAtOldName(parent, archived, back);
        foreach (bool bare in new[] { false, true })
        foreach (bool referenced in new[] { false, true })
            RunShareMoveUnrecordedOldCopyFollowed(parent, referenced, bare, null);
        RunShareMoveUnrecordedOldCopyFollowed(parent, true, false, "sent");
        RunShareMoveUnrecordedOldCopyFollowed(parent, true, false, "opened");
        foreach (bool reopened in new[] { false, true })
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
            RunShareMoveUnrecordedStoppedThenReplaced(parent, reopened, again);
        foreach (bool reopened in new[] { false, true })
            RunShareMoveUnrecordedOldNameUsedAgain(parent, reopened);
        RunShareMoveUnrecordedOldCopyLocked(parent);
        RunShareMoveUnrecordedStopped(parent, false);
        RunShareMoveUnrecordedStopped(parent, true);
        RunShareMoveUnrecordedReplacesMissing(parent, false);
        RunShareMoveUnrecordedReplacesMissing(parent, true);
        RunShareMoveUnrecordedStoppedLocked(parent);
        RunShareMoveUnrecordedStoppedAgain(parent);
        RunShareMoveUnrecordedStoppedMany(parent);
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "move-retire", false, null);
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "publication-manifest-committed", false, null);
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "publication-manifest-committed", true, null);
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "move-retire", false, "move-retire");
        RunShareMoveUnrecordedStoppedThenRecorded(
            parent,
            "publication-manifest-committed",
            false,
            "move-retire-map-written"
        );
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "move-retire-map-written", false, null);
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "move-retire-map-written", false, null, true);
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "move-retire", false, null, true);
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "publication-manifest-committed", false, null, true);
        RunShareMoveUnrecordedStoppedThenRecorded(parent, "publication-manifest-committed", true, null, true);
        foreach (
            string again in new[]
            {
                "moves-staging",
                "publication-prepared",
                "publication-manifest-committed",
                "move-retire",
            }
        )
            RunShareMoveUnrecordedStoppedThenRecorded(parent, "move-retire", false, again, true);
        RunShareMoveUnrecordedReservedFolder(parent);
        RunShareMoveRecordedReservedFolder(parent);
        RunShareMoveUnrecordedNameTaken(parent);
        RunShareMoveUnrecordedSameFileAtNewName(parent);
        RunShareMoveUnrecordedSecondOperator(parent);
        foreach (bool second in new[] { false, true })
            RunShareMoveUnrecordedFileAtNewName(parent, second);
        foreach (bool pinned in new[] { false, true })
            RunShareMoveUnrecordedOwnCopyChained(parent, pinned);
        foreach (string kind in new[] { "rename", "organize", "both" })
        foreach (bool stopped in new[] { false, true })
            RunShareMoveUnrecordedDoneElsewhere(parent, kind, stopped);
        foreach (string put in new[] { null, "before", "after" })
            RunShareMoveUnrecordedEarlierName(parent, put, null);
        RunShareMoveUnrecordedEarlierName(parent, "before", "move-retire-map-written");
        foreach (bool opened in new[] { false, true })
        foreach (
            string again in new[]
            {
                null,
                "moves-staging",
                "publication-prepared",
                "publication-manifest-committed",
                "move-names-kept",
            }
        )
            RunShareMoveUnrecordedNameRecordedElsewhere(parent, again, opened);
        foreach (string again in new[] { null, "publication-prepared", "move-names-kept" })
            RunShareMoveUnrecordedReviewKeepsOwnRecord(parent, false, again);
        RunShareMoveUnrecordedReviewKeepsOwnRecord(parent, true, null);
        RunShareMoveUnrecordedRetryReadsAgain(parent);
        RunShareMoveUnrecordedRetryNameTaken(parent);
        RunShareMoveUnrecordedChains(parent);
        RunShareMoveUnrecordedStamps(parent);
        RunShareMoveUnrecordedStampFields(parent);
        RunShareMoveUnrecordedLongPaths(parent);
        RunShareMoveUnrecordedLocalLongPath(parent);
    }

    private static Dictionary<string, object> Organize(MoveFixture fixture, string path, string folder)
    {
        return Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, path, folder));
    }

    // How often the whole file was read or hashed.
    private static int FullReads(MoveFixture fixture, string[] touches, string relative)
    {
        string path = SharePath(fixture, relative);
        return touches.Count(touch => SweepSame(touch, "read " + path) || SweepSame(touch, "hash " + path));
    }

    // A rename, a rename again (batched, as Sync sends it), a REWORK marker cleared, an organize, and an organize of a
    // loose PDF at the top of its organization folder. Before Commit the system folder is untouched and each file is read
    // once; the read routes find it under its new name. Commit applies the four moves with no full read of any old file.
    private static void RunShareMoveUnrecordedApplied(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                renamed = OrganizeCyber + OrganizeName("LooseRenamed"),
                batched = OrganizeCyber + OrganizeName("LooseBatched"),
                marked = OrganizeCyber + "REWORK_" + OrganizeName("Marked"),
                cleared = OrganizeCyber + OrganizeName("Marked"),
                sorting = OrganizeCyber + OrganizeName("Sorting"),
                sorted = OrganizeTraining + OrganizeName("Sorting"),
                pdfName = "Sample_Pdf_(GOV)_DTA_Training_02JAN2026.pdf",
                pdf = "Organizations/GOV/" + pdfName,
                pdfSorted = OrganizeTraining + pdfName;
            string[] sources =  { loose, marked, sorting, pdf },
                targets =  { batched, cleared, sorted, pdfSorted };
            foreach (string source in sources.Take(3))
                AddSharedFile(fixture, source, "unrecorded " + Path.GetFileName(source));
            File.WriteAllBytes(SharePath(fixture, pdf), TaggedPdf("unrecorded pdf"));
            byte[][] bytes = sources.Select(source => File.ReadAllBytes(SharePath(fixture, source))).ToArray();
            Dictionary<string, object>[] answers = null;
            string[] touches = Touches(
                () =>
                    answers = new[]
                    {
                        Rename(fixture, loose, OrganizeName("LooseRenamed")),
                        NormalizeBatchItem(fixture, renamed, OrganizeName("LooseBatched")),
                        Rename(fixture, marked, OrganizeName("Marked")),
                        OrganizeBatchItem(fixture, sorting, "DTA Training"),
                        Organize(fixture, pdf, "DTA Training"),
                    },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                (string)answers[0]["renamed"] == renamed
                    && (string)answers[1]["renamed"] == batched
                    && (string)answers[2]["renamed"] == cleared
                    && (string)answers[3]["organized"] == sorted
                    && (string)answers[4]["organized"] == pdfSorted
                    && answers.All(answer => Equals(answer["queued"], true) && Equals(answer["unrecorded"], true))
                    && LedgerCount(map) == 4
                    && targets.All(target =>
                        Equals(map[target]["shareMoveRecordsNamedSource"], false)
                        && map[target].ContainsKey("shareMoveSourceLength")
                        && map[target].ContainsKey("shareMoveSourceTicks")
                    ),
                "Moves of files no record names are queued: " + Json.Serialize(answers) + " " + Json.Serialize(map)
            );
            Assert(
                ShareWrites(touches).Length == 0
                    && sources.All(source => FullReads(fixture, touches, source) == 1)
                    && sources
                        .Select(
                            (source, index) => File.ReadAllBytes(SharePath(fixture, source)).SequenceEqual(bytes[index])
                        )
                        .All(same => same)
                    && targets.All(target => !File.Exists(SharePath(fixture, target))),
                "Before Commit the system folder is untouched and each file was read once: "
                    + String.Join(", ", touches)
            );
            Assert(
                targets
                    .Select(
                        (target, index) =>
                            fixture.Storage.ReadRelativeFile(fixture.SystemId, target).SequenceEqual(bytes[index])
                    )
                    .All(same => same),
                "The new names read the files where they still are."
            );
            Dictionary<string, object> result = null;
            touches = Touches(() => result = Publish(fixture), fixture.Shared);
            Assert(
                MoveCount(result, "applied") == 4
                    && MoveCount(result, "reviewed") == 0
                    && sources.All(source => FullReads(fixture, touches, source) == 0)
                    && sources.All(source => !File.Exists(SharePath(fixture, source)))
                    && targets
                        .Select(
                            (target, index) => File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes[index])
                        )
                        .All(same => same)
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId)
                        .Values.All(entry => !entry.ContainsKey("shareMoveOnly")),
                "Commit applies them without reading the old files again: "
                    + MoveLines(result)
                    + " "
                    + String.Join(", ", touches)
            );
            Assert(
                ReadOnlyPaths(fixture).Length == 1
                    && sources.All(source =>
                        Logged(fixture, "LEGACY HASH: " + source + " hashed from the system folder") == 1
                    ),
                "The records name none of them, and each read has one line: " + LoggedMoves(fixture)
            );
        }
    }

    // Nothing is queued and nothing is written for: an organize of an invalid file, a file that is gone, and a change of
    // letter case only, which the queue code answers itself. A file directly under Organizations/ has no organization
    // folder; the route's own branch answers it.
    private static void RunShareMoveUnrecordedRefusals(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-refusals");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string invalid = OrganizeCyber + OrganizeName("Invalid"),
                loose = OrganizeCyber + OrganizeName("Loose"),
                upper = OrganizeName("LOOSE");
            AddSharedFile(fixture, loose, "unrecorded case");
            File.WriteAllBytes(SharePath(fixture, invalid), Encoding.UTF8.GetBytes("not a ZIP"));
            string refused = null,
                gone = null,
                goneCaseOnly = null;
            Dictionary<string, object> caseOnly = null;
            string[] touches = Touches(
                () =>
                {
                    refused = RefusalMessage(() => Organize(fixture, invalid, "DTA Training"));
                    gone = RefusalMessage(() =>
                        Organize(fixture, OrganizeCyber + OrganizeName("Gone"), "DTA Training")
                    );
                    caseOnly = Rename(fixture, loose, upper);
                    goneCaseOnly = RefusalMessage(() =>
                        Rename(fixture, OrganizeCyber + OrganizeName("Gone"), OrganizeName("GONE"))
                    );
                },
                fixture.Shared
            );
            Assert(
                refused != null
                    && refused.StartsWith("InvalidDataException: ", StringComparison.Ordinal)
                    && gone == "FileNotFoundException: The selected evidence file no longer exists."
                    && goneCaseOnly == gone
                    && Equals(caseOnly["collision"], true)
                    && (string)caseOnly["renamed"] == loose
                    && (string)caseOnly["existing"] == OrganizeCyber + upper
                    && !caseOnly.ContainsKey("queued")
                    && ShareWrites(touches).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && File.Exists(SharePath(fixture, invalid)),
                "An invalid file, a missing one and a case-only rename are answered with nothing queued: "
                    + refused
                    + " | "
                    + gone
                    + " | "
                    + goneCaseOnly
                    + " | "
                    + Json.Serialize(caseOnly)
                    + " "
                    + String.Join(", ", touches)
            );
            string top = "Organizations/" + OrganizeName("Top");
            AddSharedFile(fixture, top, "unrecorded top");
            RefusalMessage(() => Organize(fixture, top, "DTA Training"));
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A file with no organization folder is never queued."
            );
        }
    }

    // What Commit leaves for review, with the file where it was: a name taken on the system folder, a file that changed,
    // also one that kept its size and time (the copy's hash finds it), a file that is gone, and a relabel, which belongs to
    // a user's record. The audit line does not say that records keep the file. Try Again moves the first once its name is
    // free.
    private static void RunShareMoveUnrecordedReviews(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-reviews");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string taken = OrganizeCyber + OrganizeName("Taken"),
                changed = OrganizeCyber + OrganizeName("Changed"),
                hidden = OrganizeCyber + OrganizeName("Hidden"),
                gone = OrganizeCyber + OrganizeName("Gone"),
                relabeled = OrganizeCyber + OrganizeName("Relabel"),
                renamed = OrganizeCyber + OrganizeName("Rename"),
                takenTarget = OrganizeTraining + OrganizeName("Taken"),
                takenName = OrganizeCyber + OrganizeName("RenameTaken");
            foreach (string source in new[] { taken, changed, hidden, gone, relabeled, renamed })
                AddSharedFile(fixture, source, "unrecorded " + Path.GetFileName(source));
            foreach (string source in new[] { taken, changed, hidden, gone })
                Assert(Equals(Organize(fixture, source, "DTA Training")["queued"], true), "Queued: " + source);
            Assert(
                Equals(Relabel(fixture, relabeled, "GOV", RelabeledName("Relabel2", "GOV"), null)["queued"], true),
                "The relabel is queued."
            );
            Assert(
                Equals(Rename(fixture, renamed, OrganizeName("RenameTaken"))["queued"], true),
                "The rename is queued."
            );
            AddSharedFile(fixture, takenName, "somebody else's name");
            byte[] other = AddSharedFile(fixture, takenTarget, "somebody else's file");
            AddSharedFile(fixture, changed, "changed later, with another length");
            string hiddenPath = SharePath(fixture, hidden);
            DateTime time = File.GetLastWriteTimeUtc(hiddenPath);
            byte[] hiddenBytes = File.ReadAllBytes(hiddenPath);
            hiddenBytes[hiddenBytes.Length / 2] ^= 1;
            File.WriteAllBytes(hiddenPath, hiddenBytes);
            File.SetLastWriteTimeUtc(hiddenPath, time);
            File.Delete(SharePath(fixture, gone));
            Dictionary<string, object> result = Publish(fixture);
            string lines = MoveLines(result);
            Func<string, string, string> line = (source, rest) => "COMMIT FILE MOVE REVIEW: " + source + " → " + rest;
            string[] expected =
            {
                line(taken, takenTarget + " (organize) not moved: name taken on the system folder"),
                line(
                    changed,
                    OrganizeTraining + OrganizeName("Changed") + " (organize) not moved: changed on the system folder"
                ),
                line(
                    hidden,
                    OrganizeTraining + OrganizeName("Hidden") + " (organize) not moved: changed on the system folder"
                ),
                line(
                    gone,
                    OrganizeTraining + OrganizeName("Gone") + " (organize) not moved: missing on the system folder"
                ),
                line(
                    relabeled,
                    OrganizeCyber + RelabeledName("Relabel2", "GOV") + " (relabel) not moved: no record names this file"
                ),
                line(renamed, takenName + " (rename) not moved: name taken on the system folder"),
            };
            Assert(
                MoveCount(result, "applied") == 0
                    && MoveCount(result, "reviewed") == 6
                    && Strings(result["moveLines"]).OrderBy(item => item).SequenceEqual(expected.OrderBy(item => item))
                    && File.ReadAllBytes(SharePath(fixture, takenTarget)).SequenceEqual(other)
                    && File.ReadAllBytes(hiddenPath).SequenceEqual(hiddenBytes)
                    && new[] { taken, changed, relabeled }.All(source => File.Exists(SharePath(fixture, source)))
                    && !Directory.GetFiles(fixture.Shared, "*.tmp*", SearchOption.AllDirectories).Any(),
                "Moves that cannot be done are left for review and change no file: " + lines
            );
            var reviewed = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                new[] { taken, changed, hidden, gone, relabeled }.All(source =>
                    !reviewed[source].ContainsKey("shareMoveSourceLength")
                    && !reviewed[source].ContainsKey("shareMoveSourceTicks")
                ),
                "A move left for review keeps no size and time: " + Json.Serialize(reviewed)
            );
            File.Delete(SharePath(fixture, takenTarget));
            PostReview(fixture, "retry", taken, taken);
            result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.Exists(SharePath(fixture, takenTarget))
                    && !File.Exists(SharePath(fixture, taken)),
                "Try Again moves the file once its name is free: " + MoveLines(result)
            );
        }
    }

    // Records made while the move waits decide as they do for a recorded file: one at the new name gets the move, one at
    // the old name cancels it. An archive chained onto the rename is applied with no record.
    private static void RunShareMoveUnrecordedRecords(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-records");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string adopted = OrganizeCyber + OrganizeName("Adopted"),
                stays = OrganizeCyber + OrganizeName("Stays"),
                archived = OrganizeCyber + OrganizeName("Archived"),
                target = OrganizeTraining + OrganizeName("Adopted");
            byte[] adoptedBytes = AddSharedFile(fixture, adopted, "unrecorded adopted"),
                staysBytes = AddSharedFile(fixture, stays, "unrecorded stays");
            AddSharedFile(fixture, archived, "unrecorded archived");
            Organize(fixture, adopted, "DTA Training");
            Organize(fixture, stays, "DTA Training");
            Rename(fixture, archived, OrganizeName("Archived2"));
            string archive = (string)
                Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, OrganizeCyber + OrganizeName("Archived2")))[
                    "archived"
                ];
            AddRecord(fixture, target, Sha256(adoptedBytes));
            AddRecord(fixture, stays, Sha256(staysBytes));
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 0
                    && MoveLines(result) == "COMMIT FILE MOVE CANCELLED: records still name " + stays
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(adoptedBytes)
                    && !File.Exists(SharePath(fixture, adopted))
                    && File.ReadAllBytes(SharePath(fixture, stays)).SequenceEqual(staysBytes)
                    && File.Exists(SharePath(fixture, archive))
                    && !File.Exists(SharePath(fixture, archived))
                    && ReadOnlyPaths(fixture).Contains(target)
                    && ReadOnlyPaths(fixture).Contains(stays),
                "A record made at the new name gets the move, one at the old name cancels it: " + MoveLines(result)
            );
        }
    }

    // A file no record names was moved and committed, and its old name is kept for a record made there (a page that
    // still has that name). A file is at the old name again and is recorded there: that record names the file it is
    // next to, so it stays, and the file at the new name is not given a record. back: null, the same bytes, recorded
    // with their hash; "zip", another ZIP around the same PDF, and "new", other bytes, both recorded with no hash, as
    // the page records a file that Sync found. "hash": other bytes, and the record gives the hash of the file that was
    // moved; it names that file and follows it, at both Commits, and the file at the old name gets no record.
    // archived: a collision's Exact Duplicate with the incoming file kept. The old file, which was recorded, is
    // archived and dropped from the records; in a Full Rescan run the incoming file then takes its name at once.
    private static void RunShareMoveUnrecordedBackAtOldName(string parent, bool archived, string back)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            (archived ? "smu-back-archive" : "smu-back-organize") + (back == null ? "" : "-" + back)
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string old = OrganizeCyber + OrganizeName("Kept"),
                incoming = OrganizeCyber + OrganizeName("Incoming"),
                moved = OrganizeTraining + OrganizeName("Kept"),
                tag = "unrecorded, back at its old name";
            byte[] bytes = AddSharedFile(fixture, old, tag),
                again = back == null
                    ? bytes
                    : TimestampedEvidenceZip(
                        Path.GetFileName(old).Replace(".pdf.zip", ".pdf"),
                        TaggedPdf(back == "zip" ? tag : "another file at the old name"),
                        5
                    );
            bool follows = back == "hash";
            string recorded = back == null || follows ? Sha256(bytes) : null;
            if (archived)
            {
                Dictionary<string, object> dropped = AddRecord(fixture, old, recorded);
                Publish(fixture);
                moved = (string)
                    Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, old, "", false, recorded, false, true))[
                        "archived"
                    ];
                fixture.Artifacts.Remove(dropped);
            }
            else
                Organize(fixture, old, "DTA Training");
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && !File.Exists(SharePath(fixture, old))
                    && File.ReadAllBytes(SharePath(fixture, moved)).SequenceEqual(bytes)
                    && !ReadOnlyPaths(fixture).Contains(old)
                    && !ReadOnlyPaths(fixture).Contains(moved),
                "Commit moves the file that no record names: " + MoveLines(result)
            );
            if (archived)
            {
                File.WriteAllBytes(SharePath(fixture, incoming), again);
                fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, incoming, OrganizeName("Kept"), true);
            }
            else
                File.WriteAllBytes(SharePath(fixture, old), again);
            AddRecord(fixture, old, recorded);
            // The second Commit is after the kept name was dropped.
            for (int commit = 1; commit <= 2; commit++)
            {
                result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    MoveCount(result, "applied") == 0
                        && MoveCount(result, "reviewed") == 0
                        && MoveLines(result) == ""
                        && published.Contains(follows ? moved : old)
                        && !published.Contains(follows ? old : moved)
                        && File.ReadAllBytes(SharePath(fixture, old)).SequenceEqual(again)
                        && File.ReadAllBytes(SharePath(fixture, moved)).SequenceEqual(bytes)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                    "A record made at the old name is published with the file it names (Commit "
                        + commit
                        + (archived ? ", archive" : ", organize")
                        + (back == null ? "" : ", " + back)
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // The old copy of such a move is still on the system folder, because it could not be removed: it waits to be
    // removed, or it was left in place for a record of another Document and is listed for review. A record of this
    // Document made at the old name follows the file to its new name, as it does when the old copy is gone.
    // referenced: the second of the two. bare: the record gives no hash, as the page records a file that Sync found.
    // kept: the Commit that has the record stops after it wrote its records, the operator answers the review with
    // Keep Where It Is, and the same request is sent again ("sent"), or after the system was opened ("opened"): it is
    // finished, with the same records. The page's next Commit, which still names the old path, follows the file too.
    private static void RunShareMoveUnrecordedOldCopyFollowed(string parent, bool referenced, bool bare, string kept)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            (referenced ? "smu-old-copy-listed" : "smu-old-copy-waits") + (bare ? "-bare" : "") + (kept ?? "")
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, its old copy stays");
            Organize(fixture, loose, "DTA Training");
            Dictionary<string, object> result;
            if (referenced)
            {
                PublishStoppedAt(fixture, "publication-manifest-committed", true);
                AddRecord(fixture, loose, Sha256(Encoding.UTF8.GetBytes("another Document")));
                result = Publish(fixture);
            }
            else
                using (Pin(fixture, loose))
                    result = Publish(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                MoveCount(result, "applied") == 1
                    && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && (referenced ? ReviewOf(fixture, target) != null : (string)map[target]["retireSource"] == loose),
                "The old copy stays on the system folder and the local copy tracks it: "
                    + MoveLines(result)
                    + " | "
                    + Json.Serialize(map)
            );
            AddRecord(fixture, loose, bare ? null : Sha256(bytes));
            if (kept != null)
            {
                string stopped = PublishStoppedAt(fixture, "publication-manifest-committed");
                fixture.Revision--;
                PostReview(fixture, "dismiss", target, loose);
                Assert(
                    stopped != null
                        && stopped.Contains("Synthetic stop")
                        && ReadOnlyPaths(fixture).Contains(target)
                        && ReviewOf(fixture, target) == null
                        && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes),
                    "The Commit stops with its records written, and the old copy is kept where it is: " + stopped
                );
                if (kept == "opened")
                    fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            }
            for (int commit = 1; commit <= 2; commit++)
            {
                result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    MoveCount(result, "reviewed") == 0
                        && published.Count(path => path == target) == 1
                        && published.Count(path => path == loose) == (referenced ? 1 : 0)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                        && File.Exists(SharePath(fixture, loose)) == referenced,
                    "A record made at the name of an old copy follows the file while it is tracked, and when it is kept (Commit "
                        + commit
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // A Commit that changed no record did the move, removed the old file and stopped. A file with other bytes is then
    // put at the old name and recorded there with no hash, as the page records a file that Sync found. The move is
    // done and that file is not its old copy: the record stays with the file it is next to, the moved file gets none,
    // and the file at the old name is not touched or listed as an old copy. reopened: the system is opened before the
    // last Commit. again: where the Commit that has the record stops as well; the same request sent again finishes it.
    private static void RunShareMoveUnrecordedStoppedThenReplaced(string parent, bool reopened, string again)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smu-replaced" + (reopened ? "-reopen" : "") + (again == null ? "" : "-" + again.Split('-').Last())
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, then replaced"),
                other = TimestampedEvidenceZip(
                    Path.GetFileName(loose).Replace(".pdf.zip", ".pdf"),
                    TaggedPdf("another file at the old name"),
                    5
                );
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "move-retire", true);
            Assert(
                stopped != null && stopped.Contains("Synthetic stop") && !File.Exists(SharePath(fixture, loose)),
                "The Commit stops with the old file removed: " + stopped
            );
            File.WriteAllBytes(SharePath(fixture, loose), other);
            AddRecord(fixture, loose, null);
            if (again != null)
                stopped = PublishStoppedAt(fixture, again);
            else if (reopened)
                fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            if (again != null || reopened)
                fixture.Revision--;
            if (reopened)
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            // The second Commit is the page's next one, which still names the old path.
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    stopped != null
                        && stopped.Contains("Synthetic stop")
                        && MoveCount(result, "reviewed") == 0
                        && Logged(fixture, "COMMIT FILE MOVE CANCELLED") == 0
                        && published.Contains(loose)
                        && !published.Contains(target)
                        && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(other)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0
                        && !LoggedMoves(fixture).Contains("left in place"),
                    "A record of another file put at the old name of a move the stopped Commit did stays there (Commit "
                        + commit
                        + (reopened ? ", with the system opened again" : "")
                        + (again == null ? "" : ", sent again after a stop at " + again)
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

    // Two files that no record names have the same old name, one after the other. The first is organized and
    // committed. The second is put at that name and organized, and its Commit stops after the move, with the old copy
    // still there. A record made at the old name then, with no hash, follows the second file: the kept name of the
    // first does not make its old copy another file, so the old copy is removed.
    private static void RunShareMoveUnrecordedOldNameUsedAgain(string parent, bool reopened)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-name-again" + (reopened ? "-reopen" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                first = OrganizeTraining + OrganizeName("Loose"),
                second = OrganizeAgreement + OrganizeName("Loose");
            byte[] one = AddSharedFile(fixture, loose, "the first file at the name");
            Organize(fixture, loose, "DTA Training");
            Dictionary<string, object> result = Publish(fixture);
            byte[] two = AddSharedFile(fixture, loose, "the second file at the name");
            Organize(fixture, loose, "User Agreement");
            string stopped = PublishStoppedAt(fixture, "publication-manifest-committed", true);
            Assert(
                MoveCount(result, "applied") == 1
                    && stopped != null
                    && stopped.Contains("Synthetic stop")
                    && File.ReadAllBytes(SharePath(fixture, first)).SequenceEqual(one)
                    && File.ReadAllBytes(SharePath(fixture, second)).SequenceEqual(two)
                    && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(two),
                "The second Commit stops with its file copied and the old copy still there: " + stopped
            );
            AddRecord(fixture, loose, null);
            if (reopened)
            {
                fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
                fixture.Revision--;
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            }
            for (int commit = 1; commit <= 2; commit++)
            {
                result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    MoveCount(result, "reviewed") == 0
                        && published.Count(path => path == second) == 1
                        && !published.Contains(loose)
                        && !published.Contains(first)
                        && !File.Exists(SharePath(fixture, loose))
                        && File.ReadAllBytes(SharePath(fixture, first)).SequenceEqual(one)
                        && File.ReadAllBytes(SharePath(fixture, second)).SequenceEqual(two)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && ReviewItems(fixture).Length == 0,
                    "A record made at an old name two moved files had follows the one whose old copy is there (Commit "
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

    // The old copy of a moved file that no record named waits to be removed, and another program has it open while a
    // Commit has a record made at its name: the file cannot be read, and it is still taken for the old copy the local
    // copy tracks. The record follows the moved file, the Commit is done, and a later one removes the old copy.
    private static void RunShareMoveUnrecordedOldCopyLocked(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-old-copy-locked");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, its old copy is open elsewhere");
            Organize(fixture, loose, "DTA Training");
            using (Pin(fixture, loose))
                Publish(fixture);
            AddRecord(fixture, loose, null);
            Dictionary<string, object> result;
            using (Lock(fixture, loose))
                result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                published.Count(path => path == target) == 1
                    && !published.Contains(loose)
                    && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && (string)map[target]["retireSource"] == loose,
                "A record at the name of a tracked old copy that cannot be read follows the file: "
                    + MoveLines(result)
                    + " | "
                    + String.Join(", ", published)
                    + " | "
                    + Json.Serialize(map)
            );
            result = Publish(fixture);
            published = ReadOnlyPaths(fixture);
            Assert(
                published.Count(path => path == target) == 1
                    && !published.Contains(loose)
                    && !File.Exists(SharePath(fixture, loose))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "The old copy is removed once it can be: " + MoveLines(result) + " | " + String.Join(", ", published)
            );
        }
    }

    // unchanged: the records of the last request again.
    private static string PublishStoppedAt(MoveFixture fixture, string wanted, bool unchanged = false)
    {
        if (unchanged)
            fixture.Revision--;
        PortableStorage.StageReachedForTests = stage =>
        {
            if (stage == wanted)
                throw new IOException("Synthetic stop");
        };
        try
        {
            return RefusalMessage(() => Publish(fixture));
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
        }
    }

    // A Commit that stopped after it wrote the records and removed the old file (the map does not say so yet): the file
    // cannot be moved again before that Commit is finished or the system is opened, which finds the move done from the
    // journal. The file is then read, renamed and committed under its new name. edited: that Commit changed no record, so
    // the records file is as it was, and a record is edited before the system is opened: the edit is kept.
    private static void RunShareMoveUnrecordedStopped(string parent, bool edited)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-stopped" + (edited ? "-edited" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose"),
                again = OrganizeTraining + OrganizeName("LooseAgain");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped");
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "move-retire", edited);
            string[] refusals =
            {
                RefusalMessage(() => Rename(fixture, target, OrganizeName("LooseAgain"))),
                RefusalMessage(() => Organize(fixture, target, "DoD Cyber Cert")),
                RefusalMessage(() => fixture.Storage.ArchiveEvidence(fixture.SystemId, target)),
            };
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && !File.Exists(SharePath(fixture, loose))
                    && refusals.All(refusal =>
                        refusal
                        == "InvalidDataException: The last Commit stopped while it moved this file. Commit again, then change the file."
                    )
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1,
                "A move the stopped Commit did is not changed or cancelled: "
                    + stopped
                    + " | "
                    + String.Join(" | ", refusals)
            );
            if (edited)
                fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            string opened = fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                !edited
                    || opened.Contains("\"R" + (fixture.Revision - 1).ToString(CultureInfo.InvariantCulture) + "\""),
                "Opening the system keeps the edited record."
            );
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, target).SequenceEqual(bytes)
                    && Equals(Rename(fixture, target, OrganizeName("LooseAgain"))["queued"], true),
                "Opening the system finds the move done, and the file can be read and renamed."
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && File.ReadAllBytes(SharePath(fixture, again)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, target))
                    && !File.Exists(SharePath(fixture, loose))
                    && Logged(
                        fixture,
                        "COMMIT FILE MOVE ALREADY DONE: "
                            + loose
                            + " → "
                            + target
                            + " (organize): a Commit that stopped had moved the file there"
                    ) == 1,
                "The next Commit applies only the rename: " + LoggedMoves(fixture)
            );
        }
    }

    // The file of a record is gone from the system folder; the record is dropped, a copy that no record names is renamed to
    // its name and recorded there, all before a Commit. The records in the system folder still name that file, which does
    // not show that the move is done: opening the system leaves it waiting, and Commit does it. pointed: the record is
    // not dropped; it is pointed at the copy and saved, so the rename is of a file the local records name.
    private static void RunShareMoveUnrecordedReplacesMissing(string parent, bool pointed)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-" + (pointed ? "pointed" : "missing"));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string recorded = OrganizeCyber + OrganizeName("Missing"),
                loose = OrganizeCyber + OrganizeName("Copy");
            byte[] bytes = AddSharedFile(fixture, recorded, "recorded, then missing");
            Dictionary<string, object> dropped = AddRecord(fixture, recorded, Sha256(bytes));
            Publish(fixture);
            File.Move(SharePath(fixture, recorded), SharePath(fixture, loose));
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            if (pointed)
                PointArtifact(dropped, loose);
            else
                fixture.Artifacts.Remove(dropped);
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            Assert(
                Equals(Rename(fixture, loose, OrganizeName("Missing"))["queued"], true),
                "The copy is renamed to the name of the missing file."
            );
            if (pointed)
                PointArtifact(dropped, recorded);
            else
                AddRecord(fixture, recorded, Sha256(bytes));
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Assert(
                LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 1
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, recorded).SequenceEqual(bytes),
                "Opening the system leaves the move waiting: "
                    + Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId))
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveLines(result) == ""
                    && File.ReadAllBytes(SharePath(fixture, recorded)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, loose))
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0,
                "Commit puts the copy at the recorded name: " + LoggedMoves(fixture)
            );
        }
    }

    // The Commit sent again after that stop finds the file at its new name locked by another program. The old file is
    // gone, so the move is not turned back to the old name for review: the Commit stops, and the same one sent again
    // once the file is free finishes it.
    private static void RunShareMoveUnrecordedStoppedLocked(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-locked");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, then locked");
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "move-retire", true),
                locked;
            fixture.Revision--;
            using (Lock(fixture, target))
                locked = RefusalMessage(() => Publish(fixture));
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && !File.Exists(SharePath(fixture, loose))
                    && locked != null
                    && LedgerCount(map) == 1
                    && map.ContainsKey(target)
                    && ReviewOf(fixture, loose) == null,
                "A move the stopped Commit did is not left for review at its old name: "
                    + locked
                    + " | "
                    + Json.Serialize(map)
            );
            fixture.Revision--;
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "reviewed") == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && fixture.Storage.ReadRelativeFile(fixture.SystemId, target).SequenceEqual(bytes)
                    && Logged(fixture, "COMMIT FILE MOVE REVIEW") == 0,
                "The same Commit sent again finishes the move: " + MoveLines(result) + " | " + LoggedMoves(fixture)
            );
        }
    }

    // The Commit sent again after that stop also stops. No record had changed, so the records file did not either, and the
    // Commit starts over with a new journal, which still says that the move was done. A move queued after the first stop, which no
    // Commit did, can be changed.
    private static void RunShareMoveUnrecordedStoppedAgain(string parent)
    {
        foreach (string second in new[] { "moves-staging", "publication-prepared", "publication-evidence-verified" })
        {
            // A short id: the name of the stop would make the paths of the fixture's own Commit too long in a test
            // folder a few characters longer than this one.
            MoveFixture fixture = NewMoveFixture(parent, "smu-again-" + second.Split('-').Last());
            using (fixture.Storage)
            {
                CommitDocument(fixture, "Recorded");
                string loose = OrganizeCyber + OrganizeName("Loose"),
                    target = OrganizeTraining + OrganizeName("Loose"),
                    later = OrganizeCyber + OrganizeName("Later"),
                    laterTarget = OrganizeTraining + OrganizeName("Later");
                byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped twice"),
                    laterBytes = AddSharedFile(fixture, later, "unrecorded queued later");
                Organize(fixture, loose, "DTA Training");
                string first = PublishStoppedAt(fixture, "move-retire", true);
                Organize(fixture, later, "DTA Training");
                string again = PublishStoppedAt(fixture, second, true);
                string[] refusals =
                {
                    RefusalMessage(() => Rename(fixture, target, OrganizeName("LooseAgain"))),
                    RefusalMessage(() => Organize(fixture, target, "DoD Cyber Cert")),
                };
                Assert(
                    new[] { first, again }.All(stop => stop != null && stop.Contains("Synthetic stop"))
                        && !File.Exists(SharePath(fixture, loose))
                        && refusals.All(refusal =>
                            refusal
                            == "InvalidDataException: The last Commit stopped while it moved this file. Commit again, then change the file."
                        )
                        && Equals(Organize(fixture, laterTarget, "DoD Cyber Cert")["cancelled"], true),
                    "A move done by an earlier Commit is not changed after a stop at "
                        + second
                        + ": "
                        + String.Join(" | ", refusals)
                );
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                Assert(
                    LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && fixture.Storage.ReadRelativeFile(fixture.SystemId, target).SequenceEqual(bytes),
                    "Opening the system finds the move done after a stop at " + second + "."
                );
                Dictionary<string, object> result = Publish(fixture);
                Assert(
                    MoveCount(result, "applied") == 0
                        && MoveCount(result, "reviewed") == 0
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                        && File.ReadAllBytes(SharePath(fixture, later)).SequenceEqual(laterBytes)
                        && !File.Exists(SharePath(fixture, laterTarget))
                        && Logged(
                            fixture,
                            "COMMIT FILE MOVE ALREADY DONE: "
                                + loose
                                + " → "
                                + target
                                + " (organize): a Commit that stopped had moved the file there"
                        ) == 1,
                    "The next Commit has nothing more to move after a stop at " + second + ": " + LoggedMoves(fixture)
                );
            }
        }
    }

    // A Commit that changed no record did the move and stopped: at move-retire the old file is gone, at
    // publication-manifest-committed both files are there, at move-retire-map-written the move has left the local
    // evidence map too. A record is then made at the old name and Commit is sent without opening the system. The move
    // is done, so it is not cancelled: this Document's record follows the file to its new name and the old file is
    // removed, also when the page sends the old name again. other: the record has another Document's hash; it stays at
    // the old name, the old file is left for it and listed as an old copy. again: that Commit stops there too, and the
    // same request sent again finishes it. reopened: the system is opened before the last Commit, after the page saved
    // the record or after the Commit that stopped again. Opening finishes a move that still waits and leaves the
    // records as they are; the request, which still names the old path, follows the file.
    private static void RunShareMoveUnrecordedStoppedThenRecorded(
        string parent,
        string stage,
        bool other,
        string again,
        bool reopened = false
    )
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            (reopened ? "smu-reopen-" : "smu-recorded-")
                + stage.Split('-').Last()
                + (
                    other ? "-other"
                    : again == null ? ""
                    : reopened ? "-" + again.Split('-').Last()
                    : "-again"
                )
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded stopped, then recorded");
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, stage, true);
            AddRecord(fixture, loose, Sha256(other ? Encoding.UTF8.GetBytes("another Document") : bytes));
            if (again != null)
                stopped = stopped + PublishStoppedAt(fixture, again);
            else if (reopened)
                fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            if (again != null || reopened)
                fixture.Revision--;
            if (reopened)
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Dictionary<string, object> result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            string kept = other ? loose : target;
            // The Commit applies a move that still waits; opening the system had found it done.
            bool applies = !reopened && again != "move-retire-map-written" && stage != "move-retire-map-written",
                settled = reopened && stage != "move-retire-map-written";
            Assert(
                stopped != null
                    && stopped.Split(new[] { "Synthetic stop" }, StringSplitOptions.None).Length
                        == (again == null ? 2 : 3)
                    && MoveCount(result, "applied") == (applies ? 1 : 0)
                    && MoveCount(result, "reviewed") == 0
                    && Logged(fixture, "COMMIT FILE MOVE CANCELLED") == 0
                    && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == (settled ? 1 : 0)
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && File.Exists(SharePath(fixture, loose)) == other
                    && published.All(path => File.Exists(SharePath(fixture, path)))
                    && published.Contains(kept)
                    && published.Contains(other ? target : loose) == false
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && (ReviewOf(fixture, target) != null) == other
                    && MoveLines(result).Contains("left in place: still referenced") == other,
                "A move the stopped Commit did is not cancelled by a record at its old name after a stop at "
                    + stage
                    + (again == null ? "" : " and at " + again)
                    + (reopened ? ", with the system opened again" : "")
                    + ": "
                    + MoveLines(result)
                    + " | "
                    + LoggedMoves(fixture)
                    + " | "
                    + String.Join(", ", published)
            );
            // The page's request still names the old path.
            result = Publish(fixture);
            published = ReadOnlyPaths(fixture);
            Assert(
                MoveCount(result, "applied") == 0
                    && MoveCount(result, "reviewed") == 0
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && File.Exists(SharePath(fixture, loose)) == other
                    && published.Contains(kept)
                    && published.Contains(other ? target : loose) == false,
                "The next Commit keeps the record with the file after a stop at "
                    + stage
                    + (again == null ? "" : " and at " + again)
                    + (reopened ? ", with the system opened again" : "")
                    + ": "
                    + MoveLines(result)
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    // A folder under Organizations/ whose name is reserved (SAAR, Users) is not an organization's: Commit keeps its
    // receipts by organization and cannot take a move there. A rename of a file no record names in such a folder is not
    // queued; the route's own branch renames it at once, and a Commit afterwards is not affected. An organize and an
    // archive there are refused.
    private static void RunShareMoveUnrecordedReservedFolder(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-reserved-folder");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            foreach (string folder in new[] { "SAAR", "Users" })
            {
                string loose = "Organizations/" + folder + "/" + OrganizeName("Loose"),
                    renamed = "Organizations/" + folder + "/" + OrganizeName("Renamed");
                byte[] bytes = AddSharedFile(fixture, loose, "unrecorded in " + folder);
                Dictionary<string, object> rename = Rename(fixture, loose, OrganizeName("Renamed"));
                Assert(
                    !rename.ContainsKey("queued")
                        && RefusalMessage(() => Organize(fixture, renamed, "DTA Training")) != null
                        && RefusalMessage(() => fixture.Storage.ArchiveEvidence(fixture.SystemId, renamed)) != null
                        && (string)rename["renamed"] == renamed
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(bytes)
                        && !File.Exists(SharePath(fixture, loose)),
                    "A rename in the reserved folder " + folder + " is not queued: " + Json.Serialize(rename)
                );
            }
            Dictionary<string, object> second = CommitDocument(fixture, "Second");
            Assert(
                ReadOnlyPaths(fixture).Contains((string)second["path"])
                    && File.Exists(SharePath(fixture, "Organizations/SAAR/" + OrganizeName("Renamed")))
                    && File.Exists(SharePath(fixture, "Organizations/Users/" + OrganizeName("Renamed"))),
                "A Commit after a rename in a reserved folder publishes its records."
            );
        }
    }

    // Opening the system reads the stopped Commit's journal once, however many moves wait, and settles the ones it did.
    private static void RunShareMoveUnrecordedStoppedMany(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-many");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string[] names = { "LooseA", "LooseB", "LooseC" };
            foreach (string name in names)
            {
                AddSharedFile(fixture, OrganizeCyber + OrganizeName(name), "unrecorded " + name);
                Organize(fixture, OrganizeCyber + OrganizeName(name), "DTA Training");
            }
            string workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                journal =
                    "journal " + (string)InvokePrivate(fixture.Storage, "LocalWorkspacePublicationPath", workspace);
            Func<int> open = () =>
                Touches(() => fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"), workspace)
                    .Count(touch => SweepSame(touch, journal));
            PublishStoppedAt(fixture, "moves-staging", true);
            int reads = open(),
                waiting = LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Assert(
                reads == 1 && waiting == names.Length,
                "A Commit that stopped before the records moved nothing: " + reads + " reads, " + waiting + " waiting"
            );
            PublishStoppedAt(fixture, "publication-manifest-committed", true);
            reads = open();
            waiting = LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Assert(
                reads == 1 && waiting == 0,
                "Each move of the stopped Commit is settled: " + reads + " reads, " + waiting + " waiting"
            );
        }
    }

    // An organize chained onto a rename checks the file as a direct one does, with one read and no write. A rename chained
    // onto a waiting relabel keeps the relabel, which needs a record, so its answer does not say it goes without one.
    private static void RunShareMoveUnrecordedChains(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-chains");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string invalid = OrganizeCyber + OrganizeName("Invalid"),
                valid = OrganizeCyber + OrganizeName("Valid"),
                relabeled = OrganizeCyber + OrganizeName("Relabel");
            File.WriteAllBytes(SharePath(fixture, invalid), Encoding.UTF8.GetBytes("not a ZIP"));
            AddSharedFile(fixture, valid, "unrecorded chain");
            AddSharedFile(fixture, relabeled, "unrecorded relabel chain");
            string direct = RefusalMessage(() => Organize(fixture, invalid, "DTA Training")),
                chained = null;
            Rename(fixture, invalid, OrganizeName("Invalid2"));
            Rename(fixture, valid, OrganizeName("Valid2"));
            Dictionary<string, object> organized = null;
            string[] touches = Touches(
                () =>
                {
                    chained = RefusalMessage(() =>
                        Organize(fixture, OrganizeCyber + OrganizeName("Invalid2"), "DTA Training")
                    );
                    organized = Organize(fixture, OrganizeCyber + OrganizeName("Valid2"), "DTA Training");
                },
                fixture.Shared
            );
            Assert(
                direct != null
                    && direct.StartsWith("InvalidDataException: ", StringComparison.Ordinal)
                    && chained == direct
                    && Equals(organized["queued"], true)
                    && FullReads(fixture, touches, valid) == 1
                    && ShareWrites(touches).Length == 0
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId)
                        .ContainsKey(OrganizeCyber + OrganizeName("Invalid2")),
                "An organize after a rename refuses an invalid file: " + direct + " | " + chained
            );
            string first = (string)Relabel(fixture, relabeled, "GOV", RelabeledName("Relabel2", "GOV"), null)["path"];
            Dictionary<string, object> renamed = Rename(fixture, first, OrganizeName("Relabel3"));
            Assert(
                Equals(renamed["queued"], true) && !renamed.ContainsKey("unrecorded"),
                "A rename of a file whose relabel waits still needs a record: " + Json.Serialize(renamed)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 1
                    && MoveLines(result).Contains("(relabel) not moved: no record names this file"),
                "Commit leaves the relabel for review: " + MoveLines(result)
            );
        }
    }

    // The size and time save a full read only while they are true: a file touched since, and a move an older release
    // queued without them, are read once more at Commit and moved. A recorded hash is stored without them.
    private static void RunShareMoveUnrecordedStamps(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-stamps");
        using (fixture.Storage)
        {
            Dictionary<string, object> recorded = CommitDocument(fixture, "Recorded");
            string touched = OrganizeCyber + OrganizeName("Touched"),
                older = OrganizeCyber + OrganizeName("Older"),
                archived = OrganizeCyber + OrganizeName("Archived"),
                source = (string)recorded["path"];
            foreach (string file in new[] { touched, older, archived })
                AddSharedFile(fixture, file, "unrecorded " + Path.GetFileName(file));
            Organize(fixture, touched, "DTA Training");
            Organize(fixture, older, "DTA Training");
            Organize(fixture, source, "DTA Training");
            string archive = (string)Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, archived))["archived"];
            PointArtifact(recorded, OrganizeTraining + Path.GetFileName(source));
            File.SetLastWriteTimeUtc(SharePath(fixture, touched), new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc));
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                map[archive].ContainsKey("shareMoveSourceTicks")
                    && !map[(string)recorded["path"]].ContainsKey("shareMoveSourceTicks")
                    && !map[(string)recorded["path"]].ContainsKey("shareMoveSourceLength"),
                "Only a hash read from the file itself has its size and time: " + Json.Serialize(map)
            );
            Dictionary<string, object> old = map[OrganizeTraining + OrganizeName("Older")];
            old.Remove("shareMoveSourceLength");
            old.Remove("shareMoveSourceTicks");
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            Dictionary<string, object> result = null;
            string[] touches = Touches(() => result = Publish(fixture), fixture.Shared);
            Assert(
                MoveCount(result, "applied") == 4
                    && FullReads(fixture, touches, touched) > 0
                    && FullReads(fixture, touches, older) > 0
                    && FullReads(fixture, touches, archived) == 0
                    && new[] { touched, older, archived, source }.All(file => !File.Exists(SharePath(fixture, file))),
                "A file touched since, or queued without its size and time, is read again: "
                    + MoveLines(result)
                    + " "
                    + String.Join(", ", touches)
            );
        }
    }

    // An older release that turns a move back leaves the size and time on the entry: the map is read and they are gone.
    // On a waiting move a wrong or missing one is an invalid map.
    private static void RunShareMoveUnrecordedStampFields(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "share-move-unrecorded-fields");
        using (fixture.Storage)
        {
            string kept = (string)CommitDocument(fixture, "Kept")["path"],
                loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose");
            AddSharedFile(fixture, loose, "unrecorded fields");
            Organize(fixture, loose, "DTA Training");
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            map[kept]["shareMoveSourceLength"] = 12L;
            map[kept]["shareMoveSourceTicks"] = "left behind";
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                !map[kept].ContainsKey("shareMoveSourceLength")
                    && !map[kept].ContainsKey("shareMoveSourceTicks")
                    && map[target].ContainsKey("shareMoveSourceTicks"),
                "A size and time left on an entry with no waiting move are dropped: " + Json.Serialize(map)
            );
            string[] accepted = new Dictionary<string, Action<Dictionary<string, object>>>
            {
                { "text length", entry => entry["shareMoveSourceLength"] = "12" },
                { "negative time", entry => entry["shareMoveSourceTicks"] = -1 },
                { "fraction", entry => entry["shareMoveSourceLength"] = 1.5 },
                { "no time", entry => entry.Remove("shareMoveSourceTicks") },
            }
                .Where(change =>
                    MapEntryRejection(fixture.Storage, fixture.SystemId, target, change.Value)
                    != "InvalidDataException: A local evidence-map file move is invalid."
                )
                .Select(change => change.Key)
                .ToArray();
            Assert(
                accepted.Length == 0,
                "A malformed size or time on a waiting move is an invalid map: " + String.Join(", ", accepted)
            );
            Assert(EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 2, "The map keeps its version.");
        }
    }

    // On the system folder's side: a name too long for it, and a short name in a folder that leaves no room for the
    // temporary name Commit writes first. Each is refused when it is asked for, before the file is read.
    private static void RunShareMoveUnrecordedLongPaths(string parent)
    {
        const string id = "unrec-long",
            organization = "SAMPLELONGORGANIZATIONXY",
            deep = "Organizations/" + organization + "/" + organization + " SAAR/";
        string shared = PathOfLength(Path.Combine(parent, id + "-share"), 156),
            loose = PathLengthCert + OrganizeName("Loose"),
            shortName = "Sample_SAAR_25SEP2026.pdf.zip",
            shallow = "Organizations/" + organization + "/" + shortName,
            over = PathLengthName(156, PathLengthCert, 261, "DoD_Cyber_Cert");
        using (PortableStorage storage = PathLengthStorage(parent, id, 156))
        {
            foreach (string source in new[] { loose, shallow })
            {
                string path = Path.Combine(shared, source.Replace('/', '\\'));
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, EvidenceZip(Path.GetFileNameWithoutExtension(path), TaggedPdf(source)));
            }
            string[] touches = Touches(
                () =>
                {
                    RefusedForLength(
                        storage,
                        id,
                        "Rename of a file no record names",
                        over,
                        SharedSide,
                        2,
                        () => storage.NormalizeEvidenceFilename(id, loose, over)
                    );
                    RefusedForLength(
                        storage,
                        id,
                        "Organize of a file no record names into a deep folder",
                        shortName,
                        SharedSide,
                        157 + deep.Length + 47 - 259,
                        () => storage.OrganizeEvidence(id, shallow, "SAAR")
                    );
                },
                shared
            );
            Assert(
                157 + deep.Length + shortName.Length <= 259
                    && ShareWrites(touches).Length == 0
                    && !touches.Any(touch =>
                        touch.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                        && !touch.StartsWith("path ", StringComparison.Ordinal)
                    ),
                "Neither file is read or moved: " + String.Join(", ", touches)
            );
        }
    }

    // A new path that fits the system folder but not this computer's local copy.
    private static void RunShareMoveUnrecordedLocalLongPath(string parent)
    {
        const string id = "unrec-loc";
        string shared = Path.Combine(parent, id + "-share"),
            loose = PathLengthCert + OrganizeName("Loose"),
            path = Path.Combine(shared, loose.Replace('/', '\\'));
        using (PortableStorage storage = PathLengthStorage(parent, id))
        {
            int root = storage.LocalWorkspacePath(id).Length;
            string over = PathLengthName(root, PathLengthCert, 262, "DoD_Cyber_Cert");
            Assert(shared.Length + 1 + PathLengthCert.Length + over.Length <= 259, "The name fits the system folder.");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, EvidenceZip(Path.GetFileNameWithoutExtension(path), TaggedPdf("local long")));
            RefusedForLength(
                storage,
                id,
                "Rename of a file no record names",
                over,
                LocalSide,
                3,
                () => storage.NormalizeEvidenceFilename(id, loose, over)
            );
            Assert(File.Exists(path), "The file stays where it was.");
        }
    }

    // A file no record names is not queued under a name that another file has on the system folder: the answer is a
    // collision at once, as before 9a, also for a rename or an organize chained onto its waiting move. Nothing is
    // written. A later request about the other file is then about that file: its own move is queued, and Commit moves
    // its bytes.
    private static void RunShareMoveUnrecordedNameTaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-name-taken");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string first = OrganizeCyber + OrganizeName("First"),
                second = OrganizeCyber + OrganizeName("Second"),
                firstInTraining = OrganizeTraining + OrganizeName("First"),
                waiting = OrganizeCyber + OrganizeName("Waiting"),
                waitingRenamed = OrganizeCyber + OrganizeName("Waiting2"),
                waitingInTraining = OrganizeTraining + OrganizeName("Waiting2"),
                secondMoved = OrganizeAgreement + OrganizeName("Second");
            byte[] firstBytes = AddSharedFile(fixture, first, "unrecorded first"),
                secondBytes = AddSharedFile(fixture, second, "unrecorded second"),
                waitingBytes = AddSharedFile(fixture, waiting, "unrecorded waiting"),
                trainingBytes = AddSharedFile(fixture, firstInTraining, "another file in the other folder"),
                otherBytes = AddSharedFile(fixture, waitingInTraining, "another file under the chained name");
            Dictionary<string, object> rename = null,
                organize = null,
                queued = null,
                chainedRename = null,
                chainedOrganize = null;
            string[] touches = Touches(
                () =>
                {
                    rename = Rename(fixture, first, OrganizeName("Second"));
                    organize = Organize(fixture, first, "DTA Training");
                    queued = Rename(fixture, waiting, OrganizeName("Waiting2"));
                    chainedRename = Rename(fixture, waitingRenamed, OrganizeName("Second"));
                    chainedOrganize = Organize(fixture, waitingRenamed, "DTA Training");
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(rename["collision"], true)
                    && (string)rename["renamed"] == first
                    && (string)rename["existing"] == second
                    && !rename.ContainsKey("queued")
                    && Equals(organize["collision"], true)
                    && (string)organize["organized"] == first
                    && (string)organize["existing"] == firstInTraining
                    && !organize.ContainsKey("queued")
                    && Equals(queued["queued"], true)
                    && Equals(chainedRename["collision"], true)
                    && (string)chainedRename["renamed"] == waitingRenamed
                    && (string)chainedRename["existing"] == second
                    && !chainedRename.ContainsKey("queued")
                    && Equals(chainedOrganize["collision"], true)
                    && (string)chainedOrganize["organized"] == waitingRenamed
                    && (string)chainedOrganize["existing"] == waitingInTraining
                    && !chainedOrganize.ContainsKey("queued")
                    && ShareWrites(touches).Length == 0
                    && LedgerCount(map) == 1
                    && (string)map[waitingRenamed]["shareSource"] == waiting,
                "A name that another file has on the system folder is a collision for a file no record names: "
                    + Json.Serialize(rename)
                    + " | "
                    + Json.Serialize(organize)
                    + " | "
                    + Json.Serialize(chainedRename)
                    + " | "
                    + Json.Serialize(chainedOrganize)
                    + " | "
                    + Json.Serialize(map)
                    + " "
                    + String.Join(", ", touches)
            );
            Dictionary<string, object> own = Organize(fixture, second, "User Agreement");
            map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(own["queued"], true)
                    && (string)own["organized"] == secondMoved
                    && (string)map[secondMoved]["shareSource"] == second,
                "A request about the other file queues that file's own move: " + Json.Serialize(own)
            );
            AddRecord(fixture, secondMoved, null);
            Dictionary<string, object> result = Publish(fixture);
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 0
                    && published.Count(path => path == secondMoved) == 1
                    && published.All(path => File.Exists(SharePath(fixture, path)))
                    && File.ReadAllBytes(SharePath(fixture, secondMoved)).SequenceEqual(secondBytes)
                    && File.ReadAllBytes(SharePath(fixture, first)).SequenceEqual(firstBytes)
                    && File.ReadAllBytes(SharePath(fixture, waitingRenamed)).SequenceEqual(waitingBytes)
                    && File.ReadAllBytes(SharePath(fixture, firstInTraining)).SequenceEqual(trainingBytes)
                    && File.ReadAllBytes(SharePath(fixture, waitingInTraining)).SequenceEqual(otherBytes)
                    && !File.Exists(SharePath(fixture, second))
                    && !File.Exists(SharePath(fixture, waiting))
                    && ReviewItems(fixture).Length == 0,
                "Commit moves each file under its own new name: "
                    + MoveLines(result)
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    // The file at the new name of a file no record names is the same file (the copy that a Commit of another computer
    // made before it stopped, or a duplicate): not a collision. The move is queued, also when it is chained onto a
    // waiting move, with one read of that file and nothing written, and Commit finishes it without a copy: the file is
    // at the new name once. A file there that cannot be read now, or that has other bytes of the same size, is a
    // collision at once; one of another size is not read at all.
    private static void RunShareMoveUnrecordedSameFileAtNewName(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-same-file");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string twin = OrganizeCyber + OrganizeName("Twin"),
                twinTarget = OrganizeTraining + OrganizeName("Twin"),
                chained = OrganizeCyber + OrganizeName("Chained"),
                chainedRenamed = OrganizeCyber + OrganizeName("Chained2"),
                chainedTarget = OrganizeTraining + OrganizeName("Chained2"),
                locked = OrganizeCyber + OrganizeName("Locked"),
                lockedTarget = OrganizeTraining + OrganizeName("Locked"),
                edited = OrganizeCyber + OrganizeName("Edited"),
                editedTarget = OrganizeTraining + OrganizeName("Edited"),
                sized = OrganizeCyber + OrganizeName("Sized"),
                sizedTarget = OrganizeTraining + OrganizeName("Sized");
            byte[] twinBytes = AddSharedFile(fixture, twin, "unrecorded twin"),
                chainedBytes = AddSharedFile(fixture, chained, "unrecorded chained"),
                lockedBytes = AddSharedFile(fixture, locked, "unrecorded locked"),
                editedBytes = AddSharedFile(fixture, edited, "unrecorded edited"),
                otherBytes = (byte[])editedBytes.Clone();
            AddSharedFile(fixture, sized, "unrecorded sized");
            otherBytes[otherBytes.Length - 1] ^= 1;
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, twinTarget)));
            File.WriteAllBytes(SharePath(fixture, twinTarget), twinBytes);
            File.WriteAllBytes(SharePath(fixture, chainedTarget), chainedBytes);
            File.WriteAllBytes(SharePath(fixture, lockedTarget), lockedBytes);
            File.WriteAllBytes(SharePath(fixture, editedTarget), otherBytes);
            AddSharedFile(fixture, sizedTarget, "another file, with another size than the one to move");
            Dictionary<string, object> same = null,
                first = null,
                second = null,
                unreadable = null,
                different = null,
                otherSize = null;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            string[] touches;
            using (Lock(fixture, lockedTarget))
                touches = Touches(
                    () =>
                    {
                        same = Organize(fixture, twin, "DTA Training");
                        first = Rename(fixture, chained, OrganizeName("Chained2"));
                        second = Organize(fixture, chainedRenamed, "DTA Training");
                        unreadable = Organize(fixture, locked, "DTA Training");
                        different = Organize(fixture, edited, "DTA Training");
                        otherSize = Organize(fixture, sized, "DTA Training");
                    },
                    fixture.Shared
                );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                new[] { same, first, second }.All(answer =>
                    answer.ContainsKey("queued") && !answer.ContainsKey("collision")
                )
                    && Equals(same["unrecorded"], true)
                    && (string)same["organized"] == twinTarget
                    && (string)second["organized"] == chainedTarget
                    && new[] { unreadable, different, otherSize }.All(answer =>
                        answer.ContainsKey("collision") && !answer.ContainsKey("queued")
                    )
                    && (string)unreadable["existing"] == lockedTarget
                    && (string)different["existing"] == editedTarget
                    && (string)otherSize["existing"] == sizedTarget
                    && timer.ElapsedMilliseconds < 10000
                    && ShareWrites(touches).Length == 0
                    && FullReads(fixture, touches, twinTarget) == 1
                    && FullReads(fixture, touches, chainedTarget) == 1
                    && FullReads(fixture, touches, editedTarget) == 1
                    && FullReads(fixture, touches, sizedTarget) == 0
                    && LedgerCount(map) == 2
                    && (string)map[twinTarget]["shareSource"] == twin
                    && (string)map[chainedTarget]["shareSource"] == chained,
                "The same file at the new name is not a collision; any other file is, and one that cannot be read: "
                    + Json.Serialize(new object[] { same, second, unreadable, different, otherSize })
                    + " | "
                    + Json.Serialize(map)
                    + " "
                    + String.Join(", ", touches)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 0
                    && File.ReadAllBytes(SharePath(fixture, twinTarget)).SequenceEqual(twinBytes)
                    && File.ReadAllBytes(SharePath(fixture, chainedTarget)).SequenceEqual(chainedBytes)
                    && !File.Exists(SharePath(fixture, twin))
                    && !File.Exists(SharePath(fixture, chained))
                    && !File.Exists(SharePath(fixture, chainedRenamed))
                    && File.ReadAllBytes(SharePath(fixture, locked)).SequenceEqual(lockedBytes)
                    && File.ReadAllBytes(SharePath(fixture, edited)).SequenceEqual(editedBytes)
                    && File.ReadAllBytes(SharePath(fixture, editedTarget)).SequenceEqual(otherBytes)
                    && ReviewItems(fixture).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit finishes each move with the file at its new name once: " + MoveLines(result)
            );
        }
    }

    // Two operators ask for the same organize and rename of a file no record names. The first computer's Commit, which
    // changes no record, stops once its copy is at the new name, with the file still at its old name. The second
    // operator's requests are then queued, not answered with a collision with that copy, and their Commit finishes
    // the move: the file is at the new name once. The first computer, opened again, finds its move done, and no
    // second copy is left anywhere.
    private static void RunShareMoveUnrecordedSecondOperator(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-2nd");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                organized = OrganizeTraining + OrganizeName("Loose"),
                target = OrganizeTraining + OrganizeName("Loose2"),
                session = fixture.SystemId + "-session";
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, moved by two operators");
            Organize(fixture, loose, "DTA Training");
            Rename(fixture, organized, OrganizeName("Loose2"));
            string stopped = PublishStoppedAt(fixture, "publication-evidence-verified", true);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes),
                "The first Commit stopped with its copy at the new name and the file at its old name: " + stopped
            );
            fixture.Storage.ReleaseLease(fixture.SystemId, session);
            PortableStorage own = fixture.Storage;
            Dictionary<string, object> result;
            using (
                var other = new PortableStorage(
                    "DOMAIN\\other",
                    Path.Combine(parent, fixture.SystemId + "-other", "mappings.json")
                )
            )
            {
                Assert(
                    other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                    "The second operator takes Full Access."
                );
                other.VerifyLatest(fixture.SystemId, "system-1");
                fixture.Storage = other;
                try
                {
                    Dictionary<string, object> first = null,
                        second = null;
                    string[] touches = Touches(
                        () =>
                        {
                            first = Organize(fixture, loose, "DTA Training");
                            second = Rename(fixture, organized, OrganizeName("Loose2"));
                        },
                        fixture.Shared
                    );
                    Assert(
                        new[] { first, second }.All(answer =>
                            answer.ContainsKey("queued") && !answer.ContainsKey("collision")
                        )
                            && (string)second["renamed"] == target
                            && ShareWrites(touches).Length == 0,
                        "The second operator's organize and rename are queued: "
                            + Json.Serialize(new object[] { first, second })
                            + " "
                            + String.Join(", ", touches)
                    );
                    result = Publish(fixture);
                    Assert(
                        MoveCount(result, "applied") == 1
                            && MoveCount(result, "reviewed") == 0
                            && !File.Exists(SharePath(fixture, loose))
                            && !File.Exists(SharePath(fixture, organized))
                            && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes),
                        "The second operator's Commit finishes the move: " + MoveLines(result)
                    );
                    other.ReleaseLease(fixture.SystemId, "other-session");
                }
                finally
                {
                    fixture.Storage = own;
                }
            }
            Assert(
                fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, session),
                "The first computer takes Full Access again."
            );
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            result = Publish(fixture);
            string folder = Path.GetDirectoryName(SharePath(fixture, target));
            Assert(
                MoveCount(result, "reviewed") == 0
                    && !File.Exists(SharePath(fixture, loose))
                    && !File.Exists(SharePath(fixture, organized))
                    && Directory.GetFiles(folder).Length == 1
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && ReviewItems(fixture).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "The first computer finds its move done and leaves one file: "
                    + MoveLines(result)
                    + " | "
                    + String.Join(", ", Directory.GetFiles(folder).Select(Path.GetFileName))
            );
        }
    }

    // Try Again on a move of a file no record names, left for review because another file has its new name, looks the
    // name up as the queue does: while that file is there the move is not queued again and the review stays. A rename
    // or an archive of that other file is then about that file, and Commit moves its bytes. Once the name is free, Try
    // Again queues the move and Commit does it.
    private static void RunShareMoveUnrecordedRetryNameTaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-retry-taken");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string renamed = OrganizeCyber + OrganizeName("Loose"),
                renamedTarget = OrganizeTraining + OrganizeName("Loose"),
                renamedAway = OrganizeTraining + OrganizeName("Other"),
                archived = OrganizeCyber + OrganizeName("Kept"),
                archivedTarget = OrganizeTraining + OrganizeName("Kept"),
                archivedAway = TodayArchive(fixture, archivedTarget);
            byte[] renamedBytes = AddSharedFile(fixture, renamed, "unrecorded, its name is taken"),
                archivedBytes = AddSharedFile(fixture, archived, "unrecorded, its name is taken too");
            foreach (string source in new[] { renamed, archived })
                Assert(Equals(Organize(fixture, source, "DTA Training")["queued"], true), "Queued: " + source);
            byte[] renamedOther = AddSharedFile(fixture, renamedTarget, "another file took the first name"),
                archivedOther = AddSharedFile(fixture, archivedTarget, "another file took the second name");
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 0
                    && MoveCount(result, "reviewed") == 2
                    && (string)ReviewOf(fixture, renamed)["reason"] == "name taken on the system folder"
                    && (string)ReviewOf(fixture, archived)["reason"] == "name taken on the system folder",
                "Each move is left for review with its name taken: " + MoveLines(result)
            );
            string[] refused = null;
            Dictionary<string, object> rename = null,
                archive = null;
            string[] touches = Touches(
                () =>
                {
                    refused = new[] { renamed, archived }
                        .Select(source => RefusalMessage(() => PostReview(fixture, "retry", source, source)))
                        .ToArray();
                    rename = Rename(fixture, renamedTarget, OrganizeName("Other"));
                    archive = Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, archivedTarget));
                },
                fixture.Shared
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                refused[0] == RetryNameTakenRefusal(renamedTarget)
                    && refused[1] == RetryNameTakenRefusal(archivedTarget)
                    && ReviewItems(fixture).Length == 2
                    && ShareWrites(touches).Length == 0
                    && Equals(rename["queued"], true)
                    && (string)rename["renamed"] == renamedAway
                    && Equals(archive["queued"], true)
                    && (string)archive["archived"] == archivedAway
                    && LedgerCount(map) == 2
                    && (string)map[renamedAway]["shareSource"] == renamedTarget
                    && (string)map[archivedAway]["shareSource"] == archivedTarget,
                "Try Again is refused while another file has the name, and a request about that file is about it: "
                    + String.Join(" | ", refused)
                    + " | "
                    + Json.Serialize(new object[] { rename, archive })
                    + " | "
                    + Json.Serialize(map)
                    + " "
                    + String.Join(", ", touches)
            );
            result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 0
                    && File.ReadAllBytes(SharePath(fixture, renamedAway)).SequenceEqual(renamedOther)
                    && File.ReadAllBytes(SharePath(fixture, archivedAway)).SequenceEqual(archivedOther)
                    && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(renamedBytes)
                    && File.ReadAllBytes(SharePath(fixture, archived)).SequenceEqual(archivedBytes)
                    && !File.Exists(SharePath(fixture, renamedTarget))
                    && !File.Exists(SharePath(fixture, archivedTarget))
                    && ReviewItems(fixture).Length == 2,
                "Commit moves the bytes of the other files, and the two files stay for review: " + MoveLines(result)
            );
            Dictionary<string, object> retried = PostReview(fixture, "retry", renamed, renamed);
            PostReview(fixture, "retry", archived, archived);
            result = Publish(fixture);
            Assert(
                Equals(retried["retried"], true)
                    && (string)retried["to"] == renamedTarget
                    && MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 0
                    && File.ReadAllBytes(SharePath(fixture, renamedTarget)).SequenceEqual(renamedBytes)
                    && File.ReadAllBytes(SharePath(fixture, archivedTarget)).SequenceEqual(archivedBytes)
                    && !File.Exists(SharePath(fixture, renamed))
                    && !File.Exists(SharePath(fixture, archived))
                    && ReviewItems(fixture).Length == 0,
                "With the name free, Try Again queues the move and Commit does it: "
                    + Json.Serialize(retried)
                    + " | "
                    + MoveLines(result)
            );
        }
    }

    private static string RetryNameTakenRefusal(string name)
    {
        return "InvalidDataException: Another file has the name "
            + name
            + " on the system folder. Try again once that file has been renamed or moved; a rename or move made here"
            + " is done at Commit.";
    }

    // A file no record names changed while its move waited, and Commit left the move for review. Try Again reads the
    // file again, as the queue did, so the next Commit moves the file as it is now. An organize still refuses a file
    // that is not valid evidence, and the review stays. A file that is gone is queued with the hash it had, and Commit
    // says that it is missing.
    private static void RunShareMoveUnrecordedRetryReadsAgain(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-retry-read");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string changed = OrganizeCyber + OrganizeName("Changed"),
                renamed = OrganizeCyber + OrganizeName("Renamed"),
                invalid = OrganizeCyber + OrganizeName("Invalid"),
                gone = OrganizeCyber + OrganizeName("Gone"),
                changedTarget = OrganizeTraining + OrganizeName("Changed"),
                renamedTarget = OrganizeCyber + OrganizeName("Renamed2");
            foreach (string source in new[] { changed, renamed, invalid, gone })
                AddSharedFile(fixture, source, "unrecorded " + Path.GetFileName(source));
            foreach (string source in new[] { changed, invalid, gone })
                Assert(Equals(Organize(fixture, source, "DTA Training")["queued"], true), "Queued: " + source);
            Assert(Equals(Rename(fixture, renamed, OrganizeName("Renamed2"))["queued"], true), "The rename is queued.");
            byte[] changedBytes = AddSharedFile(fixture, changed, "changed later, with another length"),
                renamedBytes = AddSharedFile(fixture, renamed, "renamed, and changed later with another length");
            File.WriteAllBytes(SharePath(fixture, invalid), Encoding.UTF8.GetBytes("not a ZIP"));
            AddSharedFile(fixture, gone, "gone, and changed before with another length");
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 0
                    && MoveCount(result, "reviewed") == 4
                    && Strings(result["moveLines"])
                        .All(line =>
                            line.EndsWith("not moved: changed on the system folder", StringComparison.Ordinal)
                        ),
                "Each changed file is left for review: " + MoveLines(result)
            );
            File.Delete(SharePath(fixture, gone));
            string refused = null;
            Dictionary<string, object> retried = null;
            string[] touches = Touches(
                () =>
                {
                    retried = PostReview(fixture, "retry", changed, changed);
                    PostReview(fixture, "retry", renamed, renamed);
                    PostReview(fixture, "retry", gone, gone);
                    refused = RefusalMessage(() => PostReview(fixture, "retry", invalid, invalid));
                },
                fixture.Shared
            );
            Assert(
                refused != null
                    && refused.StartsWith("InvalidDataException: ", StringComparison.Ordinal)
                    && ReviewItems(fixture).Length == 1
                    && (string)ReviewItems(fixture)[0]["key"] == invalid
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 3
                    && ShareWrites(touches).Length == 0
                    && FullReads(fixture, touches, changed) == 1
                    && FullReads(fixture, touches, renamed) == 1
                    && Strings(retried["sha256"]).SequenceEqual(new[] { Sha256(changedBytes) }),
                "Try Again reads each file once, answers with the hash it has now, and refuses the invalid one: "
                    + refused
                    + " | "
                    + Json.Serialize(retried)
                    + " | "
                    + Json.Serialize(ReviewItems(fixture))
                    + " "
                    + String.Join(", ", touches)
            );
            result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 1
                    && MoveLines(result).Contains(gone)
                    && MoveLines(result).Contains("not moved: missing on the system folder")
                    && File.ReadAllBytes(SharePath(fixture, changedTarget)).SequenceEqual(changedBytes)
                    && File.ReadAllBytes(SharePath(fixture, renamedTarget)).SequenceEqual(renamedBytes)
                    && !File.Exists(SharePath(fixture, changed))
                    && !File.Exists(SharePath(fixture, renamed))
                    && File.Exists(SharePath(fixture, invalid))
                    && ReviewItems(fixture).Length == 2,
                "After Try Again, Commit moves a changed file as it is now: "
                    + MoveLines(result)
                    + " | "
                    + Json.Serialize(ReviewItems(fixture))
            );
        }
    }

    // A rename outside a run of a file in a reserved folder (see RunShareMoveUnrecordedReservedFolder) that a record
    // names is refused: done at once it would leave the committed records, which Read-Only reads, with a path that has
    // no file until the next Commit, and Commit could not apply it as a move. The record may be only in the local
    // copy, waiting for Commit. A Full Rescan run renames the file at once, as it renames every file.
    private static void RunShareMoveRecordedReservedFolder(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-reserved-rec");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string held = "Organizations/SAAR/" + OrganizeName("Held"),
                waiting = "Organizations/Users/" + OrganizeName("Waiting"),
                heldRenamed = "Organizations/SAAR/" + OrganizeName("HeldRenamed");
            byte[] bytes = AddSharedFile(fixture, held, "recorded in SAAR");
            AddSharedFile(fixture, waiting, "recorded in Users, not committed yet");
            Dictionary<string, object> record = AddRecord(fixture, held, null);
            Publish(fixture);
            AddRecord(fixture, waiting, null);
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            fixture.Revision--;
            string refused = null,
                refusedWaiting = null,
                expected =
                    "InvalidDataException: A record names this file, and its folder under Organizations is not an"
                    + " organization's folder. Rename it in a Full Rescan.";
            string[] touches = Touches(
                () =>
                {
                    refused = RefusalMessage(() => Rename(fixture, held, OrganizeName("HeldRenamed")));
                    refusedWaiting = RefusalMessage(() => Rename(fixture, waiting, OrganizeName("WaitingRenamed")));
                },
                fixture.Shared
            );
            string[] published = ReadOnlyPaths(fixture);
            Assert(
                refused == expected
                    && refusedWaiting == expected
                    && ShareWrites(touches).Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && published.Contains(held)
                    && published.All(path => File.Exists(SharePath(fixture, path)))
                    && File.ReadAllBytes(SharePath(fixture, held)).SequenceEqual(bytes)
                    && File.Exists(SharePath(fixture, waiting)),
                "A rename of a recorded file in a reserved folder is refused outside a run: "
                    + refused
                    + " | "
                    + refusedWaiting
                    + " | "
                    + String.Join(", ", published)
                    + " "
                    + String.Join(", ", touches)
            );
            Dictionary<string, object> same = Rename(fixture, held, OrganizeName("Held"));
            Dictionary<string, object> inRun = Decode(
                fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, held, OrganizeName("HeldRenamed"), true)
            );
            PointArtifact(record, heldRenamed);
            Publish(fixture);
            published = ReadOnlyPaths(fixture);
            Assert(
                Equals(same["alreadyCompleted"], true)
                    && (string)inRun["renamed"] == heldRenamed
                    && published.Contains(heldRenamed)
                    && published.Contains(waiting)
                    && published.All(path => File.Exists(SharePath(fixture, path)))
                    && File.ReadAllBytes(SharePath(fixture, heldRenamed)).SequenceEqual(bytes),
                "A Full Rescan run renames the file at once: "
                    + Json.Serialize(same)
                    + " | "
                    + Json.Serialize(inRun)
                    + " | "
                    + String.Join(", ", published)
            );
        }
    }

    private const string MoveInPlaceRefusal = " on the system folder, where this file moves at the next Commit.";

    // How many files under Organizations on the system folder hold these bytes.
    private static int SharedCopies(MoveFixture fixture, byte[] bytes)
    {
        return Directory
            .GetFiles(Path.Combine(fixture.Shared, "Organizations"), "*", SearchOption.AllDirectories)
            .Count(path => File.ReadAllBytes(path).SequenceEqual(bytes));
    }

    // The system folder already has the file at the new name of a waiting move of a file no record names: the copy that
    // the first computer's Commit made before it stopped (second), or a duplicate. The organize is queued. A rename or
    // an archive chained onto it, and its cancel, are refused while the file is there, and nothing changes: chained,
    // the move would leave that file behind under a name that nothing lists. Commit finishes the move; the rename is
    // then a move of its own, and the file is at one name. The first computer, opened again, is told that its file
    // is not at its old name any more.
    private static void RunShareMoveUnrecordedFileAtNewName(string parent, bool second)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-in-place" + (second ? "-2" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                organized = OrganizeTraining + OrganizeName("Loose"),
                renamed = OrganizeTraining + OrganizeName("Norm");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, already at its new name");
            Action<MoveFixture> moves = at =>
            {
                Dictionary<string, object> first = Organize(at, loose, "DTA Training");
                string before = Json.Serialize(MoveLedgerMap(at.Storage, at.SystemId));
                string[] refusals = null;
                string[] touches = Touches(
                    () =>
                        refusals = new[]
                        {
                            RefusalMessage(() => Rename(at, organized, OrganizeName("Norm"))),
                            RefusalMessage(() => at.Storage.ArchiveEvidence(at.SystemId, organized)),
                            RefusalMessage(() => Organize(at, organized, "DoD Cyber Cert")),
                        },
                    at.Shared
                );
                Assert(
                    Equals(first["queued"], true)
                        && Equals(first["unrecorded"], true)
                        && (string)first["organized"] == organized
                        && refusals.All(refusal =>
                            refusal
                            == "InvalidDataException: A file is already at "
                                + organized
                                + MoveInPlaceRefusal
                                + " Commit first, then change it again."
                        )
                        && ShareWrites(touches).Length == 0
                        && Json.Serialize(MoveLedgerMap(at.Storage, at.SystemId)) == before,
                    "A move whose new name already has the file is not chained or cancelled: "
                        + Json.Serialize(first)
                        + " | "
                        + String.Join(" | ", refusals)
                        + " | "
                        + String.Join(", ", touches)
                );
                Dictionary<string, object> result = Publish(at);
                Assert(
                    MoveCount(result, "applied") == 1
                        && MoveCount(result, "reviewed") == 0
                        && !File.Exists(SharePath(at, loose))
                        && File.ReadAllBytes(SharePath(at, organized)).SequenceEqual(bytes)
                        && SharedCopies(at, bytes) == 1,
                    "Commit finishes the move at the name that has the file: " + MoveLines(result)
                );
                Dictionary<string, object> again = Rename(at, organized, OrganizeName("Norm"));
                result = Publish(at);
                Assert(
                    Equals(again["queued"], true)
                        && (string)again["renamed"] == renamed
                        && MoveCount(result, "applied") == 1
                        && !File.Exists(SharePath(at, organized))
                        && File.ReadAllBytes(SharePath(at, renamed)).SequenceEqual(bytes)
                        && SharedCopies(at, bytes) == 1
                        && LedgerCount(MoveLedgerMap(at.Storage, at.SystemId)) == 0,
                    "The rename is then a move of its own, and the file is at one name: "
                        + Json.Serialize(again)
                        + " | "
                        + MoveLines(result)
                );
            };
            if (!second)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, organized)));
                File.WriteAllBytes(SharePath(fixture, organized), bytes);
                moves(fixture);
                return;
            }
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "publication-evidence-verified", true);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                    && File.ReadAllBytes(SharePath(fixture, organized)).SequenceEqual(bytes),
                "The first Commit stopped with its copy at the new name and the file at its old name: " + stopped
            );
            OtherOperator(fixture, parent, moves);
            Dictionary<string, object> last = Publish(fixture);
            Assert(
                MoveCount(last, "applied") == 0
                    && MoveCount(last, "reviewed") == 1
                    && MoveLines(last).Contains("(organize) not moved: missing on the system folder")
                    && SharedCopies(fixture, bytes) == 1
                    && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(bytes)
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "The first computer is told that its file is gone from its old name, and one file is left: "
                    + MoveLines(last)
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }

    // The file at the new name is this computer's own copy: its Commit made it and stopped before the records, and the
    // old file is still there. The move can be given another name: the next Commit removes the copy, which its journal
    // lists, and moves the file, which is then at one name.
    // pinned: another program has the copy open during that Commit, so it cannot be removed, and a request still has a
    // record with no hash at the copy's name. That record follows the file to its final name, at that Commit and at
    // the next one, and never names the copy that was left.
    private static void RunShareMoveUnrecordedOwnCopyChained(string parent, bool pinned)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-own-copy" + (pinned ? "-pin" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                organized = OrganizeTraining + OrganizeName("Loose"),
                renamed = OrganizeTraining + OrganizeName("Norm");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, copied by a Commit that stopped");
            Organize(fixture, loose, "DTA Training");
            string stopped = PublishStoppedAt(fixture, "publication-evidence-verified", true);
            bool copied = File.Exists(SharePath(fixture, organized)) && File.Exists(SharePath(fixture, loose));
            Dictionary<string, object> again = Rename(fixture, organized, OrganizeName("Norm"));
            Dictionary<string, object> result;
            if (pinned)
                AddRecord(fixture, organized, null);
            using (pinned ? Pin(fixture, organized) : null)
                result = Publish(fixture);
            Assert(
                stopped != null
                    && stopped.Contains("Synthetic stop")
                    && copied
                    && Equals(again["queued"], true)
                    && (string)again["renamed"] == renamed
                    && MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(bytes)
                    && SharedCopies(fixture, bytes) == (pinned ? 2 : 1)
                    && File.Exists(SharePath(fixture, organized)) == pinned
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "A move whose copy this computer's stopped Commit made is renamed, and the copy goes when it can: "
                    + stopped
                    + " | "
                    + Json.Serialize(again)
                    + " | "
                    + MoveLines(result)
            );
            for (int commit = 1; pinned && commit <= 2; commit++)
            {
                if (commit == 2)
                    result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    published.Count(path => path == renamed) == 1
                        && !published.Contains(organized)
                        && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(bytes)
                        && ReviewItems(fixture).Length == 0,
                    "A record at the name of the copy that could not be removed follows the file (Commit "
                        + commit
                        + "): "
                        + MoveLines(result)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // Two operators queue the same rename, organize, or both, of a file no record names, and the other one commits
    // first: the file is at the new name, and nothing tells this computer so when it opens the system. Moving it back
    // to its old name is then not a cancel: the file is not at the old name, so the answer would be false and the
    // move back would be dropped. It is refused; Commit finds the move done, and the move back is then a move of its
    // own.
    // stopped: a Commit of this computer had made its copy at the new name and stopped before the records. The old
    // file is gone all the same, so the move back is refused as well.
    private static void RunShareMoveUnrecordedDoneElsewhere(string parent, string kind, bool stopped)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smu-elsewhere-" + kind.Substring(0, 1) + (stopped ? "-s" : ""));
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                between = OrganizeTraining + OrganizeName("Loose"),
                target = kind == "rename" ? OrganizeCyber + OrganizeName("LooseA")
                : kind == "organize" ? between
                : OrganizeTraining + OrganizeName("LooseA"),
                field = kind == "organize" ? "organized" : "renamed";
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, moved by another operator first");
            // The move back of "both" starts with its organize, which is a move to another name still, not a cancel.
            Func<MoveFixture, bool, Dictionary<string, object>> move = (at, reversed) =>
            {
                if (kind == "rename")
                    return Rename(at, reversed ? target : loose, OrganizeName(reversed ? "Loose" : "LooseA"));
                Dictionary<string, object> organized = Organize(
                    at,
                    reversed ? target : loose,
                    reversed ? "DoD Cyber Cert" : "DTA Training"
                );
                return kind == "organize"
                    ? organized
                    : Rename(at, (string)organized["organized"], OrganizeName(reversed ? "Loose" : "LooseA"));
            };
            Dictionary<string, object> queued = move(fixture, false);
            string failure = stopped ? PublishStoppedAt(fixture, "publication-evidence-verified", true) : null;
            Assert(
                !stopped
                    || (
                        failure != null
                        && failure.Contains("Synthetic stop")
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    ),
                "The Commit stops with its copy at the new name: " + failure
            );
            OtherOperator(
                fixture,
                parent,
                elsewhere =>
                {
                    Dictionary<string, object> same = move(elsewhere, false),
                        done = Publish(elsewhere);
                    Assert(
                        Equals(same["queued"], true)
                            && MoveCount(done, "applied") == 1
                            && !File.Exists(SharePath(elsewhere, loose))
                            && File.ReadAllBytes(SharePath(elsewhere, target)).SequenceEqual(bytes),
                        "The other operator commits the same move first: " + MoveLines(done)
                    );
                }
            );
            string refusal = RefusalMessage(() => move(fixture, true));
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                Equals(queued["queued"], true)
                    && refusal != null
                    && refusal.StartsWith(
                        "InvalidDataException: A file is already at " + target + MoveInPlaceRefusal,
                        StringComparison.Ordinal
                    )
                    && LedgerCount(map) == 1
                    && (string)map[target]["shareSource"] == loose,
                "A move back to an old name that has no file is not answered as a cancel: "
                    + refusal
                    + " | "
                    + Json.Serialize(map)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveCount(result, "reviewed") == 0
                    && !File.Exists(SharePath(fixture, loose))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit finds the move done: " + MoveLines(result)
            );
            Dictionary<string, object> back = move(fixture, true);
            result = Publish(fixture);
            Assert(
                Equals(back["queued"], true)
                    && !back.ContainsKey("cancelled")
                    && (string)back[field] == loose
                    && MoveCount(result, "applied") == 1
                    && !File.Exists(SharePath(fixture, target))
                    && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                    && SharedCopies(fixture, bytes) == 1
                    && ReviewItems(fixture).Length == 0,
                "The move back is a move of its own, and Commit does it: "
                    + Json.Serialize(back)
                    + " | "
                    + MoveLines(result)
            );
        }
    }

    // An organize and a rename of a file no record names are chained into one move, and Commit does it. A record with
    // no hash that a request has at the name between the two follows the file to its final name. put: another file is
    // at the name between: "before", another operator put it there, recorded it with no hash and committed before
    // the move is committed here; "after", it was put there by hand once the move was committed. The record is then
    // that file's and stays with it, in the Commit that does the move and in those after it. stop: the Commit that does
    // the move stops there, and the same request is sent again.
    private static void RunShareMoveUnrecordedEarlierName(string parent, string put, string stop)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smu-earlier" + (put == null ? "" : "-" + put) + (stop == null ? "" : "-" + stop.Split('-').Last())
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                organized = OrganizeTraining + OrganizeName("Loose"),
                renamed = OrganizeTraining + OrganizeName("Norm");
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, organized and renamed in one move"),
                other = null;
            Organize(fixture, loose, "DTA Training");
            Rename(fixture, organized, OrganizeName("Norm"));
            if (put == "before")
                OtherOperator(
                    fixture,
                    parent,
                    elsewhere =>
                    {
                        other = AddSharedFile(elsewhere, organized, "another file at the name between");
                        AddRecord(elsewhere, organized, null);
                        Publish(elsewhere);
                        Assert(
                            ReadOnlyPaths(elsewhere).Contains(organized),
                            "The other operator records a file at the name between."
                        );
                    }
                );
            Dictionary<string, object> result = PublishAgain(fixture, stop, false);
            Assert(
                (stop != null || MoveCount(result, "applied") == 1)
                    && !File.Exists(SharePath(fixture, loose))
                    && File.Exists(SharePath(fixture, organized)) == (put == "before")
                    && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(bytes),
                "Commit does the chained move: " + MoveLines(result)
            );
            if (put == "after")
                other = AddSharedFile(fixture, organized, "another file at the name between");
            if (put != "before")
                AddRecord(fixture, organized, null);
            for (int commit = put == "before" ? 0 : 1; commit <= 2; commit++)
            {
                if (commit > 0)
                    result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    published.Count(path => path == (put == null ? renamed : organized)) == 1
                        && !published.Contains(put == null ? organized : renamed)
                        && (other == null || File.ReadAllBytes(SharePath(fixture, organized)).SequenceEqual(other))
                        && File.ReadAllBytes(SharePath(fixture, renamed)).SequenceEqual(bytes)
                        && ReviewItems(fixture).Length == 0
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                    (
                        put == null
                            ? "A record with no hash at a name the move had before follows the file"
                            : "A record of another file at a name the move had before stays with it (" + put + ")"
                    )
                        + (commit == 0 ? " (the Commit that does the move): " : " (Commit " + commit + " after it): ")
                        + MoveLines(result)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // A rename of a file no record names waits here. Another operator renames another file to the same name, records
    // it there with no hash and commits. This computer's move is left for review, and the other operator's record
    // stays with their file: it is not pointed at this computer's file, the review line does not say that the
    // records keep that file, and Keep Where It Is changes nothing either. again: where the Commit that leaves the
    // move for review stops; the same request sent again finishes it and decides the same. opened: the system is
    // opened after the Commit that leaves the move for review, or after it stopped, instead of sending it again.
    // The review stays: the file at the new name is not this computer's, so that record does not show the move done.
    // After a stop before the review was written, the move still waits and is not taken for done either.
    private static void RunShareMoveUnrecordedNameRecordedElsewhere(string parent, string again, bool opened)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smu-rec-else" + (again == null ? "" : "-" + again.Split('-').Last()) + (opened ? "-o" : "")
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                theirs = OrganizeCyber + OrganizeName("Theirs"),
                target = OrganizeCyber + OrganizeName("LooseA"),
                line =
                    "COMMIT FILE MOVE REVIEW: "
                    + loose
                    + " → "
                    + target
                    + " (rename) not moved: name taken on the system folder";
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, its new name recorded by another operator"),
                other = AddSharedFile(fixture, theirs, "the other operator's file");
            Dictionary<string, object> queued = Rename(fixture, loose, OrganizeName("LooseA"));
            OtherOperator(
                fixture,
                parent,
                elsewhere =>
                {
                    Rename(elsewhere, theirs, OrganizeName("LooseA"));
                    AddRecord(elsewhere, target, null);
                    Dictionary<string, object> done = Publish(elsewhere);
                    Assert(
                        MoveCount(done, "applied") == 1
                            && File.ReadAllBytes(SharePath(elsewhere, target)).SequenceEqual(other)
                            && ReadOnlyPaths(elsewhere).Contains(target),
                        "The other operator's file is committed under that name: " + MoveLines(done)
                    );
                }
            );
            string failure = again == null ? null : PublishStoppedAt(fixture, again);
            if (again != null && !opened)
                fixture.Revision--;
            for (int commit = 1; commit <= 3; commit++)
            {
                if (opened && commit == (again == null ? 2 : 1))
                {
                    fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
                    var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
                    Assert(
                        again == "moves-staging"
                            ? map.ContainsKey(target) && (string)map[target]["shareSource"] == loose
                            : ReviewOf(fixture, loose) != null && !map.ContainsKey(target),
                        "Opening the system keeps a review whose new name holds another operator's file: "
                            + Json.Serialize(map)
                    );
                }
                Dictionary<string, object> kept = commit < 3 ? null : PostReview(fixture, "dismiss", loose, loose);
                Dictionary<string, object> result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    Equals(queued["queued"], true)
                        && (again == null || (failure != null && failure.Contains("Synthetic stop")))
                        && Logged(fixture, "COMMIT FILE MOVE REVIEW") == 1
                        && Logged(fixture, line + "; line ") == 1
                        && Logged(fixture, "COMMIT FILE MOVE ALREADY DONE") == 0
                        && (kept == null || !kept.ContainsKey("from"))
                        && published.Count(path => path == target) == 1
                        && !published.Contains(loose)
                        && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                        && (ReviewOf(fixture, loose) != null) == (commit < 3),
                    "A record that another operator committed at the new name stays with their file (Commit "
                        + commit
                        + (
                            again == null
                                ? ""
                                : (opened ? ", after a stop at " : ", sent again after a stop at ") + again
                        )
                        + (opened ? ", the system opened after the review" : "")
                        + "): "
                        + LoggedMoves(fixture)
                        + " | "
                        + Json.Serialize(kept)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }

    // A file no record names is renamed and, in the same session, recorded under its new name with no hash, as the page
    // records a file that Sync found. Another file has that name on the system folder at Commit: the move is left for
    // review, and the record goes back to the old name with the file. stopped: the first Commit wrote its records with
    // the move done and stopped, the copy at the new name was then overwritten by hand, and the system was opened, as
    // the same request sent again is refused then; the record that this computer's own Commit wrote at the new name
    // goes back as well. again: where the Commit that leaves the move for review stops; the same request sent again
    // finishes it.
    private static void RunShareMoveUnrecordedReviewKeepsOwnRecord(string parent, bool stopped, string again)
    {
        MoveFixture fixture = NewMoveFixture(
            parent,
            "smu-rev-own" + (stopped ? "-s" : "") + (again == null ? "" : "-" + again.Split('-').Last())
        );
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Recorded");
            string loose = OrganizeCyber + OrganizeName("Loose"),
                target = OrganizeCyber + OrganizeName("LooseA"),
                failure = null;
            byte[] bytes = AddSharedFile(fixture, loose, "unrecorded, recorded under its new name"),
                other = OtherZipFor(target, "another file at the new name");
            Rename(fixture, loose, OrganizeName("LooseA"));
            AddRecord(fixture, target, null);
            if (stopped)
                failure = PublishStoppedAt(fixture, "move-names-kept");
            File.WriteAllBytes(SharePath(fixture, target), other);
            if (stopped)
                fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            if (again != null)
            {
                failure = PublishStoppedAt(fixture, again);
                fixture.Revision--;
            }
            for (int commit = 1; commit <= 2; commit++)
            {
                Dictionary<string, object> result = Publish(fixture);
                string[] published = ReadOnlyPaths(fixture);
                Assert(
                    ((!stopped && again == null) || (failure != null && failure.Contains("Synthetic stop")))
                        && Logged(fixture, "COMMIT FILE MOVE REVIEW") == 1
                        && LoggedMoves(fixture).Contains("name taken on the system folder; records keep " + loose)
                        && published.Count(path => path == loose) == 1
                        && !published.Contains(target)
                        && File.ReadAllBytes(SharePath(fixture, loose)).SequenceEqual(bytes)
                        && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(other)
                        && ReviewOf(fixture, loose) != null,
                    "The record made under the new name goes back to the old name with the file (Commit "
                        + commit
                        + (stopped ? ", after a Commit that stopped with its records written" : "")
                        + (again == null ? "" : ", sent again after a stop at " + again)
                        + "): "
                        + LoggedMoves(fixture)
                        + " | "
                        + String.Join(", ", published)
                );
            }
        }
    }
}
