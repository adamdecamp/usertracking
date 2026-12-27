using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// More of PortableShareMovesListingTests.cs: old copies and copies of a stopped Commit in Full Rescan listings, and
// Archive Preflight and Archive recovery beside waiting moves. Both still refuse to start while the status record says
// that moves wait, so these tests take the count out of that record.
internal static partial class PortableStorageTests
{
    // As when no move waited when the run began.
    private static void HideWaitingMoves(MoveFixture fixture)
    {
        string path = (string)InvokePrivate(
            fixture.Storage,
            "LocalWorkspaceStatePath",
            fixture.Storage.LocalWorkspacePath(fixture.SystemId)
        );
        Dictionary<string, object> state = Decode(
            (string)InvokePrivate(fixture.Storage, "ReadProtectedLocalJson", path, "workspace-state", 1024L * 1024)
        );
        state["pendingMoveCount"] = 0;
        InvokePrivate(fixture.Storage, "WriteProtectedLocalJson", path, "workspace-state", Json.Serialize(state));
    }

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
            SweepWatch(
                stage =>
                {
                    if (stage == "move-copy")
                        throw new IOException(SweepStop);
                },
                () => CommitFailure(fixture)
            );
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
        }
    }

    // Archive Preflight in a Full Rescan beside waiting moves: it leaves their files alone, and gives no file a name
    // one of them has.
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
            HideWaitingMoves(fixture);
            Dictionary<string, object> answer = Decode(
                fixture.Storage.ProcessReworkRetention(fixture.SystemId, "listing-rules", true)
            );
            string numbered = named.Replace(".pdf.zip", ".pdf_1.zip"),
                extracted = marked.Replace(".pdf", "_1.pdf");
            Assert(
                ((object[])answer["errors"]).Length == 0
                    && ((object[])answer["moved"]).Length == 2
                    && File.Exists(SharePath(fixture, wrong + waiting))
                    && File.Exists(SharePath(fixture, loose))
                    && File.Exists(SharePath(fixture, pdf))
                    && !File.Exists(SharePath(fixture, right + named))
                    && File.Exists(SharePath(fixture, right + numbered))
                    && !File.Exists(SharePath(fixture, marked))
                    && File.Exists(SharePath(fixture, extracted)),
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
    // back under a name a move holds.
    private static void RunListingRecovery(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "listing-recovery");
        using (fixture.Storage)
        {
            const string archive = "Organizations/GOV/GOV Archive/2026-01-02/";
            string source = (string)CommitDocument(fixture, "Active")["path"],
                file = "Renamed_" + Path.GetFileName(source),
                name = OrganizeCyber + file;
            Rename(fixture, source, file);
            AddSharedFile(fixture, archive + file, "recovery older");
            HideWaitingMoves(fixture);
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
            // An archived file that waits to come back is not put back under another record's name.
            string archived = archive + Path.GetFileName(DocumentPath("Back")),
                restored = OrganizeCyber + "Again_" + Path.GetFileName(archived),
                hash = Sha256(AddSharedFile(fixture, archived, "recovery back"));
            QueueMove(fixture.Storage, fixture.SystemId, archived, restored, "restore-saar", null, hash, false);
            HideWaitingMoves(fixture);
            file = Path.GetFileName(archived);
            before = ShareState(fixture);
            missing = RecoverActive(fixture, OrganizeTraining + file, file);
            Assert(
                ((object[])missing["restored"]).Length == 0
                    && ((object[])missing["errors"]).Length == 0
                    && ShareState(fixture) == before,
                "Archive recovery does not take the file of a waiting move: " + Json.Serialize(missing)
            );
            // A Document whose move was left for review because its file was gone is put back at its own name.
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
            HideWaitingMoves(fixture);
            present = RecoverActive(fixture, place, Path.GetFileName(place));
            Assert(
                reviewed
                    && ((object[])present["errors"]).Length == 0
                    && ((object[])present["restored"]).Length == 1
                    && File.ReadAllBytes(SharePath(fixture, place)).SequenceEqual(bytes),
                "Archive recovery still puts back the file of a move left for review: " + Json.Serialize(present)
            );
        }
    }
}
