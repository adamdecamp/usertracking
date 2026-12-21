using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

// Unarchive from the local copy (local-first PR 8g): Unarchive changes nothing on the system folder, Commit copies the
// PDF beside the ZIP's final place when that is in an Archive folder, and lists it for review otherwise. Read-Only never
// sees the PDF before Commit. The fixture is in PortableShareMovesCommitTests.cs; all names and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunUnarchiveLocal(string parent)
    {
        RunUnarchiveCommittedZip(parent);
        RunUnarchiveWaitingArchive(parent);
        RunUnarchiveStoppedCommit(parent);
        RunUnarchiveThenRestore(parent);
        RunUnarchiveArchiveUndone(parent);
    }

    // Every file under Organizations on the system folder, with its SHA-256.
    private static Dictionary<string, string> UnarchiveShareFiles(MoveFixture fixture)
    {
        string organizations = Path.Combine(fixture.Shared, "Organizations");
        return Directory
            .GetFiles(organizations, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => path.Substring(fixture.Shared.Length + 1).Replace('\\', '/'),
                path => Sha256(File.ReadAllBytes(path)),
                StringComparer.OrdinalIgnoreCase
            );
    }

    private static string UnarchivedPdfPath(string zip)
    {
        return zip.Substring(0, zip.Length - ".zip".Length);
    }

    private static Dictionary<string, object> UnarchiveRoute(MoveFixture fixture, string zip)
    {
        var outcome =
            (Dictionary<string, object>)
                (
                    (object[])
                        Json.DeserializeObject(
                            fixture.Storage.EvidenceActionBatch(
                                fixture.SystemId,
                                Encoding.UTF8.GetBytes(
                                    Json.Serialize(
                                        new object[]
                                        {
                                            new Dictionary<string, object>
                                            {
                                                { "action", "unarchive" },
                                                { "path", zip },
                                            },
                                        }
                                    )
                                ),
                                () => true
                            )
                        )
                )[0];
        Assert(Equals(outcome["ok"], true), "The unarchive batch item succeeds: " + Json.Serialize(outcome));
        return (Dictionary<string, object>)outcome["result"];
    }

    private static int PendingUnarchives(MoveFixture fixture)
    {
        string directory = Path.Combine(
            fixture.Storage.LocalWorkspacePath(fixture.SystemId),
            "System",
            "Commit Files",
            "Unarchive"
        );
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*.pdf", SearchOption.AllDirectories).Length
            : 0;
    }

    private static bool ReadOnlyFinds(MoveFixture fixture, string relative)
    {
        string cache = Path.Combine(
            Path.GetDirectoryName(fixture.Shared),
            fixture.SystemId + "-unarchive-reader-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            "mappings.json"
        );
        using (var reader = new PortableStorage("DOMAIN\\reader", cache))
        {
            reader.MapReadOnly(fixture.SystemId, fixture.Shared);
            return Equals(Decode(reader.EvidenceExists(fixture.SystemId, relative))["exists"], true);
        }
    }

    private static string[] UnarchiveLines(MoveFixture fixture, string start)
    {
        return AuditActions(fixture).Where(action => action.StartsWith(start, StringComparison.Ordinal)).ToArray();
    }

    // A committed Document archived by an earlier Commit.
    private static Dictionary<string, object> CommitArchivedDocument(MoveFixture fixture, string tag)
    {
        Dictionary<string, object> artifact = CommitDocument(fixture, tag);
        Dictionary<string, object> archived = Decode(
            fixture.Storage.ArchiveEvidence(
                fixture.SystemId,
                (string)artifact["path"],
                "",
                false,
                (string)artifact["sha256"]
            )
        );
        PointArtifact(artifact, (string)archived["archived"]);
        Publish(fixture);
        Assert(File.Exists(SharePath(fixture, (string)artifact["path"])), "The archive is committed.");
        return artifact;
    }

    // Unarchive of a committed ZIP reads it (from the local copy or once from the system folder) and writes nothing
    // there; the picker marks it extracted; Read-Only does not see the PDF; Commit copies it beside the ZIP once.
    private static void RunUnarchiveCommittedZip(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "unarchive-committed");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Unarchived");
            string zip = (string)artifact["path"],
                pdf = UnarchivedPdfPath(zip);
            Dictionary<string, string> before = UnarchiveShareFiles(fixture);
            Dictionary<string, object> result = null;
            string[] touches = Touches(() => result = UnarchiveRoute(fixture, zip), fixture.Shared);
            Dictionary<string, object> listed = Decode(
                fixture.Storage.ListUnarchiveCandidates(
                    fixture.SystemId,
                    new[] { Path.GetDirectoryName(SharePath(fixture, zip)) },
                    true
                )
            );
            var item = (Dictionary<string, object>)((object[])listed["items"]).Single();
            Dictionary<string, object> status = Decode(
                fixture.Storage.WorkspaceStatus(
                    fixture.SystemId,
                    Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}")
                )
            );
            Assert(
                (string)result["unarchived"] == pdf
                    && Equals(result["queued"], true)
                    && touches.All(touch => ShareReadTouches.Contains(touch.Substring(0, touch.IndexOf(' '))))
                    && UnarchiveShareFiles(fixture).SequenceEqual(before)
                    && PendingUnarchives(fixture) == 1
                    && (string)item["path"] == zip
                    && Equals(item["extracted"], true)
                    && Equals(status["pendingFileCount"], 1)
                    && Equals(status["noChanges"], false)
                    && !ReadOnlyFinds(fixture, pdf),
                "Unarchive of a committed ZIP writes nothing to the system folder and Read-Only does not see the PDF: "
                    + String.Join(", ", touches)
                    + " "
                    + Json.Serialize(result)
            );
            string inner = Sha256(File.ReadAllBytes(LocalUnarchivedFile(fixture, pdf)));
            Dictionary<string, object> committed = Publish(fixture);
            Assert(
                Equals(committed["publishedUnarchivedPdfs"], 1)
                    && Sha256(File.ReadAllBytes(SharePath(fixture, pdf))) == inner
                    && ReadOnlyFinds(fixture, pdf)
                    && PendingUnarchives(fixture) == 0
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + pdf + " copied beside " + zip).Length == 1
                    && UnarchiveShareFiles(fixture).Count == before.Count + 1,
                "Commit copies the unarchived PDF beside its ZIP once, with one audit line: " + LoggedMoves(fixture)
            );
            Publish(fixture);
            Assert(
                UnarchiveShareFiles(fixture).Count == before.Count + 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1,
                "The next Commit copies nothing again."
            );
        }
    }

    // The PDF waiting in the local copy for the ZIP at relative (one folder per ZIP name).
    private static string LocalUnarchivedFile(MoveFixture fixture, string relative)
    {
        return Directory
            .GetFiles(
                Path.Combine(
                    fixture.Storage.LocalWorkspacePath(fixture.SystemId),
                    "System",
                    "Commit Files",
                    "Unarchive"
                ),
                Path.GetFileName(relative),
                SearchOption.AllDirectories
            )
            .Single();
    }

    // A ZIP archived earlier in the same session (its move waits): the picker lists it at its archive name, Unarchive
    // writes nothing to the system folder, and Commit moves the ZIP and then copies the PDF beside it.
    private static void RunUnarchiveWaitingArchive(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "unarchive-waiting");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Waiting");
            string source = (string)artifact["path"];
            Dictionary<string, object> archived = Decode(
                fixture.Storage.ArchiveEvidence(fixture.SystemId, source, "", false, (string)artifact["sha256"])
            );
            string zip = (string)archived["archived"],
                pdf = UnarchivedPdfPath(zip);
            PointArtifact(artifact, zip);
            object[] listed = (object[])
                Decode(
                    fixture.Storage.ListUnarchiveCandidates(
                        fixture.SystemId,
                        new[] { Path.Combine(fixture.Shared, "Organizations", "GOV") },
                        true
                    )
                )["items"];
            Dictionary<string, string> before = UnarchiveShareFiles(fixture);
            Dictionary<string, object> result = null;
            string[] touches = Touches(() => result = UnarchiveRoute(fixture, zip), fixture.Shared);
            Assert(
                listed
                    .Cast<Dictionary<string, object>>()
                    .Select(item => (string)item["path"])
                    .SequenceEqual(new[] { zip })
                    && (string)result["unarchived"] == pdf
                    && touches.All(touch => ShareReadTouches.Contains(touch.Substring(0, touch.IndexOf(' '))))
                    && UnarchiveShareFiles(fixture).SequenceEqual(before)
                    && !ReadOnlyFinds(fixture, pdf),
                "Unarchive of a ZIP whose archive waits lists and extracts it at its archive name, writing nothing: "
                    + Json.Serialize(listed)
                    + " "
                    + String.Join(", ", touches)
            );
            Dictionary<string, object> committed = Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, zip))
                    && !File.Exists(SharePath(fixture, source))
                    && File.Exists(SharePath(fixture, pdf))
                    && Equals(committed["publishedUnarchivedPdfs"], 1)
                    && PendingUnarchives(fixture) == 0,
                "Commit moves the ZIP to the archive and copies the PDF beside it: " + LoggedMoves(fixture)
            );
        }
    }

    // A Commit stopped after the PDF copy or after its line: the next Commit makes no second PDF and writes one line,
    // which says the PDF was already there (without guessing who put it there) or, once the copy is recorded, that it
    // was copied. A different file already at the PDF's name gives _1, and the other file is left alone.
    private static void RunUnarchiveStoppedCommit(string parent)
    {
        foreach (string stage in new[] { "unarchive-pdf-copied", "unarchive-line-kept" })
        {
            // A short folder per stage: the local copy's paths are long already.
            MoveFixture fixture = NewMoveFixture(Path.Combine(parent, stage.Substring(10, 4)), "unarchive-stopped");
            using (fixture.Storage)
            {
                Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Stopped");
                string zip = (string)artifact["path"],
                    pdf = UnarchivedPdfPath(zip);
                byte[] other = TaggedPdf("another PDF at the same name");
                File.WriteAllBytes(SharePath(fixture, pdf), other);
                UnarchiveRoute(fixture, zip);
                string inner = Sha256(File.ReadAllBytes(LocalUnarchivedFile(fixture, pdf)));
                string failure = StopAfterRecords(fixture, stage);
                Dictionary<string, object> committed = Publish(fixture);
                string published = pdf.Substring(0, pdf.Length - ".pdf".Length) + "_1.pdf",
                    // Stopped before the copy was recorded, the next Commit finds it by its SHA-256; stopped after,
                    // it writes the recorded copy's line.
                    line = stage == "unarchive-pdf-copied" ? " already beside " : " copied beside ";
                Assert(
                    failure != null
                        && failure.Contains(stage)
                        && File.ReadAllBytes(SharePath(fixture, pdf)).SequenceEqual(other)
                        && Sha256(File.ReadAllBytes(SharePath(fixture, published))) == inner
                        && !File.Exists(SharePath(fixture, pdf.Substring(0, pdf.Length - ".pdf".Length) + "_2.pdf"))
                        && PendingUnarchives(fixture) == 0
                        && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + published + line + zip).Length == 1
                        && UnarchiveLines(fixture, "COMMIT UNARCHIVE").Length == 1
                        && !UnarchiveLines(fixture, "COMMIT UNARCHIVE")[0].Contains("another computer"),
                    "A Commit stopped at "
                        + stage
                        + " is finished with one PDF and one line: "
                        + failure
                        + " "
                        + Json.Serialize(committed["completionErrors"])
                        + " "
                        + LoggedMoves(fixture)
                );
            }
        }
    }

    // Unarchive, then restore-saar of the same ZIP in the same session. A relabel keeps an archived file in its archive
    // folder (RelabelEvidenceDestinationDirectory), so Commit renames the ZIP there and copies the PDF beside the new
    // name, named after it.
    private static void RunUnarchiveThenRestore(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "unarchive-restore");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitArchivedDocument(fixture, "Restored");
            string zip = (string)artifact["path"];
            UnarchiveRoute(fixture, zip);
            Dictionary<string, object> restored = Decode(
                fixture.Storage.RelabelUserEvidence(
                    fixture.SystemId,
                    zip,
                    "GOV",
                    "DoD Cyber Cert",
                    "Sample_Restored_(GOV)_DoD_Cyber_Cert_03JAN2026.pdf.zip",
                    null
                )
            );
            string moved = (string)restored["path"];
            Assert(Equals(restored["queued"], true), "The restore is queued: " + Json.Serialize(restored));
            PointArtifact(artifact, moved);
            Dictionary<string, object> committed = Publish(fixture);
            Assert(
                File.Exists(SharePath(fixture, moved))
                    && !File.Exists(SharePath(fixture, zip))
                    && File.Exists(SharePath(fixture, UnarchivedPdfPath(moved)))
                    && !File.Exists(SharePath(fixture, UnarchivedPdfPath(zip)))
                    && Equals(committed["publishedUnarchivedPdfs"], 1)
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: " + UnarchivedPdfPath(moved)).Length == 1,
                "The PDF follows the restored ZIP to its new name in the archive: " + LoggedMoves(fixture)
            );
        }
    }

    // Unarchive of a ZIP whose archive waits, and the archive is then undone at Commit (the records still name the old
    // path, so the move is cancelled): the ZIP stays in its active folder, no PDF is copied and one review item is
    // listed; Dismiss removes the PDF from the local copy.
    private static void RunUnarchiveArchiveUndone(string parent)
    {
        MoveFixture fixture = NewMoveFixture(parent, "unarchive-undone");
        using (fixture.Storage)
        {
            Dictionary<string, object> artifact = CommitDocument(fixture, "Undone");
            string source = (string)artifact["path"],
                zip =
                    (string)
                        Decode(
                            fixture.Storage.ArchiveEvidence(
                                fixture.SystemId,
                                source,
                                "",
                                false,
                                (string)artifact["sha256"]
                            )
                        )["archived"],
                pdf = UnarchivedPdfPath(zip);
            UnarchiveRoute(fixture, zip);
            Dictionary<string, object> committed = Publish(fixture);
            Dictionary<string, object>[] reviews = (
                (object[])Decode(fixture.Storage.FileReviewRoute(fixture.SystemId, "GET", null))["items"]
            )
                .Cast<Dictionary<string, object>>()
                .ToArray();
            Assert(
                File.Exists(SharePath(fixture, source))
                    && !File.Exists(SharePath(fixture, zip))
                    && !UnarchiveShareFiles(fixture)
                        .Keys.Any(path => path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    && Equals(committed["publishedUnarchivedPdfs"], 0)
                    && PendingUnarchives(fixture) == 0
                    && reviews.Length == 1
                    && (string)reviews[0]["kind"] == "unarchive"
                    && (string)reviews[0]["intended"] == source
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE REVIEW: ").Length == 1
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE: ").Length == 0
                    && !ReadOnlyFinds(fixture, pdf),
                "A ZIP whose archive was undone gets no PDF beside it and one review item: "
                    + Json.Serialize(reviews)
                    + " "
                    + LoggedMoves(fixture)
            );
            Dictionary<string, object> dismissed = Decode(
                fixture.Storage.FileReviewRoute(
                    fixture.SystemId,
                    "POST",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "operation", "dismiss" },
                                { "key", reviews[0]["key"] },
                                { "path", reviews[0]["path"] },
                            }
                        )
                    )
                )
            );
            Publish(fixture);
            Assert(
                Equals(dismissed["dismissed"], true)
                    && (
                        (object[])Decode(fixture.Storage.FileReviewRoute(fixture.SystemId, "GET", null))["items"]
                    ).Length == 0
                    && LocalUnarchiveFiles(fixture, true).Length == 0
                    && UnarchiveLines(fixture, "COMMIT UNARCHIVE REVIEW: ").Length == 1
                    && !UnarchiveShareFiles(fixture)
                        .Keys.Any(path => path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)),
                "Dismiss removes the unarchived PDF from the local copy, and the next Commit copies nothing."
            );
        }
    }
}
