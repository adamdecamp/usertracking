using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The file move sweep's reworks (PortableShareMovesSweepTests.cs), made through the launcher's routes as the page calls
// them (local-first PR 9b). rework-pdf reworks a PDF on the system folder; rework-chain one whose organize waits;
// rework-zip-waiting and rework-zip-relabel a ZIP whose organize or relabel waits, which is extracted into the local
// copy and goes on to its new name. The page drops the record of each, so Commit applies the move with no record.
// rework-run is rework-chain in a Full Rescan run (PortableShareMovesSweepRunTests.cs). rework-unsaved is rework-chain
// by a page that saved the organize and stopped before it saved the rework: its records have the name in between, which
// no file ever has, and Commit points them at the file. rework-fixed is rework-pdf and then the corrected PDF in the
// local copy, under the REWORK name and recorded there: a new Document; in rework-same that PDF has the bytes of the
// marked one, and in rework-same-back it is put at the old name. rework-zip-fixed is rework-zip-waiting and then the
// corrected PDF, filed and recorded in the folder the ZIP moves to; in rework-zip-back it goes to the folder the ZIP is
// in. Commit would store it under a name the ZIP has, so it gets another one. rework-unsupported is what Archive
// Preflight queues for a file that is neither a PDF nor a ZIP (PortableRetentionQueue.cs). The PDFs are Filed and Spare,
// which records name, and Loose, which none does; Memo is that other file; the ZIPs are the sweep's other Documents.
internal static partial class PortableStorageTests
{
    private static readonly string[] SweepPdfReworks =
    {
        "rework-pdf",
        "rework-chain",
        "rework-run",
        "rework-unsaved",
        "rework-fixed",
        "rework-same",
        "rework-same-back",
        "rework-unsupported",
    };
    private static readonly string[] SweepReworks =
    {
        "rework-pdf",
        "rework-chain",
        "rework-run",
        "rework-unsaved",
        "rework-fixed",
        "rework-same",
        "rework-same-back",
        "rework-unsupported",
        "rework-zip-waiting",
        "rework-zip-relabel",
        "rework-zip-fixed",
        "rework-zip-back",
    };
    private static readonly string[] SweepPdfDocuments = { "Filed", "Spare", "Loose", "Memo" };

    // Each once with a scenario that shows it: a plain move, a name taken on the system folder only, a second waiting
    // move, a changed file, and a file no record names. The page that did not save the rework also has it with the name
    // taken, by a file and by another operator's Document.
    private static readonly string[][] SweepShippedReworks =
    {
        new[] { "plain", "rework-same" },
        new[] { "taken", "rework-chain" },
        new[] { "taken", "rework-unsaved" },
        new[] { "plain", "rework-unsaved" },
        new[] { "two", "rework-zip-fixed" },
        new[] { "changed", "rework-zip-relabel" },
        new[] { "released", "rework-pdf" },
        new[] { "plain", "rework-unsupported" },
    };

    // A PDF has no container of its own, so the scenarios about one do not have the PDF kinds. The page has no record of
    // a released file to save. Only the page that did not save the rework still has a record of the file that could lose
    // its hash.
    private static IEnumerable<string> SweepReworkKinds(SweepScenario scenario)
    {
        return SweepReworks.Where(kind =>
            (scenario.Main != "Gamma" || !SweepPdfReworks.Contains(kind))
            && (scenario.Main != "Released" || kind != "rework-unsaved")
            && (!scenario.NoHash || kind == "rework-unsaved")
            && !scenario.NeverHash
        );
    }

    // The Document that moves, and the second one when there is one.
    private static string[] SweepMovers(SweepCase item)
    {
        bool held = SweepHeldKinds.Contains(item.Kind),
            restore = SweepRestores.Contains(item.Kind),
            pdf = SweepPdfReworks.Contains(item.Kind) || (held && !restore && item.Kind != "held-with-receipt");
        string main =
            item.Kind == "rework-unsupported" ? "Memo"
            : restore ? (item.Kind == "held-restore-lost" ? "Shelf" : "Shelved")
            : !pdf ? item.Scenario.Main
            : item.Scenario.Main == "Released" ? "Loose"
            : "Filed";
        return item.Scenario.Second ? new[] { main, pdf && !held ? "Spare" : "Beta" } : new[] { main };
    }

