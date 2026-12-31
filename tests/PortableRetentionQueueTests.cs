using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

// Archive Preflight in a Full Rescan queues its moves (local-first PR 9g, PortableRetentionQueue.cs).
internal static partial class PortableStorageTests
{
    internal static void RunRetentionQueue(string parent)
    {
        RunRetentionOtherTypeAtCommit(parent);
        RunRetentionPipeline(parent);
        RunRetentionHeld(parent);
        RunRetentionTakenName(parent);
        RunRetentionLockFile(parent);
        RunRetentionZips(parent);
        RunRetentionRefusals(parent);
        RunRetentionOlderLayout(parent);
    }

    // Commit moves a file that is neither PDF nor ZIP like any other: its check, its verified copy, its receipt, the
    // removal of the old file and the next listing. The receipt is of the file under its REWORK name.
    private static void RunRetentionOtherTypeAtCommit(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "retention-type");
        using (fixture.Storage)
        {
            const string source = "Organizations/GOV/Sample_Note.docx",
                target = "Organizations/GOV/REWORK_Sample_Note.docx";
            byte[] bytes = Encoding.UTF8.GetBytes("retention note, not a PDF");
            Directory.CreateDirectory(Path.GetDirectoryName(SharePath(fixture, source)));
            File.WriteAllBytes(SharePath(fixture, source), bytes);
            QueueMove(fixture.Storage, fixture.SystemId, source, target, "rework", null, Sha256(bytes), false);
            Dictionary<string, object> result = Publish(fixture);
            var receipts =
                (Dictionary<string, Dictionary<string, object>>)
                    typeof(PortableStorage)
                        .GetMethod("LoadPublishedEvidence", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(fixture.Storage, new object[] { fixture.Shared, "GOV", null });
            Assert(
                MoveCount(result, "applied") == 1
                    && MoveLines(result) == ""
                    && !File.Exists(SharePath(fixture, source))
                    && File.ReadAllBytes(SharePath(fixture, target)).SequenceEqual(bytes)
                    && receipts.ContainsKey(target)
                    && (string)receipts[target]["sha256"] == Sha256(bytes)
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && ReviewOf(fixture, source) == null,
                "Commit moves a file of another type to its REWORK name: " + Json.Serialize(result)
            );
            var rows = ScanRows(fixture);
            Assert(
                rows.ContainsKey(target) && !rows.ContainsKey(source) && MoveCount(Publish(fixture), "applied") == 0,
                "The next Full Rescan and the next Commit work after it: " + Json.Serialize(rows)
            );
        }
    }

    private const string RetentionSaarArchive = "Organizations/GOV/GOV SAAR Archive/";
    private const string RetentionSuperseded = "Organizations/GOV/GOV Archive/Superseded/";

    private static string DisabledSaarName(string tag)
    {
        return "Sample_" + tag + "_(GOV)_GEN_SAAR_DISABLED_02JAN2026.pdf.zip";
    }

    private static Dictionary<string, object> RunFullRescan(MoveFixture fixture)
    {
        StartFullRescan(fixture);
        return Decode(fixture.Storage.RunSyncPipeline(fixture.SystemId, "retention-rules", true, null, false));
    }

    private static Dictionary<string, object>[] RetentionRows(
        Dictionary<string, object> pipeline,
        string list = "moved"
    )
    {
        return ((object[])((Dictionary<string, object>)pipeline["retention"])[list])
            .Cast<Dictionary<string, object>>()
            .ToArray();
    }

