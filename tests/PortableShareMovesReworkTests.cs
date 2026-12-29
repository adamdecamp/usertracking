using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Rework of a file on the system folder (local-first PR 9b, PortableShareMovesRework.cs): a
// PDF gets a waiting move to its REWORK name, and a file whose move waits is reworked as well. Commit applies both with
// no record of the file. The page can also stop before it has saved that it dropped the record. A ZIP with no waiting
// move is in PortableReworkLocalTests.cs. The fixture is in PortableShareMovesCommitTests.cs; all names and files are
// synthetic.
internal static partial class PortableStorageTests
{
    private const string ReworkRoot = "Organizations/GOV/";
    private const string ReworkArchivedRefusal =
        "InvalidDataException: Only active correction evidence can be marked REWORK.";
    private const string ReworkWaitingRefusal =
        "InvalidDataException: This file moves at the next Commit. Commit first, then change it again.";

    private static void RunShareMoveRework(string parent)
    {
        RunShareMoveReworkApplied(parent);
        RunShareMoveReworkElsewhere(parent);
        RunShareMoveReworkUnsaved(parent);
        RunShareMoveReworkBack(parent);
        RunShareMoveReworkZips(parent);
        RunShareMoveReworkThenMoved(parent);
        RunShareMoveReworkNamesTaken(parent);
        RunShareMoveReworkReviewed(parent);
        RunShareMoveReworkStopped(parent);
        WithoutRetryDelay(() => RunShareMoveReworkLockedAfterStop(parent));
        foreach (string other in new[] { "rework", "organize", "archive" })
        foreach (bool saved in new[] { false, true })
            RunShareMoveReworkOvertaken(parent, other, saved);
        RunShareMoveReworkReservedFolder(parent);
        RunShareMoveReworkLongPath(parent);
        RunShareMoveReworkNames(parent);
    }

