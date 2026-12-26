using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// More cases of Commit's reference step, with the fixture of PortableRecordReferencesTests.cs: a queued move of a
// Document whose record has no hash, when nothing else was edited; the routes that move a file, asked for a recorded one
// while another file waits under its name (PortableRecordedNames.cs); and a changed local file of a record while another
// record's file waits for the same name. All names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunRecordReferenceCases(string parent)
    {
        RunReferenceMoves(parent);
        RunReferenceWaitingNames(parent);
    }

    // As ReferenceRequest, with nothing edited but the Documents.
    private static byte[] UneditedReferenceRequest(ReferenceFixture fixture)
    {
        fixture.Move.Revision--;
        return ReferenceRequest(fixture);
    }

    // A rename, an organize and an archive wait for Commit, and the request has no other change. Taking such a request
    // for one that was committed already would undo the moves. The records have no hash since an earlier Commit; the sweep
    // has one that lost it in the request (no-hash). The Commit stops once and is sent again.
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
        }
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

    private static string RenameReference(ReferenceFixture fixture, ReferenceCase item)
    {
        return fixture.Storage.NormalizeEvidenceFilename(
            fixture.Id,
            item.Zip,
            "Sample_" + item.Tag + "_Moved_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip"
        );
    }

    // Another file waits under the name of a recorded one. A route that is asked for the recorded file by that name would
    // move the waiting one, and the record would follow a file that is not its own, so the route refuses and changes
    // nothing. waiting: no record names the waiting file, which Commit leaves out. taken: another user's record does, and
    // the refusal ends with the next Commit.
    //
    // The same Commits have records with a changed local file (DropChangedReferences).
    private static void RunReferenceWaitingNames(string parent)
    {
        ReferenceFixture fixture = NewReferenceFixture(parent, "rr-names", false);
        using (fixture.Storage)
        {
            PrepareReferenceCases(fixture, new[] { "waiting", "taken", "loose" }, "", "Dropped");
            MakeReferenceRecords(fixture);
            ReferenceCase waiting = fixture.Cases[0],
                taken = fixture.Cases[1];
            ReferenceCase[] changed = fixture.Cases.Skip(4).ToArray();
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
                            && File.Exists(LocalEvidenceFile(fixture.Storage, fixture.Id, item.Zip)),
                        "The recorded file is not taken for the one that waits ("
                            + reason
                            + "): "
                            + Json.Serialize(answers)
                    );
                }
            };
            refused(waiting, "record");
            refused(taken, "commit");
            string[] warnings = Strings(PublishReferences(fixture)["completionErrors"]);
            left(1, warnings, changed.Concat(new[] { waiting }).ToArray());
            AssertReferences(fixture, "after the refusals");
            refused(waiting, "record");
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

    // A changed file with the recorded name is in the local copy while another user's file waits for that name. The other
    // user's file is stored, and the changed one is left as recorded, with its warning and audit line at each Commit.
    // taken: the record names a ZIP. loose: it names a PDF. The answer checks a Commit: its number, its warnings and the
    // cases that must have one.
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
            dropped[path] = item.Kind == "taken" ? TimestampedEvidenceZip(Path.GetFileName(item.Pdf), pdf, 5) : pdf;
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
