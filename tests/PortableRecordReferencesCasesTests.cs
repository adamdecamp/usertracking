using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// More cases of Commit's reference step, with the fixture of PortableRecordReferencesTests.cs: a queued move of a
// Document whose record has no hash, when nothing else was edited; a file that has its first name again; the routes that
// move a file, asked for a recorded one while another file has its name in the local copy (PortableRecordedNames.cs); and
// a changed local file of a record while another record's file waits for the same name; and a waiting file that is
// deleted before a Commit stored it. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunRecordReferenceCases(string parent)
    {
        RunReferenceMoves(parent);
        RunReferenceWaitingNames(parent);
        RunReferenceArchivedWaiting(parent);
        RunReferenceWaitingGone(parent);
    }

    // As ReferenceRequest, with nothing edited but the Documents.
    private static byte[] UneditedReferenceRequest(ReferenceFixture fixture)
    {
        fixture.Move.Revision--;
        return ReferenceRequest(fixture);
    }

    // A rename, an organize and an archive wait for Commit, and the request has no other change. Taking such a request
    // for one that was committed already would undo the moves. The records have no hash since an earlier Commit; the sweep
    // has one that lost it in the request (no-hash). The Commit stops once and is sent again. The first names are then used
    // again (ReuseFirstNames).
    private static void RunReferenceMoves(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-moves", false);
        using (fixture.Storage)
        {
            PrepareReferenceCases(fixture, new[] { "rename", "organize", "archive" }, "");
            foreach (ReferenceCase item in fixture.Cases)
            {
                // The file has another time than its receipt, so the record gets no hash.
                string path = SharePath(fixture.Move, item.Zip);
                File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-7));
                item.Other = null;
                item.Own = ReferenceRecord(item.Zip, null);
                item.OwnPath = item.Zip;
            }
            PublishReferences(fixture);
            AssertReferences(fixture, "before the moves");
            foreach (ReferenceCase item in fixture.Cases)
                QueueReferenceMove(fixture, item);
            byte[] request = UneditedReferenceRequest(fixture);
            PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
            string stopped = RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.Id, request));
            AssertReferences(fixture, "moved, and stopped");
            Dictionary<string, object> result = Decode(fixture.Storage.PublishWorkspace(fixture.Id, request));
            AssertReferences(fixture, "moved, and sent again");
            Assert(
                stopped != null
                    && MoveCount(result, "retired") == fixture.Cases.Count
                    && MoveCount(result, "oldCopies") == 0
                    && Strings(result["completionErrors"]).Length == 0
                    && fixture.Cases.All(item => !File.Exists(SharePath(fixture.Move, item.Zip))),
                "The moves of a request with no other change are applied: " + Json.Serialize(result)
            );
            ReuseFirstNames(fixture, parent);
        }
    }

    // The Documents were moved, so their receipts on this computer have two names, and then a first name is in use again. The
    // record that names it stays there. First the renamed file gets its name back on the system folder at once, then
    // another file gets the first name of the organized one at Commit, and its record names that file now. These
    // Commits have no other edit. At last another operator renames a file with a recorded hash back, and this computer
    // commits an edit.
    private static void ReuseFirstNames(ReferenceFixture fixture, string parent)
    {
        ReferenceCase renamed = fixture.Cases[0],
            organized = fixture.Cases[1];
        string moved = organized.OwnPath,
            added = organized.Zip.Replace("Sample_", "Sample_New_");
        // With another time than in their receipts, the files give their records no hash.
        foreach (ReferenceCase item in fixture.Cases.Skip(1))
            File.SetLastWriteTimeUtc(
                SharePath(fixture.Move, item.OwnPath),
                new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc)
            );
        GiveFirstName(fixture, renamed, renamed.OwnPath, true);
        fixture.Storage.PublishWorkspace(fixture.Id, UneditedReferenceRequest(fixture));
        AssertReferences(fixture, "renamed back on the system folder");
        AddSharedFile(fixture.Move, added, "new " + organized.Tag);
        GiveFirstName(fixture, organized, added, false);
        fixture.Storage.PublishWorkspace(fixture.Id, UneditedReferenceRequest(fixture));
        AssertReferences(fixture, "the first name is another file's now");
        Assert(
            ZipHoldsPdf(SharePath(fixture.Move, organized.Zip), TaggedPdf("new " + organized.Tag))
                && File.Exists(SharePath(fixture.Move, moved)),
            "Both files are on the system folder."
        );
        fixture.Cases = fixture.Cases.Take(1).ToList();
        KeepOwnReference(fixture, renamed, renamed.Zip, true);
        PublishReferences(fixture);
        AssertReferences(fixture, "recorded with its hash");
        renamed.OwnPath = (string)Decode(RenameReference(fixture, renamed, "Again"))["renamed"];
        PointArtifact(renamed.Own, renamed.OwnPath);
        PublishReferences(fixture);
        AssertReferences(fixture, "renamed with its hash");
        OtherOperator(
            fixture.Move,
            parent,
            other =>
            {
                GiveFirstName(fixture, renamed, renamed.OwnPath, false);
                PublishReferences(fixture);
            }
        );
        AssertReferences(fixture, "renamed back by another operator");
        string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]);
        AssertReferences(fixture, "an edit after another operator renamed the file back");
        Assert(warnings.Length == 0, "No file was left out: " + String.Join(" | ", warnings));
    }

    // The file at path gets the first name of the case, at Commit or at once (MoveOnShare), and the record names it.
    private static void GiveFirstName(ReferenceFixture fixture, ReferenceCase item, string path, bool atOnce)
    {
        if (atOnce)
            MoveOnShare(fixture.Move, path, item.Zip);
        else
        {
            Dictionary<string, object> answer = Decode(
                fixture.Storage.NormalizeEvidenceFilename(fixture.Id, path, Path.GetFileName(item.Zip))
            );
            Assert(
                (string)answer["renamed"] == item.Zip && Equals(answer["queued"], true),
                "The file gets the first name: " + Json.Serialize(answer)
            );
        }
        PointArtifact(item.Own, item.Zip);
        item.OwnPath = item.Zip;
    }

    private static void QueueReferenceMove(ReferenceFixture fixture, ReferenceCase item)
    {
        Dictionary<string, object> answer = Decode(
            item.Kind == "rename" ? RenameReference(fixture, item)
            : item.Kind == "organize" ? fixture.Storage.OrganizeEvidence(fixture.Id, item.Zip, "DTA Training")
            : fixture.Storage.ArchiveEvidence(fixture.Id, item.Zip)
        );
        Assert(Equals(answer["queued"], true), "The move waits for Commit: " + Json.Serialize(answer));
        item.OwnPath = (string)
            answer[
                item.Kind == "rename" ? "renamed"
                : item.Kind == "organize" ? "organized"
                : "archived"
            ];
        PointArtifact(item.Own, item.OwnPath);
    }

    private static string RenameReference(ReferenceFixture fixture, ReferenceCase item, string mark = "Moved")
    {
        return fixture.Storage.NormalizeEvidenceFilename(
            fixture.Id,
            item.Zip,
            "Sample_" + item.Tag + "_" + mark + "_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip"
        );
    }

    // Another file has the name of a recorded one in the local copy. A route that is asked for the recorded file by that
    // name would move the other one, and the record would follow a file that is not its own, so the route refuses and
    // changes nothing. waiting: no record names the waiting file, which Commit leaves out. taken: another user's record
    // does, and the refusal ends with the next Commit. dropped: the file was put there by hand (DropChangedReferences), so
    // the local evidence map does not have it.
    //
    // The same Commits have two more records with such a file, while another user's file waits for that name.
    private static void RunReferenceWaitingNames(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-names", false);
        using (fixture.Storage)
        {
            PrepareReferenceCases(fixture, new[] { "waiting", "taken", "loose" }, "", "Dropped");
            MakeReferenceRecords(fixture);
            ReferenceCase waiting = fixture.Cases[0],
                taken = fixture.Cases[1];
            ReferenceCase[] changed = fixture.Cases.Skip(3).ToArray();
            ReferenceCase dropped = changed[0];
            Action<int, string[], ReferenceCase[]> left = DropChangedReferences(fixture, changed);
            Dictionary<string, object> stored = StoreReferencePdf(fixture, waiting, "waiting");
            fixture.Storage.SaveSystemState(fixture.Id, ReferenceRequest(fixture));
            Action<ReferenceCase, string> refused = (item, reason) =>
            {
                string map = Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.Id));
                string expected =
                    "InvalidDataException: " + PortableStorage.WaitingUnderRecordedName(item.Zip, reason == "commit");
                foreach (bool run in new[] { false, true })
                {
                    string[] answers =
                    {
                        RefusalMessage(() =>
                            fixture.Storage.NormalizeEvidenceFilename(
                                fixture.Id,
                                item.Zip,
                                "Sample_" + item.Tag + "_Moved_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                                run
                            )
                        ),
                        RefusalMessage(() =>
                            fixture.Storage.OrganizeEvidence(fixture.Id, item.Zip, "DTA Training", run)
                        ),
                        RefusalMessage(() =>
                            fixture.Storage.ArchiveEvidence(fixture.Id, item.Zip, null, false, null, run)
                        ),
                        RefusalMessage(() =>
                            fixture.Storage.ArchiveEvidence(fixture.Id, item.Zip, null, false, item.OwnHash, run)
                        ),
                        RefusalMessage(() =>
                            fixture.Storage.RelabelUserEvidence(
                                fixture.Id,
                                item.Zip,
                                "GOV",
                                "DoD Cyber Cert",
                                "Sample_" + item.Tag + "_Other_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip",
                                item.OwnHash,
                                run
                            )
                        ),
                    };
                    Assert(
                        answers.All(text => text == expected)
                            && Json.Serialize(MoveLedgerMap(fixture.Storage, fixture.Id)) == map
                            && (
                                item == dropped || File.Exists(LocalEvidenceFile(fixture.Storage, fixture.Id, item.Zip))
                            ),
                        "The recorded file is not taken for the one that waits ("
                            + reason
                            + "): "
                            + Json.Serialize(answers)
                    );
                }
            };
            refused(waiting, "record");
            refused(taken, "commit");
            refused(dropped, "record");
            string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]);
            left(1, warnings, changed.Concat(new[] { waiting }).ToArray());
            AssertReferences(fixture, "after the refusals");
            refused(waiting, "record");
            refused(dropped, "record");
            // The other user's file has its own name now, so the recorded one can be renamed.
            foreach (ReferenceCase item in fixture.Cases.Where(item => item.Other != null))
                item.Other = new Dictionary<string, object>(WrittenReference(fixture, "user-2", item.Tag));
            Dictionary<string, object> answer = Decode(RenameReference(fixture, taken));
            Assert(Equals(answer["queued"], true), "The recorded file is renamed at Commit: " + Json.Serialize(answer));
            taken.OwnPath = (string)answer["renamed"];
            PointArtifact(taken.Own, taken.OwnPath);
            // The waiting file is recorded, as the refusal says. It is then the record's own, and is renamed here.
            waiting.Own = stored;
            fixture.Storage.SaveSystemState(fixture.Id, ReferenceRequest(fixture));
            answer = Decode(RenameReference(fixture, waiting));
            Assert(!answer.ContainsKey("queued"), "The waiting file is renamed: " + Json.Serialize(answer));
            waiting.OwnPath = (string)answer["renamed"];
            waiting.OwnHash = HashOf(stored);
            PointArtifact(waiting.Own, waiting.OwnPath);
            warnings = Strings(PublishReferences(fixture)["completionErrors"]);
            left(2, warnings, changed);
            AssertReferences(fixture, "after the renames");
        }
    }

    // An archive that gives the hash of the file in the local copy means that file, as Sync's archive of a flattened SAAR
    // does after it compressed the PDF: it is done, and the recorded file and its record stay as they are. The first file was
    // compressed; the second one, for a Full Rescan run, is a ZIP that was put there by hand.
    private static void RunReferenceArchivedWaiting(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-archive", false);
        using (fixture.Storage)
        {
            AddReferenceCases(fixture, new[] { "waiting" });
            ReferenceCase item = fixture.Cases[0];
            fixture.Storage.SaveSystemState(fixture.Id, ReferenceRequest(fixture));
            string local = Path.Combine(
                fixture.Storage.LocalWorkspacePath(fixture.Id),
                item.Pdf.Replace('/', Path.DirectorySeparatorChar)
            );
            Directory.CreateDirectory(Path.GetDirectoryName(local));
            for (int file = 0; file < 2; file++)
            {
                byte[] pdf = TaggedPdf("archived " + file);
                if (file == 1)
                    File.WriteAllBytes(local + ".zip", TimestampedEvidenceZip(Path.GetFileName(item.Pdf), pdf, 5));
                else
                {
                    File.WriteAllBytes(local, pdf);
                    fixture.Storage.CompressEvidence(fixture.Id, item.Pdf);
                }
                string hash = Sha256(File.ReadAllBytes(local + ".zip")),
                    refusal = RefusalMessage(() =>
                        fixture.Storage.ArchiveEvidence(fixture.Id, item.Zip, null, false, null, file == 1)
                    );
                Dictionary<string, object> answer = Decode(
                    fixture.Storage.ArchiveEvidence(fixture.Id, item.Zip, null, false, hash, file == 1)
                );
                string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]);
                Assert(
                    refusal == "InvalidDataException: " + PortableStorage.WaitingUnderRecordedName(item.Zip, false)
                        && warnings.Length == 0
                        && !answer.ContainsKey("queued")
                        && ShareHoldsPdf(fixture.Move.Shared, pdf),
                    "The file in the local copy is archived: "
                        + String.Join(" | ", warnings.Concat(new[] { refusal, Json.Serialize(answer) }))
                );
                AssertReferences(fixture, "another file with the name was archived");
            }
        }
    }

    // A file that waits for the name of a recorded one is deleted in the local copy, as the warning of the Commit that left
    // it out invites to. The recorded file is another one, so its record stays. waiting, waiting-loose: no record names the
    // deleted file. unclaimed: the same, and the recorded file was changed by hand, which stopped the Commit before.
    // taken: another user's record names the deleted file, by the hash of the PDF in it, and only that record is removed.
    // The other record at the name is one that no Commit wrote yet; its file is on the system folder.
    private static void RunReferenceWaitingGone(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-gone", false);
        using (fixture.Storage)
        {
            PrepareReferenceCases(fixture, new[] { "waiting", "waiting-loose", "unclaimed", "taken" }, "");
            ReferenceCase unclaimed = fixture.Cases[2],
                taken = fixture.Cases[3];
            foreach (ReferenceCase item in fixture.Cases.Take(2))
                StoreReferencePdf(fixture, item, "waiting");
            Dictionary<string, object> own = taken.Own;
            taken.Own = null;
            string[] left = Strings(PublishReferences(fixture)["completionErrors"]);
            taken.Own = own;
            MakeReferenceRecords(fixture);
            taken.Other["sha256"] = Sha256(TaggedPdf("other " + taken.Tag));
            string recorded = SharePath(fixture.Move, unclaimed.Zip);
            byte[] bytes = File.ReadAllBytes(recorded);
            AddSharedFile(fixture.Move, unclaimed.Zip, "changed by hand");
            string refusal = RefusalMessage(() => PublishReferences(fixture));
            foreach (ReferenceCase item in fixture.Cases)
                File.Delete(LocalEvidenceFile(fixture.Storage, fixture.Id, item.Zip));
            string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]);
            File.WriteAllBytes(recorded, bytes);
            taken.OtherPath = null;
            AssertReferences(fixture, "the waiting files were deleted");
            AssertReferenceCsv(fixture, "the waiting files were deleted", "sam@example.test");
            Assert(
                left.Length == 2
                    && refusal != null
                    && warnings.Length == fixture.Cases.Count
                    && fixture.Cases.All(item =>
                        warnings.Count(warning =>
                            warning.StartsWith(Path.GetFileName(item.Zip) + ": ", StringComparison.Ordinal)
                            && warning.Contains(
                                item == taken
                                    ? "1 user-record reference(s) were isolated as Missing"
                                    : "1 user-record reference(s) to that name are to another file"
                            )
                        ) == 1
                    )
                    && !MoveLedgerMap(fixture.Storage, fixture.Id).Values.Any(entry => Equals(entry["pending"], true)),
                "Only the records of the deleted files are removed: "
                    + String.Join(" | ", left.Concat(new[] { refusal }).Concat(warnings))
            );
            // Nothing waits any more, so the next Commit has no warning.
            taken.Other = null;
            warnings = Strings(PublishReferences(fixture)["completionErrors"]);
            AssertReferences(fixture, "after the waiting files were deleted");
            Assert(warnings.Length == 0, "The next Commit has no warning: " + String.Join(" | ", warnings));
        }
    }

    // A changed file with the recorded name is in the local copy, for two of the cases while another user's file waits for
    // that name. The other user's file is stored, and the changed one is left as recorded, with its warning and audit line
    // at each Commit. waiting, taken: the record names a ZIP. loose: it names a PDF. The answer checks a Commit: its number,
    // its warnings and the cases that must have one.
    private static Action<int, string[], ReferenceCase[]> DropChangedReferences(
        ReferenceFixture fixture,
        ReferenceCase[] changed
    )
    {
        string folder = Path.Combine(
            fixture.Storage.LocalWorkspacePath(fixture.Id),
            "Organizations",
            "GOV",
            "GOV DoD Cyber Cert"
        );
        Directory.CreateDirectory(folder);
        var dropped = new Dictionary<string, byte[]>();
        foreach (ReferenceCase item in changed)
        {
            byte[] pdf = TaggedPdf("dropped " + item.Tag);
            string path = Path.Combine(folder, (string)item.Own["filename"]);
            dropped[path] = item.Kind != "loose" ? TimestampedEvidenceZip(Path.GetFileName(item.Pdf), pdf, 5) : pdf;
            File.WriteAllBytes(path, dropped[path]);
        }
        return (commit, warnings, left) =>
        {
            string[] lines = AuditActions(fixture.Move)
                .Where(action => action.StartsWith("COMMIT EVIDENCE LEFT AS RECORDED: ", StringComparison.Ordinal))
                .ToArray();
            Assert(
                warnings.Length == left.Length
                    && left.All(item =>
                        warnings.Contains(
                            PortableStorage.ChangedRecordedEvidenceWarning("GOV", (string)item.Own["filename"])
                        )
                        && lines.Count(line => line.Contains((string)item.Own["filename"] + " (GOV)")) == commit
                    )
                    && dropped.All(file =>
                        File.Exists(file.Key) && File.ReadAllBytes(file.Key).SequenceEqual(file.Value)
                    ),
                "The changed files are left as recorded at Commit "
                    + commit
                    + ": "
                    + String.Join(" | ", warnings.Concat(lines))
            );
        };
    }
}