    // The files the test locks stay locked through every retry, so a wait between retries changes nothing.
    private static void WithoutRetryDelay(Action test)
    {
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        PortableStorage.NetworkRetryDelayForTests = milliseconds => 0;
        try
        {
            test();
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
    }

    private static string ReworkPdfName(string tag)
    {
        return "Sample_" + tag + "_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf";
    }

    private static string ReworkMarked(string tag, string suffix = "")
    {
        return ReworkRoot + "REWORK_" + ReworkPdfName(tag).Replace(".pdf", suffix + ".pdf");
    }

    // A loose PDF on the system folder, in the DoD Cyber Cert folder unless relative says where.
    private static string AddSharedPdf(MoveFixture fixture, string tag, string relative = null)
    {
        relative = relative ?? OrganizeCyber + ReworkPdfName(tag);
        Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, relative)));
        File.WriteAllBytes(SharePath(fixture, relative), TaggedPdf("rework " + tag));
        return relative;
    }

    // Records the file at relative for the next Commit. sha256 null: the record gives no hash.
    private static Dictionary<string, object> RecordFile(MoveFixture fixture, string relative, string sha256)
    {
        var artifact = new Dictionary<string, object> { { "kind", "DoD Cyber Cert" } };
        if (sha256 != null)
            artifact["sha256"] = sha256;
        PointArtifact(artifact, relative);
        fixture.Artifacts.Add(artifact);
        return artifact;
    }

    private static string SharedSha256(MoveFixture fixture, string relative)
    {
        return Sha256(File.ReadAllBytes(SharePath(fixture, relative)));
    }

    // As the page saves its records in the local copy, with no Commit.
    private static void SaveRecords(MoveFixture fixture)
    {
        fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
    }

    private static bool IsQueuedRework(Dictionary<string, object> answer, string expected)
    {
        return (string)answer["reworked"] == expected
            && Equals(answer["queued"], true)
            && Equals(answer["extracted"], false)
            && Equals(answer["sourceRemoved"], false)
            && !answer.ContainsKey("cancelled");
    }

    private static string[] SyncListing(PortableStorage storage, string systemId, bool full)
    {
        return ((object[])Decode(storage.ScanWithJournal(systemId, "rework-move-rules", full))["items"])
            .Cast<Dictionary<string, object>>()
            .Select(item => (string)item["path"])
            .ToArray();
    }

    // A recorded PDF, one the records give another hash, one no record names and one that is not a PDF at all: each is
    // read once and queued, nothing on the system folder changes, and the map is version 3. Asked again by the old and
    // the new name the answer is the same and the map stays as it is. This computer's daily Sync lists none of them, as
    // before. Commit applies the four moves with no record and without reading an old file again.
    private static void RunShareMoveReworkApplied(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr");
        using (fixture.Storage)
        {
            string[] tags = { "Recorded", "Edited", "Loose", "Broken" };
            string[] sources = tags.Select(tag => AddSharedPdf(fixture, tag)).ToArray(),
                targets = tags.Select(tag => ReworkMarked(tag)).ToArray();
            File.WriteAllBytes(SharePath(fixture, sources[3]), Encoding.UTF8.GetBytes("not a PDF"));
            RecordFile(fixture, sources[0], SharedSha256(fixture, sources[0]));
            RecordFile(fixture, sources[1], Sha256(TaggedPdf("before the edit")));
            Publish(fixture);
            string shareBefore = ShareSnapshot(fixture);
            byte[][] bytes = sources.Select(source => File.ReadAllBytes(SharePath(fixture, source))).ToArray();
            Dictionary<string, object>[] answers = null;
            string[] touches = Touches(
                () =>
                    answers = sources
                        .Take(2)
                        .Select(source => ReworkBatch(fixture, source, false))
                        .Concat(
                            sources
                                .Skip(2)
                                .Select(source =>
                                    Decode(fixture.Storage.MoveEvidenceToRework(fixture.SystemId, source))
                                )
                        )
                        .ToArray(),
                fixture.Shared
            );
            string mapBefore = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                answers.Zip(targets, IsQueuedRework).All(queued => queued)
                    && LedgerCount(map) == 4
                    && targets.All(target =>
                        (string)map[target]["shareMoveAction"] == "rework"
                        && Equals(map[target]["shareMoveRecordsNamedSource"], false)
                    )
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 3
                    && ShareWrites(touches).Length == 0
                    && sources.All(source => FullReads(fixture, touches, source) == 1)
                    && ShareSnapshot(fixture) == shareBefore,
                "Rework of PDFs on the system folder is queued, with one read of each and no write: "
                    + Json.Serialize(answers)
                    + " "
                    + String.Join(", ", touches)
            );
            Dictionary<string, object>[] again = sources
                .Concat(targets)
                .Select(path => ReworkBatch(fixture, path, false))
                .ToArray();
            Assert(
                again.Zip(targets.Concat(targets), IsQueuedRework).All(queued => queued)
                    && again.All(answer => Equals(answer["alreadyCompleted"], true))
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == mapBefore,
                "Rework asked again changes nothing: " + Json.Serialize(again)
            );
            Assert(
                targets
                    .Select(
                        (target, index) =>
                            fixture.Storage.ReadRelativeFile(fixture.SystemId, target).SequenceEqual(bytes[index])
                    )
                    .All(same => same)
                    && ReadOnlyPaths(fixture).SequenceEqual(sources.Take(2))
                    && SyncListing(fixture.Storage, fixture.SystemId, false).Length == 0,
                "The REWORK names read the files where they still are, Read-Only reads the old names, and a daily Sync"
                    + " lists none of them."
            );
            fixture.Artifacts.Clear();
            Dictionary<string, object> result = null;
            touches = Touches(() => result = Publish(fixture), fixture.Shared);
            Assert(
                MoveCount(result, "applied") == 4
                    && MoveCount(result, "retired") == 4
                    && MoveCount(result, "reviewed") == 0
                    && Strings(result["moveLines"]).Length == 0
                    && sources.All(source => FullReads(fixture, touches, source) == 0)
                    && sources.All(source => !File.Exists(SharePath(fixture, source)))
                    && targets
                        .Select(
                            (target, index) => File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes[index])
                        )
                        .All(same => same)
                    && ReadOnlyPaths(fixture).Length == 0
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 1
                    && SyncListing(fixture.Storage, fixture.SystemId, false).Length == 0,
                "Commit applies the four reworks with no record: "
                    + MoveLines(result)
                    + " "
                    + String.Join(", ", touches)
            );
            // The recorded hash was the file's, so only the other three were hashed for want of one.
            Assert(
                sources
                    .Select(source => Logged(fixture, "LEGACY HASH: " + source + " hashed from the system folder"))
                    .SequenceEqual(new[] { 0, 1, 1, 1 }),
                "A file whose records gave no hash, or another one, has a line: " + LoggedMoves(fixture)
            );
            string gone = RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, sources[0]));
            Dictionary<string, object> kept = ReworkBatch(fixture, targets[0], false);
            Assert(
                gone == "FileNotFoundException: The selected correction evidence no longer exists."
                    && (string)kept["reworked"] == targets[0]
                    && Equals(kept["alreadyCompleted"], true)
                    && !kept.ContainsKey("queued")
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "After Commit the old name is gone and the REWORK name needs nothing: " + gone
            );
        }
    }

    // Another computer before and after the Commit: its records and its Full Rescan have the file at its old name until
    // then and at its REWORK name since, and its daily Sync lists neither.
    private static void RunShareMoveReworkElsewhere(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-else");
        using (fixture.Storage)
        {
            string source = AddSharedPdf(fixture, "Elsewhere"),
                target = ReworkMarked("Elsewhere");
            RecordFile(fixture, source, SharedSha256(fixture, source));
            Publish(fixture);
            Assert(IsQueuedRework(ReworkBatch(fixture, source, false), target), "The rework is queued.");
            fixture.Artifacts.Clear();
            SaveRecords(fixture);
            foreach (string expected in new[] { source, target })
            {
                if (expected == target)
                    Publish(fixture);
                fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
                string cache = Path.Combine(
                    Path.GetDirectoryName(fixture.Shared),
                    "smr-else-" + (expected == source ? "a" : "b"),
                    "mappings.json"
                );
                using (var other = new PortableStorage("DOMAIN\\other", cache))
                {
                    Assert(
                        other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                        "The other computer takes Full Access."
                    );
                    string records = Json.Serialize(
                        Decode(other.VerifyLatest(fixture.SystemId, "system-1"))["manifest"]
                    );
                    string[] daily = SyncListing(other, fixture.SystemId, false),
                        full = SyncListing(other, fixture.SystemId, true);
                    Assert(
                        daily.Length == 0
                            && full.SequenceEqual(new[] { expected })
                            && records.Contains(source) == (expected == source)
                            && !records.Contains(target),
                        "Another computer sees the file as the last Commit left it: " + String.Join(", ", full)
                    );
                    other.ReleaseLease(fixture.SystemId, "other-session");
                }
                Assert(
                    fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session"),
                    "This computer takes Full Access back."
                );
            }
        }
    }

    // The page stops before it has saved that it dropped the record. Records that name the old path cancel the move.
    // Records that name the name an organize gave the file follow it to the REWORK name, whether it is a PDF whose move
    // goes on or one that another move had already given its REWORK name. Every record names a file that is there.
    private static void RunShareMoveReworkUnsaved(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-unsaved");
        using (fixture.Storage)
        {
            string[] tags =  { "AtOld", "Held", "Chained", "Named" },
                sources = tags.Select(tag =>
                        AddSharedPdf(fixture, tag, tag == "Named" ? ReworkRoot + ReworkPdfName(tag) : null)
                    )
                    .ToArray();
            Dictionary<string, object>[] artifacts = sources
                .Select(source => RecordFile(fixture, source, SharedSha256(fixture, source)))
                .ToArray();
            Publish(fixture);
            string held = (string)Organize(fixture, sources[1], "DTA Training")["organized"],
                chained = (string)Organize(fixture, sources[2], "DTA Training")["organized"],
                named = (string)Rename(fixture, sources[3], "REWORK_" + ReworkPdfName("Named"))["renamed"];
            PointArtifact(artifacts[2], chained);
            PointArtifact(artifacts[3], named);
            // The page saved the organize of the third and the rename of the fourth, not those of the second.
            SaveRecords(fixture);
            string[] paths = { sources[0], held, chained, named };
            Dictionary<string, object>[] answers = paths.Select(path => ReworkBatch(fixture, path, false)).ToArray();
            string[] targets = tags.Select(tag => ReworkMarked(tag)).ToArray();
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                answers.Zip(targets, IsQueuedRework).All(queued => queued)
                    && named == targets[3]
                    && answers
                        .Select(answer => answer.ContainsKey("alreadyCompleted"))
                        .SequenceEqual(new[] { false, false, false, true })
                    && targets.All(target =>
                        (string)map[target]["shareMoveAction"] == "rework"
                        && Equals(map[target]["shareMoveRecordsNamedSource"], false)
                    )
                    && map.Count == 4,
                "A waiting move goes on to the REWORK name as a rework of a file no record names: "
                    + Json.Serialize(answers)
                    + " "
                    + Json.Serialize(map)
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] now = { sources[0], sources[1], targets[2], targets[3] };
            Assert(
                MoveCount(result, "applied") == 2
                    && MoveCount(result, "reviewed") == 0
                    && Strings(result["moveLines"])
                        .SequenceEqual(
                            sources.Take(2).Select(source => "COMMIT FILE MOVE CANCELLED: records still name " + source)
                        )
                    && ReadOnlyPaths(fixture).SequenceEqual(now)
                    && now.All(path => File.Exists(SharePath(fixture, path)))
                    && !File.Exists(SharePath(fixture, sources[2]))
                    && !File.Exists(SharePath(fixture, sources[3]))
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId).Count == 0,
                "Every record names a file that is there: "
                    + String.Join(", ", ReadOnlyPaths(fixture))
                    + " | "
                    + MoveLines(result)
            );
        }
    }

    // A file that has a REWORK name on the system folder, was organized without it, and is reworked again: the waiting
    // move is cancelled, as the file is still there. The page stops before its save, so the records still have the
    // organized name; the Commit points them back at the file. Without that record nothing is kept.
    private static void RunShareMoveReworkBack(string parent)
    {
        foreach (bool saved in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, "smr-back" + (saved ? "-s" : ""));
            using (fixture.Storage)
            {
                string source = AddSharedPdf(fixture, "Back", ReworkMarked("Back"));
                CommitDocument(fixture, "Other");
                Rename(fixture, source, ReworkPdfName("Back"));
                string organized = (string)
                    Organize(fixture, ReworkRoot + ReworkPdfName("Back"), "DoD Cyber Cert")["organized"];
                Dictionary<string, object> artifact = RecordFile(fixture, organized, SharedSha256(fixture, source));
                if (saved)
                    fixture.Artifacts.Remove(artifact);
                SaveRecords(fixture);
                Dictionary<string, object> answer = ReworkBatch(fixture, organized, false);
                string names = (string)InvokePrivate(
                    fixture.Storage,
                    "ShareMoveNamesPath",
                    fixture.Storage.LocalWorkspacePath(fixture.SystemId)
                );
                Assert(
                    (string)answer["reworked"] == source
                        && Equals(answer["cancelled"], true)
                        && Equals(answer["queued"], true)
                        && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                        && File.Exists(names) != saved,
                    "Rework back to the name on the system folder cancels the move: " + Json.Serialize(answer)
                );
                Publish(fixture);
                Assert(
                    ReadOnlyPaths(fixture).Skip(1).SequenceEqual(saved ? new string[0] : new[] { source })
                        && File.Exists(SharePath(fixture, source))
                        && !File.Exists(SharePath(fixture, organized)),
                    "The records name the file where it is: " + String.Join(", ", ReadOnlyPaths(fixture))
                );
            }
        }
    }

    // A ZIP whose move waits: the PDF is extracted into the local copy, the ZIP goes where its move takes it, and
    // Commit applies that with no record, whatever the move was. Asked twice there is one PDF. A record the page did
    // not drop yet names the ZIP at its new name. A ZIP that cannot be extracted keeps the move it has.
    private static void RunShareMoveReworkZips(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-zips");
        using (fixture.Storage)
        {
            string[] tags = { "ZipOrganize", "ZipRename", "ZipRelabel", "ZipMatched", "ZipKept" };
            Dictionary<string, object>[] artifacts = tags.Select(tag => CommitDocument(fixture, tag)).ToArray();
            string[] sources = artifacts.Select(artifact => (string)artifact["path"]).ToArray();
            string[] targets =
            {
                (string)Organize(fixture, sources[0], "DTA Training")["organized"],
                (string)Rename(fixture, sources[1], OrganizeName("ZipRenamed"))["renamed"],
                (string)Relabel(fixture, sources[2], "GOV", RelabeledName("ZipRelabeled", "GOV"), null)["path"],
                (string)Relabel(fixture, sources[3], "EXT", RelabeledName("ZipMatched", "EXT"), null)["path"],
                (string)Relabel(fixture, sources[4], "GOV", RelabeledName("ZipStays", "GOV"), null)["path"],
            };
            for (int index = 0; index < targets.Length; index++)
                PointArtifact(artifacts[index], targets[index]);
            SaveRecords(fixture);
            string shareBefore = ShareSnapshot(fixture);
            // By the old name, as a listing from before the move has it, and by the new one.
            Dictionary<string, object>[] answers = targets
                .Select(
                    (target, index) =>
                    {
                        ReworkBatch(fixture, sources[index], false);
                        return ReworkBatch(fixture, target, false);
                    }
                )
                .ToArray();
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                answers
                    .Select(
                        (answer, index) =>
                            (string)answer["reworked"]
                                == "Organizations/"
                                    + targets[index].Split('/')[1]
                                    + "/REWORK_"
                                    + Path.GetFileName(targets[index]).Replace(".pdf.zip", ".pdf")
                            && Equals(answer["extracted"], true)
                            && Equals(answer["sourcePreserved"], true)
                            && File.ReadAllBytes(LocalOrganizationFile(fixture, (string)answer["reworked"]))
                                .SequenceEqual(TaggedPdf("share move commit " + tags[index]))
                    )
                    .All(right => right)
                    && targets.All(target =>
                        (string)map[target]["shareMoveAction"] == "rework"
                        && Equals(map[target]["shareMoveRecordsNamedSource"], false)
                    )
                    && LedgerCount(map) == targets.Length
                    && Directory.GetFiles(LocalOrganizationFile(fixture, "Organizations/GOV"), "REWORK_*").Length == 4
                    && ShareSnapshot(fixture) == shareBefore,
                "A ZIP whose move waits is extracted locally and keeps its new name: "
                    + Json.Serialize(answers)
                    + " "
                    + Json.Serialize(map)
            );
            string unchanged = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Dictionary<string, object> inRun = ReworkBatch(fixture, targets[0], true);
            Assert(
                Json.Serialize(inRun) == Json.Serialize(answers[0])
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == unchanged
                    && ShareSnapshot(fixture) == shareBefore,
                "Inside a Full Rescan run it is the same: " + Json.Serialize(inRun)
            );
            fixture.Artifacts.RemoveRange(0, 4);
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == targets.Length
                    && MoveCount(result, "reviewed") == 0
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { targets[4] })
                    && targets.All(target => File.Exists(SharePath(fixture, target)))
                    && sources.All(source => !File.Exists(SharePath(fixture, source)))
                    && Directory.Exists(SharePath(fixture, "Organizations/EXT/EXT DTA Training"))
                    && !Directory.GetFiles(fixture.Shared, "REWORK_*", SearchOption.AllDirectories).Any()
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Commit moves the ZIPs, with a record only for the one that still has it: " + MoveLines(result)
            );
            // Not a ZIP with one PDF: the organize that waits stays an organize.
            string broken = OrganizeCyber + OrganizeName("ZipBroken");
            byte[] bytes = Encoding.UTF8.GetBytes("not a ZIP");
            File.WriteAllBytes(SharePath(fixture, broken), bytes);
            string renamed = (string)Rename(fixture, broken, OrganizeName("ZipBroken2"))["renamed"],
                before = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)),
                refused = RefusalMessage(() => ReworkBatch(fixture, renamed, false));
            Assert(
                refused != null && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == before,
                "A ZIP that cannot be extracted keeps its move: " + refused
            );
        }
    }

    // Rework, then another change before the Commit. The marker cleared and the file organized: back in its old folder
    // the move is cancelled, elsewhere the record that Sync makes follows it. A matched user's relabel chains on. An
    // archive is refused for a REWORK file, as for one on the system folder, unless a collision cleanup asks for it; a
    // file whose archive waits is not reworked. An organize refuses a file that is not a PDF.
    private static void RunShareMoveReworkThenMoved(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-moved");
        using (fixture.Storage)
        {
            string[] tags =  { "Cleared", "Filed", "Matched", "Archived", "Broken" },
                sources = tags.Select(tag => AddSharedPdf(fixture, tag)).ToArray(),
                targets = tags.Select(tag => ReworkMarked(tag)).ToArray();
            File.WriteAllBytes(SharePath(fixture, sources[4]), Encoding.UTF8.GetBytes("not a PDF"));
            CommitDocument(fixture, "Other");
            foreach (string source in sources)
                ReworkBatch(fixture, source, false);
            Rename(fixture, targets[0], ReworkPdfName("Cleared"));
            Dictionary<string, object> cleared = Organize(
                    fixture,
                    ReworkRoot + ReworkPdfName("Cleared"),
                    "DoD Cyber Cert"
                ),
                marked = Rename(fixture, targets[1], ReworkPdfName("Filed2")),
                filed = Organize(fixture, (string)marked["renamed"], "DTA Training"),
                matched = Relabel(fixture, targets[2], "EXT", ReworkPdfName("Matched2").Replace("GOV", "EXT"), null);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Assert(
                (string)cleared["organized"] == sources[0]
                    && Equals(cleared["cancelled"], true)
                    && Equals(marked["unrecorded"], true)
                    && (string)filed["organized"] == OrganizeTraining + ReworkPdfName("Filed2")
                    && (string)map[(string)filed["organized"]]["shareMoveAction"] == "rework"
                    && Equals(matched["queued"], true)
                    && (string)map[(string)matched["path"]]["shareMoveAction"] == "relabel"
                    && LedgerCount(map) == 4,
                "A reworked file is moved on or back: "
                    + Json.Serialize(new object[] { cleared, marked, filed, matched })
                    + " "
                    + Json.Serialize(map)
            );
            string refused = RefusalMessage(() => fixture.Storage.ArchiveEvidence(fixture.SystemId, targets[3], "")),
                invalid = RefusalMessage(() => Organize(fixture, targets[4], "DTA Training"));
            string archived =
                    (string)Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, targets[3], "", true))["archived"],
                late = RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, archived)),
                lateByOldName = RefusalMessage(() =>
                    fixture.Storage.MoveEvidenceToRework(fixture.SystemId, sources[3])
                );
            Assert(
                refused != null
                    && refused.Contains("Collision cleanup may move a verified REWORK-marked file.")
                    && invalid != null
                    && archived.StartsWith("Organizations/GOV/GOV Archive/", StringComparison.Ordinal)
                    && late == ReworkArchivedRefusal
                    && lateByOldName == ReworkArchivedRefusal,
                "Archive and Rework refuse as on the system folder: "
                    + String.Join(" | ", new[] { refused, invalid, late, lateByOldName })
            );
            RecordFile(fixture, (string)filed["organized"], SharedSha256(fixture, sources[1]));
            RecordFile(fixture, (string)matched["path"], SharedSha256(fixture, sources[2]));
            Dictionary<string, object> result = Publish(fixture);
            string[] now = { sources[0], (string)filed["organized"], (string)matched["path"], archived, targets[4] };
            Assert(
                MoveCount(result, "applied") == 4
                    && MoveCount(result, "reviewed") == 0
                    && now.All(path => File.Exists(SharePath(fixture, path)))
                    && sources.Skip(1).All(source => !File.Exists(SharePath(fixture, source)))
                    && ReadOnlyPaths(fixture).Skip(1).SequenceEqual(new[] { now[1], now[2] }),
                "Commit applies each as it was last left: " + MoveLines(result)
            );
        }
    }

    // The REWORK name is taken by a local file, a waiting move, another file on the system folder, and a second file of
    // the same name: each gets the next free number, as on the system folder. A file there with the same bytes is the
    // one that is reworked. Another file that no record names is put at a name the waiting move had before: Rework by
    // that name is for that file, and the waiting move stays.
    private static void RunShareMoveReworkNamesTaken(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-taken");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Other");
            string first = AddSharedPdf(fixture, "Twice"),
                second = AddSharedPdf(fixture, "Second", OrganizeTraining + ReworkPdfName("Twice")),
                local = AddSharedPdf(fixture, "Local"),
                shared = AddSharedPdf(fixture, "Shared"),
                same = AddSharedPdf(fixture, "Same"),
                chained = AddSharedPdf(fixture, "Chain"),
                middle = OrganizeTraining + ReworkPdfName("Chain");
            File.WriteAllBytes(LocalOrganizationFile(fixture, ReworkMarked("Local")), TaggedPdf("local intake"));
            AddSharedPdf(fixture, "somebody else's", ReworkMarked("Shared"));
            AddSharedPdf(fixture, "Same", ReworkMarked("Same"));
            AddSharedPdf(fixture, "somebody else's", ReworkMarked("Chain"));
            Organize(fixture, chained, "DTA Training");
            Dictionary<string, object>[] answers = new[] { first, second, local, shared, same, middle }
                .Select(path => ReworkBatch(fixture, path, false))
                .ToArray();
            string[] targets =
            {
                ReworkMarked("Twice"),
                ReworkMarked("Twice", "_1"),
                ReworkMarked("Local", "_1"),
                ReworkMarked("Shared", "_1"),
                ReworkMarked("Same"),
                ReworkMarked("Chain", "_1"),
            };
            Assert(
                answers.Zip(targets, IsQueuedRework).All(queued => queued),
                "A REWORK name that is taken gets the next number: " + Json.Serialize(answers)
            );
            AddSharedPdf(fixture, "a later file", middle);
            string waiting = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)[targets[5]]);
            Dictionary<string, object> later = ReworkBatch(fixture, middle, false);
            Assert(
                IsQueuedRework(later, ReworkMarked("Chain", "_2"))
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)[targets[5]]) == waiting,
                "A name the move had, with another file there now: " + Json.Serialize(later)
            );
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == targets.Length + 1
                    && MoveCount(result, "reviewed") == 0
                    && targets.All(target => File.Exists(SharePath(fixture, target)))
                    && SharedSha256(fixture, targets[1]) == Sha256(TaggedPdf("rework Second"))
                    && SharedSha256(fixture, ReworkMarked("Shared")) == Sha256(TaggedPdf("rework somebody else's"))
                    && SharedSha256(fixture, targets[5]) == Sha256(TaggedPdf("rework Chain"))
                    && SharedSha256(fixture, ReworkMarked("Chain", "_2")) == Sha256(TaggedPdf("rework a later file"))
                    && !File.Exists(SharePath(fixture, middle))
                    && !File.Exists(SharePath(fixture, same)),
                "Commit gives each its name and changes no other file: " + MoveLines(result)
            );
        }
    }

    // The name is taken after the rework was queued: Commit leaves it for review with no record, and the map keeps
    // version 3. Rework is refused until that is answered, Try Again is refused while the other file is there, and
    // moves the file as it is by then once it is gone. Another file keeps where it is. The planned name that an archive
    // gave up, before a relabel was chained onto it, does not make the map unreadable once that relabel is left for
    // review.
    private static void RunShareMoveReworkReviewed(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-review");
        using (fixture.Storage)
        {
            Dictionary<string, object> planned = CommitDocument(fixture, "Planned");
            string taken = AddSharedPdf(fixture, "Taken"),
                kept = AddSharedPdf(fixture, "Kept"),
                target = ReworkMarked("Taken"),
                archived = ArchivePath(fixture, planned),
                plannedSource = (string)planned["path"],
                reserved = ArchivePath(fixture, planned, "_1");
            RecordFile(fixture, taken, SharedSha256(fixture, taken));
            Publish(fixture);
            foreach (string source in new[] { taken, kept })
                ReworkBatch(fixture, source, false);
            Queue(fixture, plannedSource, reserved, "archive", null);
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            map[reserved]["shareMoveReservedFrom"] = archived;
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            PointArtifact(
                planned,
                (string)Relabel(fixture, reserved, "GOV", RelabeledName("Planned2", "GOV"), null)["path"]
            );
            AddSharedPdf(fixture, "somebody else's", target);
            fixture.Artifacts.Clear();
            fixture.Artifacts.Add(planned);
            Dictionary<string, object> result;
            using (Lock(fixture, kept))
            using (Lock(fixture, plannedSource))
                result = Publish(fixture);
            string reviewed = RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, taken)),
                retried = RefusalMessage(() => PostReview(fixture, "retry", taken, taken));
            Assert(
                MoveCount(result, "reviewed") == 3
                    && (string)ReviewOf(fixture, taken)["action"] == "rework"
                    && (string)ReviewOf(fixture, taken)["reason"] == "name taken on the system folder"
                    && Strings(result["moveLines"]).Count(line => line.Contains("(rework)")) == 2
                    && !Strings(result["moveLines"])
                        .Any(line => line.Contains("(rework)") && line.Contains("records keep"))
                    && ReadOnlyPaths(fixture).SequenceEqual(new[] { plannedSource })
                    && File.Exists(SharePath(fixture, taken))
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 3
                    && reviewed != null
                    && reviewed.StartsWith("InvalidDataException: This file has a move left for review.")
                    && retried != null
                    && retried.StartsWith("InvalidDataException: Another file has the name " + target),
                "A rework that cannot be done is left for review: "
                    + MoveLines(result)
                    + " | "
                    + reviewed
                    + " | "
                    + retried
            );
            File.Delete(SharePath(fixture, target));
            File.WriteAllBytes(SharePath(fixture, taken), TaggedPdf("corrected in place"));
            string again = (string)PostReview(fixture, "retry", taken, taken)["to"];
            PostReview(fixture, "dismiss", kept, kept);
            PostReview(fixture, "dismiss", plannedSource, plannedSource);
            result = Publish(fixture);
            Assert(
                again == target
                    && MoveCount(result, "applied") == 1
                    && SharedSha256(fixture, target) == Sha256(TaggedPdf("corrected in place"))
                    && File.Exists(SharePath(fixture, kept))
                    && !File.Exists(SharePath(fixture, taken))
                    && ReviewItems(fixture).Length == 0
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 1,
                "Try Again reworks the file as it is now, and Keep Where It Is leaves it: " + MoveLines(result)
            );
        }
    }

    // A Commit of an organize stopped after it wrote the records: the file is done moving, and Rework of it is refused
    // until the Commit is finished, for a PDF and for a ZIP. A Commit that stopped before the records left a copy,
    // which the next one removes.
    private static void RunShareMoveReworkStopped(string parent)
    {
        foreach (string stage in new[] { "move-copy", "move-retire" })
        {
            MoveFixture fixture = NewMoveFixture(parent, "smr-stop-" + stage.Split('-').Last());
            using (fixture.Storage)
            {
                bool done = stage == "move-retire";
                Dictionary<string, object> zip = CommitDocument(fixture, "StoppedZip");
                string source = AddSharedPdf(fixture, "Stopped"),
                    zipSource = (string)zip["path"];
                Dictionary<string, object> pdf = RecordFile(fixture, source, SharedSha256(fixture, source));
                Publish(fixture);
                string organized = (string)Organize(fixture, source, "DTA Training")["organized"],
                    zipTarget = (string)Organize(fixture, zipSource, "DTA Training")["organized"];
                PointArtifact(pdf, organized);
                PointArtifact(zip, zipTarget);
                PortableStorage.FailAfterStageForTests = stage;
                string failure = CommitFailure(fixture);
                PortableStorage.FailAfterStageForTests = null;
                fixture.Revision--;
                string[] refusals = new[] { organized, zipTarget }
                    .Select(path => RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, path)))
                    .ToArray();
                Assert(
                    failure != null
                        && refusals.All(refusal =>
                            done
                                ? refusal
                                    == "InvalidDataException: The last Commit stopped while it moved this file. Commit again, then change the file."
                                : refusal == null
                        ),
                    stage + ": Rework after a Commit that stopped: " + String.Join(" | ", refusals)
                );
                if (done)
                {
                    Publish(fixture);
                    foreach (string path in new[] { organized, zipTarget })
                        ReworkBatch(fixture, path, false);
                }
                fixture.Artifacts.Clear();
                Dictionary<string, object> result = Publish(fixture);
                Assert(
                    MoveCount(result, "applied") == (done ? 1 : 2)
                        && ReadOnlyPaths(fixture).Length == 0
                        && Directory
                            .GetFiles(SharePath(fixture, "Organizations"), "*", SearchOption.AllDirectories)
                            .Select(path => path.Substring(fixture.Shared.Length + 1).Replace('\\', '/'))
                            .OrderBy(path => path, StringComparer.Ordinal)
                            .SequenceEqual(new[] { zipTarget, ReworkMarked("Stopped") }),
                    stage + ": each file is at one name: " + ShareSnapshot(fixture)
                );
            }
        }
    }

    // A locked PDF is left for review by a Commit that then stops with its records written. Try Again while it is still
    // locked, and the next Commit asks to open the system again, as for any change made after a stop; it does not only
    // name the lock. Opened again, Commit applies the rework.
    private static void RunShareMoveReworkLockedAfterStop(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-stop-locked");
        using (fixture.Storage)
        {
            string first = AddSharedPdf(fixture, "First"),
                second = AddSharedPdf(fixture, "Second");
            CommitDocument(fixture, "Other");
            ReworkBatch(fixture, first, false);
            ReworkBatch(fixture, second, false);
            File.SetLastWriteTimeUtc(SharePath(fixture, second), DateTime.UtcNow.AddMinutes(-5));
            string stopped,
                refused;
            using (Lock(fixture, second))
            {
                PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
                stopped = CommitFailure(fixture);
                PortableStorage.FailAfterStageForTests = null;
                fixture.Revision--;
                PostReview(fixture, "retry", second, second);
                refused = CommitFailure(fixture);
            }
            Assert(
                stopped != null
                    && refused != null
                    && refused.Contains("The records file in the system folder changed during this session.")
                    && File.Exists(SharePath(fixture, second)),
                "A file still locked at the Commit after a stopped one: " + stopped + " | " + refused
            );
            fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
            Assert(
                fixture.Storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session"),
                "The system is opened again."
            );
            fixture.Storage.VerifyLatest(fixture.SystemId, "system-1");
            Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, ReworkMarked("First")))
                    && File.Exists(SharePath(fixture, ReworkMarked("Second")))
                    && !File.Exists(SharePath(fixture, first))
                    && !File.Exists(SharePath(fixture, second))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Opened again, both files are reworked: " + ShareSnapshot(fixture)
            );
        }
    }

    // Another operator commits first: the same rework, an organize or an archive of the file, which is then not at its
    // old name any more. The rework that waits here stays with the opening of the system, and Commit decides it from
    // the files: done already, or missing and left for review. The rework here is of the file or, when the other
    // operator organized it, of the same organize, and the page saved its records just before (saved) or not at all.
    // The record the other operator committed keeps its path, and none names a file that is not there.
    private static void RunShareMoveReworkOvertaken(string parent, string other, bool saved)
    {
        // A record changed here and there needs the operator first.
        if (other == "archive" && saved)
            return;
        MoveFixture fixture = NewMoveFixture(parent, "smr-over-" + other.Substring(0, 1) + (saved ? "-s" : ""));
        using (fixture.Storage)
        {
            string source = AddSharedPdf(fixture, "Overtaken"),
                path = source,
                moved = null;
            Dictionary<string, object> artifact = RecordFile(fixture, source, SharedSha256(fixture, source));
            Publish(fixture);
            if (other == "organize")
                path = (string)Organize(fixture, source, "DTA Training")["organized"];
            if (saved)
            {
                if (other == "organize")
                    PointArtifact(artifact, path);
                else
                    fixture.Artifacts.Clear();
                SaveRecords(fixture);
                // The other operator's records are then the same.
                fixture.Revision--;
            }
            string target = (string)ReworkBatch(fixture, path, false)["reworked"];
            OtherOperator(
                fixture,
                parent,
                there =>
                {
                    if (other == "rework")
                    {
                        moved = (string)ReworkBatch(there, source, false)["reworked"];
                        there.Artifacts.Clear();
                    }
                    else
                    {
                        moved =
                            other == "organize"
                                ? (string)Organize(there, source, "DTA Training")["organized"]
                                : (string)Decode(there.Storage.ArchiveEvidence(there.SystemId, source))["archived"];
                        PointArtifact(artifact, moved);
                    }
                    Publish(there);
                }
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] files = Directory
                .GetFiles(SharePath(fixture, "Organizations"), "*.pdf", SearchOption.AllDirectories)
                .Select(file => file.Substring(fixture.Shared.Length + 1).Replace('\\', '/'))
                .ToArray();
            Assert(
                files.SequenceEqual(new[] { moved })
                    && ReadOnlyPaths(fixture).SequenceEqual(other == "rework" ? new string[0] : new[] { moved })
                    && MoveCount(result, "applied") == (other == "rework" ? 1 : 0)
                    && (ReviewOf(fixture, source) != null) == (other != "rework")
                    && target == ReworkMarked("Overtaken"),
                other
                    + (saved ? ", saved" : "")
                    + ": the file is where the other operator left it, and the records say so: "
                    + String.Join(", ", files)
                    + " | "
                    + String.Join(", ", ReadOnlyPaths(fixture))
                    + " | "
                    + LoggedMoves(fixture)
            );
        }
    }

    // A folder under Organizations/ whose name is not an organization's: a PDF no record names is reworked at once, and
    // one that a record names is refused. Files of older layouts, outside Organizations/, are reworked at once.
    private static void RunShareMoveReworkReservedFolder(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-reserved");
        using (fixture.Storage)
        {
            CommitDocument(fixture, "Other");
            string recorded = AddSharedPdf(fixture, "Named", "Organizations/SAAR/" + ReworkPdfName("Named")),
                loose = AddSharedPdf(fixture, "Loose", "Organizations/SAAR/" + ReworkPdfName("Loose")),
                older = AddSharedPdf(fixture, "Older", "User Evidence/GOV/" + ReworkPdfName("Older"));
            RecordFile(fixture, recorded, SharedSha256(fixture, recorded));
            SaveRecords(fixture);
            string refused = RefusalMessage(() => fixture.Storage.MoveEvidenceToRework(fixture.SystemId, recorded));
            Dictionary<string, object>[] answers = new[] { loose, older }
                .Select(path => ReworkBatch(fixture, path, false))
                .ToArray();
            bool stayed = File.Exists(SharePath(fixture, recorded));
            // The run that the refusal names does it at once.
            answers = answers.Concat(new[] { ReworkBatch(fixture, recorded, true) }).ToArray();
            Assert(
                refused
                    == "InvalidDataException: A record names this file, and its folder under Organizations is not an organization's folder. Mark it REWORK in a Full Rescan."
                    && stayed
                    && !File.Exists(SharePath(fixture, recorded))
                    && answers.All(answer =>
                        Equals(answer["sourceRemoved"], true)
                        && !answer.ContainsKey("queued")
                        && File.Exists(SharePath(fixture, (string)answer["reworked"]))
                    )
                    && !File.Exists(SharePath(fixture, loose))
                    && !File.Exists(SharePath(fixture, older))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Files the ledger cannot move: " + refused + " " + Json.Serialize(answers)
            );
        }
    }

    // A REWORK name that is too long for the system folder is refused before the file is read, for a file with and
    // without a waiting move, and nothing is queued or changed.
    private static void RunShareMoveReworkLongPath(string parent)
    {
        const string id = "rework-long",
            organization = "Organizations/GOV/";
        string shared = PathOfLength(Path.Combine(parent, id + "-share"), 156),
            name = PathLengthName(156, organization, 255, "DoD_Cyber_Cert", ".pdf"),
            waiting = name.Replace("Person", "Waiter"),
            source = organization + name,
            renamed = organization + waiting,
            second = organization + ReworkPdfName("Waiter");
        using (PortableStorage storage = PathLengthStorage(parent, id, 156))
        {
            foreach (string relative in new[] { source, second })
            {
                string path = Path.Combine(shared, relative.Replace('/', '\\'));
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, TaggedPdf(relative));
            }
            storage.NormalizeEvidenceFilename(id, second, waiting);
            string before = Json.Serialize(MoveLedgerMap(storage, id));
            string[] touches = Touches(
                () =>
                {
                    foreach (string path in new[] { source, renamed })
                        RefusedForLength(
                            storage,
                            id,
                            "Rework of " + path,
                            "REWORK_" + Path.GetFileName(path),
                            SharedSide,
                            3,
                            () => storage.MoveEvidenceToRework(id, path)
                        );
                },
                shared
            );
            Assert(
                ShareWrites(touches).Length == 0
                    && !touches.Any(touch => touch.StartsWith("hash ", StringComparison.Ordinal))
                    && Json.Serialize(MoveLedgerMap(storage, id)) == before,
                "A REWORK name that is too long is refused with nothing read: " + String.Join(", ", touches)
            );
        }
    }
}