    // Not a ZIP: a PDF, or Memo.
    private static bool IsSweepPdf(string path)
    {
        return path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".docx", StringComparison.OrdinalIgnoreCase);
    }

    // Under any name it is given, such as with REWORK_ in front or _1 after it.
    private static bool IsSweepPdfDocument(string path)
    {
        return IsSweepPdf(path)
            && SweepPdfDocuments.Any(name => Path.GetFileName(path).Contains("Sample_" + name + "_"));
    }

    private static string SweepPdfPath(string name)
    {
        return SweepFolder
            + (name == "Memo" ? Path.ChangeExtension(ReworkPdfName(name), ".docx") : ReworkPdfName(name));
    }

    // The PDFs, on the system folder only; the records name two of them.
    private static void SweepAddPdfs(MoveFixture fixture, Dictionary<string, object> database)
    {
        foreach (string name in SweepPdfDocuments)
        {
            AddSharedPdf(fixture, name, SweepPdfPath(name));
            if (name != "Loose" && name != "Memo")
                SweepRecord(database, name, SweepPdfPath(name), SharedSha256(fixture, SweepPdfPath(name)));
        }
    }

    // Try Again reads a PDF that no record names once more, so one that was changed is reworked as it is by now.
    private static void SweepReadAgain(SweepRun run, string path)
    {
        SweepDocument document = run.Documents.FirstOrDefault(item =>
            SweepSame(item.Source, path) && (!item.Recorded || item.Middle != null)
        );
        if (document == null || !document.Damaged || !IsSweepPdf(path) || !File.Exists(SharePath(run.Fixture, path)))
            return;
        document.Pdf = SharedSha256(run.Fixture, path);
        document.ReadAgain = document.Recorded;
        document.Damaged = false;
    }

    private static void SweepRework(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        string kind = run.Case.Kind,
            path = document.Source;
        bool preflight = kind == "rework-unsupported";
        if (
            kind != "rework-pdf"
            && kind != "rework-fixed"
            && !preflight
            && !kind.StartsWith("rework-same", StringComparison.Ordinal)
        )
        {
            Dictionary<string, object> first =
                kind == "rework-zip-relabel"
                    ? Relabel(fixture, path, "GOV", "Relabeled_" + Path.GetFileName(path), null)
                : kind == "rework-run"
                    ? Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, path, "DTA Training", true))
                : OrganizeBatchItem(fixture, path, "DTA Training");
            if (!Equals(first["queued"], true))
                throw run.Broken("sweep", "the first move was not queued: " + Json.Serialize(first));
            path = (string)first[kind == "rework-zip-relabel" ? "path" : "organized"];
        }
        Dictionary<string, object> answer = preflight
            ? (Dictionary<string, object>)
                InvokePrivate(
                    fixture.Storage,
                    "ReworkUnacceptedFile",
                    fixture.SystemId,
                    fixture.Shared,
                    SharePath(fixture, path),
                    true,
                    (Func<string, bool>)(taken => false)
                )
            : ReworkBatch(fixture, path, kind == "rework-run");
        if (SweepPdfReworks.Contains(kind) != answer.ContainsKey("queued"))
            throw run.Broken("sweep", "the rework was not queued: " + Json.Serialize(answer));
        document.Target = SweepPdfReworks.Contains(kind) ? (string)answer[preflight ? "archived" : "reworked"] : path;
        Dictionary<string, object> entry = MoveLedgerMap(fixture.Storage, fixture.SystemId)[document.Target];
        if ((string)entry["shareMoveAction"] != "rework" || !Equals(entry["shareMoveRecordsNamedSource"], false))
            throw run.Broken(
                "sweep",
                "the waiting move is not one of a file no record names: " + Json.Serialize(entry)
            );
        if (kind == "rework-unsaved")
        {
            document.Middle = path;
            return;
        }
        // As the page does with the files it reworked.
        SweepUser(run.Page, document.Name)["artifacts"] = new object[0];
        document.Recorded = false;
        // Once, and not by the second operator, who does not have that file.
        if (
            !new[]
            {
                "rework-fixed",
                "rework-same",
                "rework-same-back",
                "rework-zip-fixed",
                "rework-zip-back",
            }.Contains(kind) || run.Documents.Any(item => item.Name == "Fixed")
        )
            return;
        byte[] correct = kind.StartsWith("rework-same", StringComparison.Ordinal)
            ? File.ReadAllBytes(SharePath(fixture, document.Source))
            : TaggedPdf("sweep corrected");
        if (kind.StartsWith("rework-zip", StringComparison.Ordinal))
        {
            SweepFixedPdf(run, (string)answer["reworked"], correct);
            return;
        }
        string place = kind == "rework-same-back" ? document.Source : document.Target;
        Directory.CreateDirectory(Path.GetDirectoryName(LocalOrganizationFile(fixture, place)));
        File.WriteAllBytes(LocalOrganizationFile(fixture, place), correct);
        SweepRecord(run.Page, "Fixed", place, Sha256(correct));
        run.Documents.Add(
            new SweepDocument
            {
                Name = "Fixed",
                Source = SweepFolder + Path.GetFileName(place) + ".zip",
                Pdf = Sha256(correct),
                Recorded = true,
            }
        );
    }

    // The corrected PDF saved over the extracted one: Sync clears its marker and organizes it.
    private static void SweepFixedPdf(SweepRun run, string extracted, byte[] correct)
    {
        MoveFixture fixture = run.Fixture;
        string kind = run.Case.Kind == "rework-zip-back" ? "DoD Cyber Cert" : "DTA Training";
        File.WriteAllBytes(LocalOrganizationFile(fixture, extracted), correct);
        Dictionary<string, object> renamed = Rename(
                fixture,
                extracted,
                Path.GetFileName(extracted).Substring("REWORK_".Length)
            ),
            organized = Organize(fixture, (string)renamed["renamed"], kind);
        if (renamed.ContainsKey("collision") || organized.ContainsKey("collision"))
            throw run.Broken("sweep", "the corrected PDF was not filed: " + Json.Serialize(organized));
        string path = (string)organized["organized"];
        SweepRecord(run.Page, "Fixed", path, Sha256(correct));
        SweepArtifact(run.Page, "Fixed")["kind"] = kind;
        run.Documents.Add(
            new SweepDocument
            {
                Name = "Fixed",
                Source = FreeZipNameOf(path, correct),
                Plain = path + ".zip",
                Pdf = Sha256(correct),
                Recorded = true,
            }
        );
    }

    // The name Commit gives the ZIP of the PDF at path while a waiting move has the plain one.
    private static string FreeZipNameOf(string path, byte[] pdf)
    {
        return path.Substring(0, path.Length - ".pdf".Length)
            + "_CONFLICT_"
            + Sha256(pdf).Substring(0, 8).ToUpperInvariant()
            + ".pdf.zip";
    }
}
