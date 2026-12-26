using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// A new local file whose ZIP would get a name that a waiting move has (PortableShareMovesZipNames.cs), such as the
// corrected copy of a ZIP that was marked REWORK. The sweep stops such a Commit everywhere (rework-zip-fixed and
// rework-zip-back in PortableShareMovesSweepReworkTests.cs); here are the other ways a file gets such a name. The fixture
// is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    // Filed: the PDF is filed where the ZIP goes, and Sync compresses it, asked twice. Label: the ZIP was relabeled. Back:
    // the PDF is filed where the ZIP is. Taken: another file has the free name on the system folder. Twin: the PDF
    // has the bytes of the one in the ZIP. Zip: a corrected ZIP is recorded at the ZIP's new name. Root: the PDF is
    // recorded at the top of the organization folder. Arch and Pack: a new PDF and a new ZIP are archived on the day the
    // archive of a ZIP of that name waits. Long: a new PDF is filed and recorded where a ZIP of that name goes. Own: the
    // local copy has a second copy of a ZIP whose organize waits, and the record stays with the ZIP. A Commit that stopped
    // with the records written and the moves done is sent again and gives each file the same name. So does the request when
    // it is sent once more after that Commit finished, still with the names from before it (FollowStoredFiles).
    private static void RunShareMoveReworkZipNames(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "smr-zn");
        using (fixture.Storage)
        {
            // With this name the ZIP has a path of 236 characters on the system folder, and the free name is shortened.
            string longTag =
                "Long"
                + new string('x', 236 - SharePath(fixture, OrganizeTraining + ReworkPdfName("Long") + ".zip").Length);
            string[] tags =
            {
                "Filed",
                "Label",
                "Back",
                "Taken",
                "Twin",
                "Zip",
                "Root",
                "Arch",
                "Pack",
                "Own",
                longTag,
            };
            Func<string, string> sourceOf = tag => OrganizeCyber + ReworkPdfName(tag) + ".zip";
            Func<string, byte[]> correct = tag => TaggedPdf((tag == "Twin" ? "old " : "correct ") + tag);
            var old = tags.ToDictionary(tag => tag, tag => AddSharedFile(fixture, sourceOf(tag), "old " + tag));
            foreach (string tag in tags)
                RecordFile(fixture, sourceOf(tag), Sha256(old[tag]));
            Publish(fixture);
            fixture.Artifacts.Clear();
            var targets = new Dictionary<string, string>();
            var paths = new Dictionary<string, string>();
            foreach (string tag in tags)
            {
                Dictionary<string, object> answer =
                    tag == "Label"
                        ? Relabel(fixture, sourceOf(tag), "GOV", "Relabeled_" + ReworkPdfName(tag) + ".zip", null)
                    : tag == "Arch" || tag == "Pack"
                        ? Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, sourceOf(tag)))
                    : Organize(fixture, sourceOf(tag), "DTA Training");
                Assert(Equals(answer["queued"], true), tag + " waits: " + Json.Serialize(answer));
                targets[tag] = (string)
                    answer[
                        tag == "Label" ? "path"
                        : answer.ContainsKey("archived") ? "archived"
                        : "organized"
                    ];
                string root = ReworkRoot + ReworkPdfName(tag),
                    local = LocalOrganizationFile(fixture, root);
                if (tag == "Arch" || tag == "Pack" || tag == "Own" || tag == longTag)
                {
                    RecordFile(fixture, targets[tag], Sha256(old[tag]))["kind"] =
                        tag == "Own" || tag == longTag ? "DTA Training" : "DoD Cyber Cert";
                    if (tag == "Own")
                        File.WriteAllBytes(local + ".zip", old[tag]);
                    else if (tag != "Pack")
                        File.WriteAllBytes(local, correct(tag));
                    else
                        File.WriteAllBytes(local + ".zip", TimestampedEvidenceZip(ReworkPdfName(tag), correct(tag), 2));
                    if (tag == longTag)
                    {
                        paths[tag] = (string)Organize(fixture, root, "DTA Training")["organized"];
                        RecordFile(fixture, paths[tag], Sha256(correct(tag)))["kind"] = "DTA Training";
                    }
                    else if (tag != "Own")
                        paths[tag] = (string)
                            Decode(
                                fixture.Storage.ArchiveEvidence(fixture.SystemId, tag == "Arch" ? root : root + ".zip")
                            )["archived"];
                    continue;
                }
                string extracted = (string)ReworkBatch(fixture, targets[tag], false)["reworked"];
                if (tag == "Zip")
                {
                    byte[] zip = TimestampedEvidenceZip(ReworkPdfName(tag), correct(tag), 2);
                    File.Delete(LocalOrganizationFile(fixture, extracted));
                    Directory.CreateDirectory(Path.GetDirectoryName(LocalOrganizationFile(fixture, targets[tag])));
                    File.WriteAllBytes(LocalOrganizationFile(fixture, targets[tag]), zip);
                    RecordFile(fixture, targets[tag], Sha256(zip))["kind"] = "DTA Training";
                    paths[tag] = targets[tag];
                    continue;
                }
                bool training = tag != "Label" && tag != "Back" && tag != "Taken";
                File.WriteAllBytes(LocalOrganizationFile(fixture, extracted), correct(tag));
                paths[tag] = (string)
                    Rename(fixture, extracted, Path.GetFileName(extracted).Substring("REWORK_".Length))["renamed"];
                if (tag != "Root")
                    paths[tag] = (string)
                        Organize(fixture, paths[tag], training ? "DTA Training" : "DoD Cyber Cert")["organized"];
                if (tag == "Filed")
                {
                    string[] zipped = new[] { 1, 2 }
                        .Select(time =>
                            (string)Decode(fixture.Storage.CompressEvidence(fixture.SystemId, paths[tag]))["compressed"]
                        )
                        .ToArray();
                    Assert(
                        zipped.All(name => name == FreeZipNameOf(paths[tag], correct(tag))),
                        "The ZIP of a PDF that Sync compresses gets a free name: " + String.Join(", ", zipped)
                    );
                    paths[tag] = zipped[0];
                }
                string recordedHash =
                    tag == "Filed"
                        ? Sha256(File.ReadAllBytes(LocalEvidenceFile(fixture.Storage, fixture.SystemId, paths[tag])))
                        : Sha256(correct(tag));
                RecordFile(fixture, paths[tag], recordedHash)["kind"] = training ? "DTA Training" : "DoD Cyber Cert";
            }
            string taken = FreeZipNameOf(paths["Taken"], correct("Taken"));
            byte[] other = AddSharedFile(fixture, taken, "another file");
            string stopped = PublishStoppedAt(fixture, "publication-local-finalize");
            fixture.Revision--;
            string[] missing = ReadOnlyPaths(fixture).Where(path => !File.Exists(SharePath(fixture, path))).ToArray();
            Assert(
                stopped != null && stopped.Contains("Synthetic stop") && missing.Length == 0,
                "The Commit stops, and Read-Only finds each file: " + stopped + " " + String.Join(", ", missing)
            );
            Publish(fixture);
            fixture.Revision--;
            Publish(fixture);
            string[] recorded = ReadOnlyPaths(fixture);
            Func<string, string> free = path =>
                FreeZipNameOf(path, correct(tags.First(tag => path.Contains("Sample_" + tag + "_"))));
            var expected = new Dictionary<string, string>
            {
                { "Filed", paths["Filed"] },
                { "Label", free(paths["Label"]) },
                { "Back", free(paths["Back"]) },
                {
                    "Taken",
                    taken.Replace(".pdf.zip", Sha256(correct("Taken")).Substring(8, 8).ToUpperInvariant() + ".pdf.zip")
                },
                { "Twin", free(paths["Twin"]) },
                { "Zip", free(targets["Zip"].Replace(".zip", "")) },
                { "Root", free(targets["Root"].Replace(".zip", "")) },
            };
            string archived = free(targets["Arch"].Replace(".zip", "")),
                packed = free(targets["Pack"].Replace(".zip", ""));
            string fitted = recorded.Single(path =>
                path.StartsWith(OrganizeTraining + "Sample_Long", StringComparison.Ordinal) && path != targets[longTag]
            );
            Assert(
                fitted.EndsWith(
                    "_CONFLICT_" + Sha256(correct(longTag)).Substring(0, 8).ToUpperInvariant() + ".pdf.zip",
                    StringComparison.Ordinal
                )
                    && SharePath(fixture, fitted).Length <= 240,
                "A free name fits: " + fitted
            );
            expected[longTag] = fitted;
            Assert(
                recorded
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .SequenceEqual(
                        expected
                            .Values.Concat(new[] { targets["Arch"], targets["Pack"], targets["Own"], targets[longTag] })
                            .OrderBy(path => path, StringComparer.Ordinal)
                    )
                    && recorded.All(path => HoldsRecordedFile(fixture, path))
                    && expected.All(item => ZipHoldsPdf(SharePath(fixture, item.Value), correct(item.Key)))
                    && ZipHoldsPdf(SharePath(fixture, archived), correct("Arch"))
                    && ZipHoldsPdf(SharePath(fixture, packed), correct("Pack"))
                    && SharedSha256(fixture, taken) == Sha256(other),
                "Each record follows its file to a free name: "
                    + String.Join(", ", recorded)
                    + " | "
                    + ShareSnapshot(fixture)
            );
            Assert(
                tags.All(tag =>
                    SharedSha256(fixture, targets[tag]) == Sha256(old[tag])
                    && !File.Exists(SharePath(fixture, sourceOf(tag)))
                )
                    && Directory
                        .GetFiles(SharePath(fixture, "Organizations"), "*.zip", SearchOption.AllDirectories)
                        .Length
                        == tags.Length + expected.Count + 3
                    && LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) == 0,
                "Each moved ZIP is at its new name, once: " + ShareSnapshot(fixture)
            );
        }
    }

    // The record of the file at path gives its own hash or that of its PDF.
    private static bool HoldsRecordedFile(MoveFixture fixture, string path)
    {
        string recorded = RecordedHash(fixture, path);
        byte[] bytes = File.ReadAllBytes(SharePath(fixture, path));
        return recorded == Sha256(bytes) || recorded == SweepPdfHash(bytes, path);
    }
}
