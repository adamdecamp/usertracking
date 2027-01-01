using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// More of PortableShareMovesListingTests.cs: old copies and copies of a stopped Commit in Full Rescan listings, and
// Archive Preflight and Archive recovery beside waiting moves. Neither refuses to start while moves wait (local-first
// PR 9f).
internal static partial class PortableStorageTests
{
    // An old copy that Commit could not remove yet is not listed; any other file at its name is.
    private static void RunListingOldCopies(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-copies");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Pinned");
            string source = (string)artifact["path"],
                name = OrganizeTraining + Path.GetFileName(source);
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, source));
            Organize(fixture, source, "DTA Training");
            PointArtifact(artifact, name);
            using (new FileStream(SharePath(fixture, source), FileMode.Open, FileAccess.Read, FileShare.Read))
                Publish(fixture);
            Func<bool> hidden = () =>
                !ScanRows(fixture).ContainsKey(source) && !LocationRows(fixture).ContainsKey(source);
            Assert(
                File.Exists(SharePath(fixture, source))
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId)[name].ContainsKey("retireSource")
                    && hidden()
                    && ListsFile(fixture, ScanRows(fixture), name, name)
                    && Equals(ScanDiagnostics(fixture)["oldCopiesLeftOut"], 1)
                    && ComparedFiles(fixture, false).Length == 0,
                "An old copy that Commit still has to remove is not listed."
            );
            // With another time its bytes tell.
            File.SetLastWriteTimeUtc(SharePath(fixture, source), new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc));
            Assert(hidden(), "An old copy with another time is still the old copy.");
            // The Document is not at its new name: the old copy may be the last one, and Commit leaves it.
            File.Delete(SharePath(fixture, name));
            Assert(
                ListsFile(fixture, ScanRows(fixture), source, source)
                    && ListsFile(fixture, LocationRows(fixture), source, source),
                "An old copy with no file at the new name is listed."
            );
            File.WriteAllBytes(SharePath(fixture, name), bytes);
            AddSharedFile(fixture, source, "listing another file at the old name");
            Assert(
                ListsFile(fixture, ScanRows(fixture), source, source)
                    && ListsFile(fixture, LocationRows(fixture), source, source),
                "Another file at the old name is listed."
            );
            // A record made at the old name of a file that no record named follows it at the next Commit, so the old copy
            // goes all the same. A record of another Document keeps the name.
            string loose = DocumentPath("Unnamed"),
                looseName = OrganizeTraining + Path.GetFileName(loose);
            AddSharedFile(fixture, loose, "listing unnamed");
            Organize(fixture, loose, "DTA Training");
            using (new FileStream(SharePath(fixture, loose), FileMode.Open, FileAccess.Read, FileShare.Read))
                Publish(fixture);
            Dictionary<string, object> made = RecordFile(fixture, loose, new string('a', 64));
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            bool other = ListsFile(fixture, ScanRows(fixture), loose, loose);
            made.Remove("sha256");
            fixture.Storage.SaveSystemState(fixture.SystemId, MoveRequest(fixture));
            var rows = ScanRows(fixture);
            Publish(fixture);
            Assert(
                other
                    && !rows.ContainsKey(loose)
                    && ListsFile(fixture, rows, looseName, looseName)
                    && !File.Exists(SharePath(fixture, loose)),
                "An old copy whose new record follows the move is not listed: " + other + " " + Json.Serialize(rows)
            );
        }
    }

    // A Commit stopped after it copied the file; the move is then cancelled. The copy it made is not listed, as the
    // next Commit removes it.
    private static void RunListingStoppedCopy(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-stopped");
        using (fixture.Storage)
        {
            string source = DocumentPath("Stopped"),
                name = OrganizeTraining + Path.GetFileName(source);
            // Commit removes such a copy only when the list of published files can be read.
            CommitDocument(fixture, "Published");
            AddSharedFile(fixture, source, "listing stopped");
            Organize(fixture, source, "DTA Training");
            StopCommit(fixture, "move-copy");
            var rows = ScanRows(fixture);
            Assert(
                File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, name))
                    && !rows.ContainsKey(source)
                    && !rows.ContainsKey("")
                    && ListsFile(fixture, rows, name, name)
                    && ListsFile(fixture, LocationRows(fixture), name, name)
                    && ComparedFiles(fixture, false).Length == 0,
                "The copy of a stopped Commit is the one row of the waiting file."
            );
            Dictionary<string, object> back = Organize(fixture, name, "DoD Cyber Cert");
            rows = ScanRows(fixture);
            Assert(
                back.ContainsKey("cancelled")
                    && File.Exists(SharePath(fixture, name))
                    && ListsFile(fixture, rows, source, source)
                    && !rows.ContainsKey(name)
                    && !LocationRows(fixture).ContainsKey(name),
                "The copy left by the stopped Commit of a cancelled move is not listed: " + Json.Serialize(back)
            );
            Publish(fixture);
            Assert(
                !File.Exists(SharePath(fixture, name)) && ListsFile(fixture, ScanRows(fixture), source, source),
                "The next Commit removes it."
            );
            RunListingStoppedChain(fixture);
        }
    }

    // An old copy whose Document moves again, when the file has left its old name for the new one already: a Commit that
    // stopped, or another operator, took it there. The next Commit still removes the old copy, so it is not listed; it
    // is when the records turn that move back, as the file is not at the name the Document then has.
    private static void RunListingOldCopyOfMove(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-copy-moves");
        using (fixture.Storage)
            foreach (string state in new[] { "stopped", "other", "unnamed" })
            {
                Dictionary<string, object> artifact = state == "unnamed" ? null : CommitDocument(fixture, state);
                string first = artifact == null ? DocumentPath(state) : (string)artifact["path"];
                if (artifact == null)
                    AddSharedFile(fixture, first, "listing copy unnamed");
                string second = OrganizeTraining + Path.GetFileName(first),
                    name = OrganizeTraining + "Renamed_" + Path.GetFileName(first);
                Organize(fixture, first, "DTA Training");
                if (artifact != null)
                    PointArtifact(artifact, second);
                using (Pin(fixture, first))
                {
                    Publish(fixture);
                    Rename(fixture, second, Path.GetFileName(name));
                    if (artifact != null)
                        PointArtifact(artifact, name);
                    if (state == "stopped")
                        StopCommit(fixture, "move-retire");
                    else
                        File.Move(SharePath(fixture, second), SharePath(fixture, name));
                }
                if (state == "stopped")
                    fixture.Revision--;
                else
                    SaveRecords(fixture);
                var rows = ScanRows(fixture);
                var places = LocationRows(fixture);
                Assert(
                    File.Exists(SharePath(fixture, first))
                        && !File.Exists(SharePath(fixture, second))
                        && ListsFile(fixture, rows, name, name)
                        && ListsFile(fixture, places, name, name)
                        && !rows.ContainsKey(first)
                        && !places.ContainsKey(first),
                    "An old copy whose file is at its next name already is not listed ("
                        + state
                        + "): "
                        + Json.Serialize(rows)
                );
                if (state == "other")
                {
                    // Another file has the name: the old copy may be the last one, and Commit leaves it.
                    byte[] bytes = File.ReadAllBytes(SharePath(fixture, name));
                    AddSharedFile(fixture, name, "listing copy foreign");
                    Assert(
                        ListsFile(fixture, ScanRows(fixture), first, first)
                            && ListsFile(fixture, LocationRows(fixture), first, first),
                        "An old copy is listed when another file is at the next name."
                    );
                    File.WriteAllBytes(SharePath(fixture, name), bytes);
                    // The records of a page that did not save the new name yet.
                    PointArtifact(artifact, second);
                    SaveRecords(fixture);
                    Assert(
                        ListsFile(fixture, ScanRows(fixture), first, first),
                        "An old copy is listed when Commit cancels the next move."
                    );
                    PointArtifact(artifact, name);
                }
                if (artifact == null)
                {
                    // Commit points a record made at the name of the old copy at the name the file had, which cancels
                    // the next move.
                    RecordFile(fixture, first, null);
                    SaveRecords(fixture);
                    rows = ScanRows(fixture);
                    places = LocationRows(fixture);
                    Assert(
                        ListsFile(fixture, rows, first, first),
                        "So the old copy is listed: " + Json.Serialize(rows)
                    );
                }
                Publish(fixture);
                AssertSameRows(fixture, rows, places);
                Assert(
                    File.Exists(SharePath(fixture, first)) == (state == "unnamed"),
                    "Commit does with the old copy what the listing says (" + state + ")."
                );
            }
    }

    // The listings after a Commit have the rows they had before it.
    private static void AssertSameRows(
        MoveFixture fixture,
        Dictionary<string, List<Dictionary<string, object>>> rows,
        Dictionary<string, List<Dictionary<string, object>>> places
    )
    {
        var after = ScanRows(fixture);
        Assert(
            new HashSet<string>(rows.Keys, rows.Comparer).SetEquals(after.Keys)
                && new HashSet<string>(places.Keys, places.Comparer).SetEquals(LocationRows(fixture).Keys),
            "The listings before a Commit name the files they name after it: "
                + Json.Serialize(rows)
                + " "
                + Json.Serialize(after)
        );
    }

    // A Commit stopped after it copied a recorded file to its new name; the file then gets another name while the saved
    // records still give the one in between. Commit points those records at the last name and removes the copy, so
    // the copy is not listed. It stays, and is listed, for a record of another Document.
    private static void RunListingStoppedChain(MoveFixture fixture)
    {
        Dictionary<string, object> artifact = CommitDocument(fixture, "Middle");
        string source = (string)artifact["path"],
            between = OrganizeTraining + Path.GetFileName(source),
            name = OrganizeTraining + "Renamed_" + Path.GetFileName(source);
        Organize(fixture, source, "DTA Training");
        PointArtifact(artifact, between);
        SaveRecords(fixture);
        StopCommit(fixture, "move-copy");
        Rename(fixture, between, Path.GetFileName(name));
        var rows = ScanRows(fixture);
        var places = LocationRows(fixture);
        Assert(
            File.Exists(SharePath(fixture, between))
                && ListsFile(fixture, rows, name, source)
                && !IsExternal(rows, name)
                && !rows.ContainsKey(between)
                && ListsFile(fixture, places, name, source)
                && !places.ContainsKey(between),
            "A copy at a name in between is not listed while the saved records give that name: " + Json.Serialize(rows)
        );
        Dictionary<string, object> other = RecordFile(fixture, between, new string('a', 64));
        SaveRecords(fixture);
        Assert(
            ListsFile(fixture, ScanRows(fixture), between, between)
                && ListsFile(fixture, LocationRows(fixture), between, between),
            "A copy that a record of another Document names is listed."
        );
        fixture.Artifacts.Remove(other);
        SaveRecords(fixture);
        Publish(fixture);
        AssertSameRows(fixture, rows, places);
        Assert(
            !File.Exists(SharePath(fixture, between)) && !File.Exists(SharePath(fixture, source)),
            "Commit removes the copy at the name in between."
        );
    }

    private static void StopCommit(MoveFixture fixture, string at)
    {
        bool stopped = false;
        string failure = null;
        SweepWatch(
            stage =>
            {
                if (stage != at)
                    return;
                stopped = true;
                throw new IOException(SweepStop);
            },
            () => failure = CommitFailure(fixture)
        );
        Assert(stopped, "The Commit stops at " + at + ": " + failure);
    }

    // A published Document whose Commit stopped is not said to be added outside the app: its receipt is the one at the
    // old name, or the one at the new name once the Commit wrote that.
    private static void RunListingStoppedReceipts(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-receipts");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Receipt");
            string source = (string)artifact["path"],
                name = OrganizeTraining + Path.GetFileName(source);
            Organize(fixture, source, "DTA Training");
            PointArtifact(artifact, name);
            StopCommit(fixture, "move-copy");
            var rows = ScanRows(fixture);
            Assert(
                File.Exists(SharePath(fixture, source))
                    && ListsFile(fixture, rows, name, name)
                    && !IsExternal(rows, name),
                "The copy of a stopped Commit has the receipt of the old name: " + Json.Serialize(rows)
            );
            // Its copy has another time than the old file, so only the receipt that Commit writes for it describes it.
            File.SetLastWriteTimeUtc(SharePath(fixture, name), new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc));
            Assert(IsExternal(ScanRows(fixture), name), "No receipt describes the changed time.");
            StopCommit(fixture, "publication-evidence-verified");
            rows = ScanRows(fixture);
            Assert(
                File.Exists(SharePath(fixture, source))
                    && ListsFile(fixture, rows, name, name)
                    && !IsExternal(rows, name),
                "The copy of a stopped Commit has its own receipt: " + Json.Serialize(rows)
            );
            Publish(fixture);
            rows = ScanRows(fixture);
            Assert(ListsFile(fixture, rows, name, name) && !IsExternal(rows, name), "The same row after Commit.");
        }
    }

    // The old file is gone after a stopped Commit: the file at the new name is listed as Commit takes it.
    private static void RunListingStoppedWithoutSource(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-stopped-gone");
        using (fixture.Storage)
        {
            // Commit finished the move, and another file took the name since.
            Dictionary<string, object> artifact = CommitDocument(fixture, "Replaced");
            string source = (string)artifact["path"],
                name = OrganizeTraining + Path.GetFileName(source);
            Organize(fixture, source, "DTA Training");
            PointArtifact(artifact, name);
            StopCommit(fixture, "move-retire");
            fixture.Revision--;
            AddSharedFile(fixture, name, "listing replaced");
            var rows = ScanRows(fixture);
            Assert(
                !File.Exists(SharePath(fixture, source))
                    && MoveLedgerMap(fixture.Storage, fixture.SystemId)[name].ContainsKey("shareSource")
                    && !rows.ContainsKey("")
                    && !rows.ContainsKey(source)
                    && ListsFile(fixture, rows, name, name)
                    && ListsFile(fixture, LocationRows(fixture), name, name),
                "Another file at the new name of a finished move is listed as any other: " + Json.Serialize(rows)
            );
            Publish(fixture);
            Assert(
                ReviewOf(fixture, source) == null && ListsFile(fixture, ScanRows(fixture), name, name),
                "Commit finishes that move with the file at its name."
            );
            // The copy has the bytes the journal lists, which the move itself does not expect.
            source = DocumentPath("Journal");
            name = OrganizeTraining + Path.GetFileName(source);
            AddSharedFile(fixture, source, "listing journal");
            Organize(fixture, source, "DTA Training");
            StopCommit(fixture, "move-copy");
            File.Delete(SharePath(fixture, source));
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            map[name]["shareMoveSha256"] = new string('b', 64);
            InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
            rows = ScanRows(fixture);
            Assert(
                !rows.ContainsKey("")
                    && ListsFile(fixture, rows, name, name)
                    && ListsFile(fixture, LocationRows(fixture), name, name),
                "The file the journal lists is the file of the move: " + Json.Serialize(rows)
            );
            Publish(fixture);
            Assert(
                ReviewOf(fixture, source) == null && ListsFile(fixture, ScanRows(fixture), name, name),
                "Commit takes it for the file of the move too."
            );
        }
    }

    // Archive Preflight in a Full Rescan beside waiting moves: it leaves their files alone, and gives no file a name
    // one of them has. It queues its own moves beside them.
    private static void RunListingPreflight(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-preflight");
        using (fixture.Storage)
        {
            // SAARs in the dated Archive folder, which Archive Preflight takes to the SAAR Archive.
            const string wrong = "Organizations/GOV/GOV Archive/2026-01-02/",
                right = "Organizations/GOV/GOV SAAR Archive/";
            string waiting = "Sample_Waits_(GOV)_GEN_SAAR_02JAN2026.pdf.zip",
                named = "Sample_Named_(GOV)_GEN_SAAR_02JAN2026.pdf.zip",
                loose = DocumentPath("Loose"),
                held = Sha256(AddSharedFile(fixture, wrong + waiting, "preflight waits")),
                other = Sha256(AddSharedFile(fixture, loose, "preflight loose"));
            AddSharedFile(fixture, wrong + named, "preflight named");
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                wrong + waiting,
                "Organizations/GOV/GOV SAAR/" + waiting,
                "restore-saar",
                null,
                held,
                false
            );
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                loose,
                right + named,
                "archive",
                "Permanent SAAR",
                other,
                false
            );
            // A REWORK ZIP whose PDF would get the name of a waiting move.
            string pdf = AddSharedPdf(fixture, "Marked"),
                marked = "Organizations/GOV/REWORK_" + Path.GetFileName(pdf);
            Assert(
                (string)ReworkBatch(fixture, pdf, false)["reworked"] == marked,
                "The PDF waits for its REWORK name."
            );
            AddSharedFile(fixture, marked + ".zip", "preflight marked");
            // A file of another type whose REWORK name a waiting move has.
            const string note = "Organizations/GOV/Sample_Note.docx",
                noteName = "Organizations/GOV/REWORK_Sample_Note.docx";
            string first = DocumentPath("First"),
                second = DocumentPath("Second");
            File.WriteAllText(SharePath(fixture, note), "preflight note");
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                first,
                noteName,
                "rename",
                null,
                Sha256(AddSharedFile(fixture, first, "preflight first")),
                false
            );
            // A disabled SAAR whose name is too long for the SAAR Archive; a waiting move has the shortened name.
            string workspace = fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                disabled = PathLengthName(
                    Math.Max(workspace.Length, fixture.Shared.Length),
                    right,
                    261,
                    "GEN_SAAR",
                    "_DISABLED.pdf.zip"
                );
            string fitted = (string)InvokePrivate(
                null,
                "FitFilenameForDirectory",
                SharePath(fixture, right).TrimEnd('\\'),
                disabled,
                ".pdf.zip",
                false
            );
            Func<int, string> shortened = index =>
                right
                + (string)InvokePrivate(
                    null,
                    "ArchiveName",
                    fixture.Shared,
                    workspace,
                    right,
                    fitted,
                    ".pdf.zip",
                    index,
                    0
                );
            AddSharedFile(fixture, "Organizations/GOV/" + disabled, "preflight disabled");
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                second,
                shortened(0),
                "archive",
                "Permanent SAAR",
                Sha256(AddSharedFile(fixture, second, "preflight second")),
                false
            );
            string before = ShareSnapshot(fixture);
            Dictionary<string, object> answer = Decode(
                fixture.Storage.ProcessReworkRetention(fixture.SystemId, "listing-rules", true)
            );
            var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
            Func<string, string> sourceOf = name => map.ContainsKey(name) ? (string)map[name]["shareSource"] : null;
            string numbered = named.Replace(".pdf.zip", "_1.pdf.zip"),
                extracted = marked.Replace(".pdf", "_1.pdf");
            Assert(
                ((object[])answer["errors"]).Length == 0
                    && ((object[])answer["moved"]).Length == 4
                    && ShareSnapshot(fixture) == before
                    && LedgerCount(map) == 8
                    && sourceOf("Organizations/GOV/GOV SAAR/" + waiting) == wrong + waiting
                    && sourceOf(right + named) == loose
                    && sourceOf(marked) == pdf
                    && sourceOf(noteName) == first
                    && sourceOf(shortened(0)) == second
                    && sourceOf(right + numbered) == wrong + named
                    && sourceOf(noteName.Replace(".docx", "_1.docx")) == note
                    && sourceOf(shortened(1)) == "Organizations/GOV/" + disabled
                    && !File.Exists(Path.Combine(workspace, marked.Replace('/', Path.DirectorySeparatorChar)))
                    && File.Exists(Path.Combine(workspace, extracted.Replace('/', Path.DirectorySeparatorChar))),
                "Archive Preflight leaves waiting files and names alone: " + Json.Serialize(answer)
            );
        }
    }

    private static Dictionary<string, object> RecoverActive(MoveFixture fixture, string path, string filename)
    {
        var item = new Dictionary<string, object>
        {
            { "userId", "user-1" },
            { "organization", "GOV" },
            { "kind", "DoD Cyber Cert" },
            { "filename", filename },
            { "path", path },
        };
        return Decode(
            fixture.Storage.RestoreActiveEvidence(
                fixture.SystemId,
                Encoding.UTF8.GetBytes(
                    Json.Serialize(new Dictionary<string, object> { { "items", new object[] { item } } })
                )
            )
        );
    }

    // Archive recovery beside waiting moves: a record of a waiting file is not missing, and no archived file is put
    // back under a name a move holds. The records follow the move, as they do after the settle step of a Full Rescan
    // (PortableSyncRun.cs), which this request runs first.
    private static void RunListingRecovery(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-recovery");
        using (fixture.Storage)
        {
            const string archive = "Organizations/GOV/GOV Archive/2026-01-02/";
            Dictionary<string, object> waiting = CommitDocument(fixture, "Active");
            string source = (string)waiting["path"],
                file = "Renamed_" + Path.GetFileName(source),
                name = OrganizeCyber + file;
            Rename(fixture, source, file);
            PointArtifact(waiting, name);
            SaveRecords(fixture);
            AddSharedFile(fixture, archive + file, "recovery older");
            string before = ShareState(fixture);
            Dictionary<string, object> present = RecoverActive(fixture, name, file),
                missing = RecoverActive(fixture, OrganizeTraining + file, file);
            Assert(
                ((object[])present["restored"]).Length == 0
                    && ((object[])present["errors"]).Length == 0
                    && ((object[])missing["restored"]).Length == 0
                    && ((object[])missing["errors"]).Length == 1
                    && Json.Serialize(missing["errors"]).Contains("A file move that is not finished has this file")
                    && ShareState(fixture) == before,
                "Archive recovery leaves a waiting file and its name alone: "
                    + Json.Serialize(new object[] { present, missing })
            );
            // With its file gone the waiting Document is not present, and the operator is told.
            byte[] active = File.ReadAllBytes(SharePath(fixture, source));
            File.Delete(SharePath(fixture, source));
            missing = RecoverActive(fixture, name, file);
            File.WriteAllBytes(SharePath(fixture, source), active);
            Assert(
                ((object[])missing["restored"]).Length == 0
                    && ((object[])missing["errors"]).Length == 1
                    && Json.Serialize(missing["errors"]).Contains("A file move that is not finished has this file"),
                "Archive recovery reports a waiting Document whose file is gone: " + Json.Serialize(missing)
            );
            // An archived file that waits to come back is not put back under another record's name.
            string archived = archive + Path.GetFileName(DocumentPath("Back")),
                restored = OrganizeCyber + "Again_" + Path.GetFileName(archived),
                hash = Sha256(AddSharedFile(fixture, archived, "recovery back"));
            QueueMove(fixture.Storage, fixture.SystemId, archived, restored, "restore-saar", null, hash, false);
            file = Path.GetFileName(archived);
            before = ShareState(fixture);
            missing = RecoverActive(fixture, OrganizeTraining + file, file);
            Assert(
                ((object[])missing["restored"]).Length == 0
                    && ((object[])missing["errors"]).Length == 0
                    && ShareState(fixture) == before,
                "Archive recovery does not take the file of a waiting move: " + Json.Serialize(missing)
            );
            // A Document whose move was left for review because its file was gone is answered in the Recovery Center
            // first. After Keep Where It Is its file is queued to go back to its own name.
            Dictionary<string, object> lost = CommitDocument(fixture, "Lost");
            string place = (string)lost["path"],
                kept = archive + Path.GetFileName(place);
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, place));
            Organize(fixture, place, "DTA Training");
            File.Delete(SharePath(fixture, place));
            PointArtifact(lost, OrganizeTraining + Path.GetFileName(place));
            Publish(fixture);
            PointArtifact(lost, place);
            File.WriteAllBytes(SharePath(fixture, kept), bytes);
            bool reviewed = ReviewOf(fixture, place) != null;
            missing = RecoverActive(fixture, place, Path.GetFileName(place));
            PostReview(fixture, "dismiss", place, place);
            present = RecoverActive(fixture, place, Path.GetFileName(place));
            Assert(
                reviewed
                    && RestoreRows(missing).Length == 0
                    && Json.Serialize(missing["errors"]).Contains("This file has a move left for review.")
                    && IsQueuedRestore(present, kept, place),
                "Archive recovery puts back the file of a move left for review once that is answered: "
                    + Json.Serialize(new object[] { missing, present })
            );
            Publish(fixture);
            Assert(
                File.ReadAllBytes(SharePath(fixture, place)).SequenceEqual(bytes)
                    && !File.Exists(SharePath(fixture, kept)),
                "The next Commit puts it back: " + LoggedMoves(fixture)
            );
        }
    }

    // Archive recovery takes no archived copy that the next Commit removes. When it is the last file of its Document,
    // Commit leaves it, and its move back is queued.
    private static void RunListingRecoveryCopies(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-last-copy");
        using (fixture.Storage)
        {
            // An old copy: the Document came back from the Archive, where its file could not be removed.
            Dictionary<string, object> artifact = CommitDocument(fixture, "Return");
            string active = (string)artifact["path"],
                archived = ArchivePath(fixture, artifact),
                sha256 = (string)artifact["sha256"];
            byte[] bytes = File.ReadAllBytes(SharePath(fixture, active));
            Queue(fixture, active, archived, "archive", sha256);
            PointArtifact(artifact, archived);
            Publish(fixture);
            Queue(fixture, archived, active, "restore-saar", sha256);
            PointArtifact(artifact, active);
            using (Pin(fixture, archived))
                Publish(fixture);
            Assert(
                (string)MoveLedgerMap(fixture.Storage, fixture.SystemId)[active]["retireSource"] == archived,
                "The archived file waits to be removed."
            );
            AssertLastCopyRestored(fixture, active, archived, bytes);
            Publish(fixture);
            Assert(
                ReviewOf(fixture, active) == null
                    && !MoveLedgerMap(fixture.Storage, fixture.SystemId)[active].ContainsKey("retireSource")
                    && File.ReadAllBytes(SharePath(fixture, active)).SequenceEqual(bytes),
                "The next Commit has nothing left to remove."
            );
            // The copy of a stopped Commit whose archive was undone since.
            artifact = CommitDocument(fixture, "Undone");
            active = (string)artifact["path"];
            archived = ArchivePath(fixture, artifact);
            sha256 = (string)artifact["sha256"];
            bytes = File.ReadAllBytes(SharePath(fixture, active));
            Queue(fixture, active, archived, "archive", sha256);
            PointArtifact(artifact, archived);
            StopCommit(fixture, "move-copy");
            Assert(Queue(fixture, archived, active, "archive", sha256) == active, "The archive is undone.");
            PointArtifact(artifact, active);
            SaveRecords(fixture);
            AssertLastCopyRestored(fixture, active, archived, bytes);
            Publish(fixture);
            Assert(
                File.ReadAllBytes(SharePath(fixture, active)).SequenceEqual(bytes),
                "The next Commit leaves the file that was put back."
            );
        }
    }

    private static void AssertLastCopyRestored(MoveFixture fixture, string active, string archived, byte[] bytes)
    {
        string file = Path.GetFileName(active),
            before = ShareState(fixture);
        // The record names another place, so the Archive is searched while the Document is where it belongs.
        Dictionary<string, object> kept = RecoverActive(fixture, OrganizeTraining + file, file);
        Assert(
            ((object[])kept["restored"]).Length == 0
                && ((object[])kept["errors"]).Length == 0
                && ShareState(fixture) == before,
            "Archive recovery leaves a copy that Commit removes: " + Json.Serialize(kept)
        );
        File.Delete(SharePath(fixture, active));
        Dictionary<string, object> back = RecoverActive(fixture, active, file);
        Assert(
            IsQueuedRestore(back, archived, active) && WaitsAsRestore(fixture, archived, active),
            "Archive recovery queues the last copy of a Document: " + Json.Serialize(back)
        );
        Dictionary<string, object> result = Publish(fixture);
        Assert(
            MoveCount(result, "applied") == 1
                && !File.Exists(SharePath(fixture, archived))
                && File.ReadAllBytes(SharePath(fixture, active)).SequenceEqual(bytes),
            "The next Commit puts it back: " + Json.Serialize(result)
        );
    }
}