    private static string[] ScanPaths(Dictionary<string, object> pipeline)
    {
        return ((object[])((Dictionary<string, object>)pipeline["scan"])["items"])
            .Cast<Dictionary<string, object>>()
            .Select(item => (string)item["path"])
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static string LedgerSource(MoveFixture fixture, string name)
    {
        var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
        return map.ContainsKey(name) ? MapText(map[name], "shareSource") : null;
    }

    private static string[] SharedFolders(MoveFixture fixture)
    {
        return Directory.GetDirectories(
            Path.Combine(fixture.Shared, "Organizations"),
            "*",
            SearchOption.AllDirectories
        );
    }

    // Archive Preflight queues every kind of move, extracts a REWORK ZIP into the local copy, and changes no file or
    // folder of the organizations on the system folder. The scan of the same call uses its listing again and does not
    // list the old names. The next Commit does the moves, and a second Full Rescan after it finds nothing to do: no
    // second move and no second REWORK PDF.
    private static void RunRetentionPipeline(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "retention-run");
        using (fixture.Storage)
        {
            string saar = DisabledSaarName("Gone"),
                wrong = "Sample_Wrong_(GOV)_GEN_SAAR_02JAN2026.pdf.zip",
                dated =
                    "Sample_Dated_(GOV)_User_Agreement_"
                    + DateTime
                        .UtcNow.AddYears(-1)
                        .ToString("ddMMMyyyy", CultureInfo.InvariantCulture)
                        .ToUpperInvariant()
                    + ".pdf.zip",
                zip = "Organizations/GOV/REWORK_" + DisabledSaarName("Marked"),
                pdf = zip.Substring(0, zip.Length - ".zip".Length),
                note = "Organizations/GOV/Sample_Note.docx",
                noteName = "Organizations/GOV/REWORK_Sample_Note.docx",
                today = "Organizations/GOV/GOV Archive/" + fixture.Today + "/";
            AddSharedFile(fixture, "Organizations/GOV/" + saar, "retention gone");
            AddSharedFile(fixture, RetentionSuperseded + wrong, "retention wrong");
            AddSharedFile(fixture, RetentionSuperseded + dated, "retention dated");
            AddSharedFile(fixture, zip, "retention marked");
            File.WriteAllText(SharePath(fixture, note), "retention note");
            string before = ShareSnapshot(fixture);
            string[] folders = SharedFolders(fixture);
            Dictionary<string, object> run = RunFullRescan(fixture),
                diagnostics = (Dictionary<string, object>)run["diagnostics"];
            Dictionary<string, object>[] rows = RetentionRows(run);
            Assert(
                rows.Length == 5
                    && rows.All(row => Equals(row["queued"], true))
                    && RetentionRows(run, "errors").Length == 0
                    && ShareSnapshot(fixture) == before
                    && SharedFolders(fixture).SequenceEqual(folders),
                "Archive Preflight in a Full Rescan changes nothing on the system folder: "
                    + Json.Serialize(run["retention"])
            );
            Assert(
                LedgerSource(fixture, RetentionSaarArchive + saar) == "Organizations/GOV/" + saar
                    && LedgerSource(fixture, RetentionSaarArchive + wrong) == RetentionSuperseded + wrong
                    && LedgerSource(fixture, today + dated) == RetentionSuperseded + dated
                    && LedgerSource(fixture, noteName) == note
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 4
                    && EvidenceMapVersion(fixture.Storage, fixture.SystemId) == 3,
                "The moves wait in the ledger, in a map that an older launcher does not read: "
                    + Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId))
            );
            Assert(
                Equals(diagnostics["snapshotInvalidatedByMutations"], false)
                    && Equals(diagnostics["singlePassReused"], true)
                    && ScanPaths(run)
                        .SequenceEqual(new[] { noteName, zip }.OrderBy(path => path, StringComparer.Ordinal)),
                "The scan of the same call shows the result: " + String.Join(", ", ScanPaths(run))
            );
            Assert(
                File.ReadAllBytes(LocalOrganizationFile(fixture, pdf)).SequenceEqual(TaggedPdf("retention marked"))
                    && rows.Count(row => (string)row["bucket"] == "Rework Extraction" && (string)row["archived"] == pdf)
                        == 1
                    && !File.Exists(LocalOrganizationFile(fixture, RetentionSaarArchive + Path.GetFileName(pdf))),
                "The PDF of the REWORK ZIP is in the local copy, and no other check of the run archives it."
            );
            Dictionary<string, object> result = Publish(fixture);
            string[] after = OrganizationFiles(fixture);
            Assert(
                MoveCount(result, "applied") == 4
                    && MoveCount(result, "reviewed") == 0
                    && after.SequenceEqual(
                        new[]
                        {
                            RetentionSaarArchive + saar,
                            RetentionSaarArchive + wrong,
                            today + dated,
                            noteName,
                            zip,
                        }.OrderBy(path => path, StringComparer.Ordinal)
                    ),
                "The next Commit does the four moves: " + String.Join(", ", after) + " " + MoveLines(result)
            );
            run = RunFullRescan(fixture);
            Assert(
                RetentionRows(run).Length == 0
                    && RetentionRows(run, "errors").Length == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && Directory.GetFiles(Path.GetDirectoryName(LocalOrganizationFile(fixture, pdf)), "REWORK_*").Length
                        == 1
                    && OrganizationFiles(fixture).SequenceEqual(after),
                "A Full Rescan after that Commit moves nothing and makes no second REWORK PDF: "
                    + Json.Serialize(run["retention"])
            );
        }
    }

    // A disabled SAAR that a record names. With the review open a Commit leaves its move waiting; when the review is
    // dropped the next Commit cancels it with one line, and a Full Rescan finds the file and queues it again. A Full
    // Rescan cancels it as well. After Apply no record names the file, or a disabled user's record has the new name:
    // the move is applied, not reviewed.
    private static void RunRetentionHeld(string parent)
    {
        foreach (bool follows in new[] { false, true })
        {
            MoveFixture fixture = NewMoveFixture(parent, follows ? "retention-follow" : "retention-drop");
            using (fixture.Storage)
            {
                string source = "Organizations/GOV/" + DisabledSaarName("Held"),
                    target = RetentionSaarArchive + DisabledSaarName("Held");
                Dictionary<string, object> artifact = RecordFile(
                    fixture,
                    source,
                    Sha256(AddSharedFile(fixture, source, "retention held"))
                );
                artifact["kind"] = "SAAR";
                Publish(fixture);
                Assert(RetentionRows(RunFullRescan(fixture)).Length == 1, "The recorded disabled SAAR is queued.");
                SaveSyncReview(fixture);
                Dictionary<string, object> open = Publish(fixture);
                Assert(
                    MoveCount(open, "held") == 1
                        && WaitsHeld(fixture, source, target)
                        && ReadOnlyPaths(fixture).SequenceEqual(new[] { source }),
                    "With the review open the move waits: " + LoggedMoves(fixture)
                );
                ClearSyncReview(fixture);
                Dictionary<string, object> dropped = Publish(fixture);
                Assert(
                    MoveCount(dropped, "applied") + MoveCount(dropped, "reviewed") == 0
                        && File.Exists(SharePath(fixture, source))
                        && LedgerSource(fixture, target) == null
                        && Logged(fixture, "COMMIT FILE MOVE CANCELLED: records still name " + source) == 1,
                    "A Commit after the review was dropped cancels the move: " + LoggedMoves(fixture)
                );
                Assert(
                    RetentionRows(RunFullRescan(fixture)).Length == 1
                        && RetentionRows(RunFullRescan(fixture)).Length == 1,
                    "The next Full Rescan finds the file again, also when a Full Rescan before it was not committed."
                );
                SaveSyncReview(fixture);
                Assert(WaitsHeld(fixture, source, target), "The new run holds its own move.");
                if (follows)
                    PointArtifact(artifact, target);
                else
                    fixture.Artifacts.Clear();
                ClearSyncReview(fixture);
                Dictionary<string, object> applied = Publish(fixture);
                Assert(
                    MoveCount(applied, "applied") == 1
                        && MoveCount(applied, "reviewed") == 0
                        && !File.Exists(SharePath(fixture, source))
                        && File.Exists(SharePath(fixture, target))
                        && ReadOnlyPaths(fixture).SequenceEqual(follows ? new[] { target } : new string[0]),
                    "After Apply the move is applied, not reviewed: " + LoggedMoves(fixture)
                );
            }
        }
    }

    // The page records the name of a proposed disabled user's SAAR from the answer, and no record names the file, so a
    // Commit moves it while the review is open. A name that another file has in the SAAR Archive is therefore not given.
    // The name of the same file is: Commit uses the copy, also when a record gives the hash of the PDF in it. A name that
    // another file took after the scan is not confirmed once Commit gave it up.
    private static void RunRetentionTakenName(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "retention-taken");
        using (fixture.Storage)
        {
            string clash = DisabledSaarName("Clash"),
                same = DisabledSaarName("Same"),
                inner = DisabledSaarName("Inner"),
                late = DisabledSaarName("Late");
            Func<string, string> numbered = name =>
                RetentionSaarArchive + name.Substring(0, name.Length - ".pdf.zip".Length) + "_1.pdf.zip";
            byte[] older = AddSharedFile(fixture, RetentionSaarArchive + clash, "retention older scan"),
                newer = AddSharedFile(fixture, "Organizations/GOV/" + clash, "retention newer scan"),
                lateBytes = AddSharedFile(fixture, "Organizations/GOV/" + late, "retention late");
            foreach (string name in new[] { same, inner })
            {
                AddSharedFile(fixture, "Organizations/GOV/" + name, "retention twice " + name);
                File.Copy(
                    SharePath(fixture, "Organizations/GOV/" + name),
                    SharePath(fixture, RetentionSaarArchive + name)
                );
            }
            RecordFile(fixture, "Organizations/GOV/" + inner, Sha256(TaggedPdf("retention twice " + inner)))["kind"] =
                "SAAR";
            Publish(fixture);
            Dictionary<string, string> archived = RetentionRows(RunFullRescan(fixture))
                .ToDictionary(row => Path.GetFileName((string)row["source"]), row => (string)row["archived"]);
            Assert(
                archived.Count == 4
                    && archived[clash] == numbered(clash)
                    && archived[same] == RetentionSaarArchive + same
                    && archived[inner] == RetentionSaarArchive + inner
                    && archived[late] == RetentionSaarArchive + late,
                "A name that another file has in the SAAR Archive is not given: " + Json.Serialize(archived)
            );
            SaveSyncReview(fixture);
            byte[] other = AddSharedFile(fixture, RetentionSaarArchive + late, "retention other");
            Dictionary<string, object> result = Publish(fixture);
            Assert(
                MoveCount(result, "applied") == 3
                    && MoveCount(result, "held") == 1
                    && File.ReadAllBytes(SharePath(fixture, archived[clash])).SequenceEqual(newer)
                    && File.ReadAllBytes(SharePath(fixture, RetentionSaarArchive + clash)).SequenceEqual(older)
                    && !File.Exists(SharePath(fixture, "Organizations/GOV/" + same))
                    && !File.Exists(SharePath(fixture, numbered(same))),
                "A Commit with the review open moves the file to the name the review has: " + LoggedMoves(fixture)
            );
            Assert(
                File.ReadAllBytes(SharePath(fixture, RetentionSaarArchive + late)).SequenceEqual(other)
                    && File.ReadAllBytes(SharePath(fixture, numbered(late))).SequenceEqual(lateBytes)
                    && ConfirmMoves(fixture, archived[clash], archived[same], archived[late], numbered(late))
                        == "yes yes no yes",
                "A name that the move gave up is not confirmed, although another file has it: "
                    + ConfirmMoves(fixture, archived[clash], archived[same], archived[late], numbered(late))
            );
        }
    }

    // The lock file of an open Office document is not queued: it is gone by the next Commit.
    private static void RunRetentionLockFile(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "retention-lock");
        using (fixture.Storage)
        {
            string file = SharePath(fixture, "Organizations/GOV/~$mple_Note.docx");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, "retention lock");
            Dictionary<string, object> run = RunFullRescan(fixture);
            bool left = File.Exists(file);
            File.Delete(file);
            Assert(
                left
                    && RetentionRows(run).Length == 0
                    && RetentionRows(run, "errors").Length == 0
                    && MoveCount(Publish(fixture), "reviewed") == 0
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "The lock file of an open document is left alone: " + Json.Serialize(run["retention"])
            );
        }
    }

    // The REWORK ZIPs whose PDF is there already, one in an Archive folder and one that cannot be read.
    private static void RunRetentionZips(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "retention-zips");
        using (fixture.Storage)
        {
            // Its PDF is beside it on the system folder, as an earlier release left it.
            string beside = ReworkMarked("Beside"),
                archived = "Organizations/GOV/GOV Archive/2026-01-02/REWORK_" + DisabledSaarName("Old"),
                invalid = ReworkMarked("Invalid") + ".zip",
                other = ReworkMarked("Other");
            AddSharedFile(fixture, beside + ".zip", "retention beside");
            File.WriteAllBytes(SharePath(fixture, beside), TaggedPdf("retention beside"));
            // Another PDF has the name on the system folder, so this one is not there yet.
            AddSharedFile(fixture, other + ".zip", "retention other");
            File.WriteAllBytes(SharePath(fixture, other), TaggedPdf("retention another"));
            AddSharedFile(fixture, archived, "retention old");
            File.WriteAllText(SharePath(fixture, invalid), "not a ZIP");
            Dictionary<string, object> run = RunFullRescan(fixture);
            Dictionary<string, object>[] rows = RetentionRows(run),
                errors = RetentionRows(run, "errors");
            string local = Path.GetDirectoryName(LocalOrganizationFile(fixture, beside));
            Assert(
                rows.Length == 2
                    && rows.Single(row => (string)row["bucket"] == "Rework Extraction")["source"].Equals(other + ".zip")
                    && LedgerSource(fixture, RetentionSaarArchive + Path.GetFileName(archived)) == archived
                    && Directory
                        .GetFiles(local, "REWORK_*")
                        .Select(Path.GetFileName)
                        .SequenceEqual(new[] { Path.GetFileName(other) })
                    && errors.Length == 1
                    && (string)errors[0]["path"] == invalid
                    && ((string)errors[0]["message"]).StartsWith(
                        "Rework extraction failed: ",
                        StringComparison.Ordinal
                    ),
                "Only a PDF that is nowhere yet is extracted, and none from an Archive folder: "
                    + Json.Serialize(run["retention"])
            );
            // With another name in the local copy, and once a Commit has published it, it is still that PDF.
            string renamed = "Organizations/GOV/Sample_Other_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf";
            Action<string> none = place =>
            {
                run = RunFullRescan(fixture);
                Assert(
                    RetentionRows(run).Length == 0 && Directory.GetFiles(local, "REWORK_*").Length == 0,
                    "A PDF that is " + place + " is not extracted again: " + Json.Serialize(run["retention"])
                );
            };
            fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, other, Path.GetFileName(renamed), false);
            none("under another name in the local copy");
            string organized = (string)
                Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, renamed, "DoD Cyber Cert"))["organized"];
            none("filed in the local copy and waiting for Commit");
            Dictionary<string, object> artifact = RecordFile(fixture, organized, Sha256(TaggedPdf("retention other")));
            Publish(fixture);
            Assert(
                Directory.GetFiles(local, "*.pdf").Length == 0 && File.Exists(SharePath(fixture, organized + ".zip")),
                "A Commit publishes the corrected PDF: " + String.Join(", ", Directory.GetFiles(local))
            );
            none("a Document this computer committed");
            // Its file is renamed by hand to a REWORK ZIP and its record removed: the map still has the hash, but the PDF
            // is only in the ZIPs. One of them is extracted, and the other has the same PDF.
            fixture.Artifacts.Remove(artifact);
            File.Move(SharePath(fixture, organized + ".zip"), SharePath(fixture, ReworkMarked("Renamed") + ".zip"));
            Publish(fixture);
            run = RunFullRescan(fixture);
            Assert(
                RetentionRows(run).Length == 1
                    && (string)RetentionRows(run)[0]["bucket"] == "Rework Extraction"
                    && Directory.GetFiles(local, "REWORK_*").Length == 1,
                "The PDF of a Document whose file is gone is extracted: " + Json.Serialize(run["retention"])
            );
        }
    }

    // What Archive Preflight leaves where it is, with the reason: a file with a move left for review, one whose name a
    // new local file has, and one that Commit could not copy.
    private static void RunRetentionRefusals(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "retention-refused");
        using (fixture.Storage)
        {
            string reviewed = "Organizations/GOV/" + DisabledSaarName("Review"),
                local = "Organizations/GOV/" + DisabledSaarName("Local"),
                large = "Organizations/GOV/Sample_Large.docx";
            AddSharedFile(fixture, reviewed, "retention review");
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                reviewed,
                RetentionSaarArchive + Path.GetFileName(reviewed),
                "archive",
                "Permanent SAAR",
                new string('b', 64),
                false
            );
            Publish(fixture);
            Assert(ReviewOf(fixture, reviewed) != null, "The changed file is left for review.");
            AddSharedFile(fixture, local, "retention shared");
            File.Copy(SharePath(fixture, reviewed), LocalOrganizationFile(fixture, local));
            using (FileStream stream = File.Create(SharePath(fixture, large)))
                stream.SetLength(111L * 1024 * 1024);
            string entries = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId));
            Dictionary<string, object> run = RunFullRescan(fixture);
            Dictionary<string, string> errors = RetentionRows(run, "errors")
                .ToDictionary(row => (string)row["path"], row => (string)row["message"]);
            Assert(
                RetentionRows(run).Length == 0
                    && errors.Count == 3
                    && errors[reviewed].StartsWith("This file has a move left for review.", StringComparison.Ordinal)
                    && errors[local]
                        .StartsWith("The local copy has a new file with this name", StringComparison.Ordinal)
                    && errors[large] == "The file exceeds the 100 MB evidence limit, so a Commit cannot move it."
                    && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == entries
                    && new[] { reviewed, local, large }.All(path => File.Exists(SharePath(fixture, path))),
                "Three files stay where they are, with the reason: " + Json.Serialize(run["retention"])
            );
        }
    }

    // A file in an older folder layout moves at once, as before, and is not marked queued. One of its moves makes the
    // scan list the system folder again.
    private static void RunRetentionOlderLayout(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "retention-older");
        using (fixture.Storage)
        {
            string saar = "User Evidence/GOV/" + DisabledSaarName("Older"),
                note = "User Evidence/GOV/Sample_Older.docx";
            AddSharedFile(fixture, saar, "retention older");
            File.WriteAllText(SharePath(fixture, note), "retention older note");
            Dictionary<string, object> run = RunFullRescan(fixture);
            Dictionary<string, object>[] rows = RetentionRows(run);
            Assert(
                rows.Length == 2
                    && rows.All(row =>
                        !row.ContainsKey("queued") && File.Exists(SharePath(fixture, (string)row["archived"]))
                    )
                    && !File.Exists(SharePath(fixture, saar))
                    && !File.Exists(SharePath(fixture, note))
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0
                    && Equals(((Dictionary<string, object>)run["diagnostics"])["snapshotInvalidatedByMutations"], true),
                "Files outside Organizations move at once: " + Json.Serialize(run["retention"])
            );
        }
    }
}
