using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The file move sweep's reworks (PortableShareMovesSweepTests.cs), made through the launcher's routes as the page calls
// them (local-first PR 9b). rework-pdf reworks a PDF on the system folder; rework-chain one whose organize waits;
// rework-zip-waiting and rework-zip-relabel a ZIP whose organize or relabel waits, which is extracted into the local
// copy and goes on to its new name. The page drops the record of each, so Commit applies the move with no record.
// rework-unsaved is rework-chain by a page that saved the organize and stopped before it saved the rework: its records
// have the name in between, which no file ever has, and Commit points them at the file. rework-fixed is rework-pdf and
// then the corrected PDF in the local copy, under the REWORK name and recorded there: a new Document. The PDFs are Filed
// and Spare, which records name, and Loose, which none does; the ZIPs are the sweep's other Documents.
internal static partial class PortableStorageTests
{
    private static readonly string[] SweepPdfReworks =
    {
        "rework-pdf",
        "rework-chain",
        "rework-unsaved",
        "rework-fixed",
    };
    private static readonly string[] SweepReworks =
    {
        "rework-pdf",
        "rework-chain",
        "rework-unsaved",
        "rework-fixed",
        "rework-zip-waiting",
        "rework-zip-relabel",
    };
    private static readonly string[] SweepPdfDocuments = { "Filed", "Spare", "Loose" };

    // Each once with a scenario that shows it: a plain move, a name taken on the system folder only, a second waiting
    // move, a changed file, and a file no record names. The page that did not save the rework also has it with the name
    // taken, by a file and by another operator's Document.
    private static readonly string[][] SweepShippedReworks =
    {
        new[] { "plain", "rework-fixed" },
        new[] { "taken", "rework-chain" },
        new[] { "taken", "rework-unsaved" },
        new[] { "plain", "rework-unsaved" },
        new[] { "two", "rework-zip-waiting" },
        new[] { "changed", "rework-zip-relabel" },
        new[] { "released", "rework-pdf" },
    };

    // A PDF has no container of its own, so the scenarios about one do not have the PDF kinds. The page has no record of
    // a released file to save.
    private static IEnumerable<string> SweepReworkKinds(SweepScenario scenario)
    {
        return SweepReworks.Where(kind =>
            (scenario.Main != "Gamma" || !SweepPdfReworks.Contains(kind))
            && (scenario.Main != "Released" || kind != "rework-unsaved")
        );
    }

    // The Document that moves, and the second one when there is one.
    private static string[] SweepMovers(SweepCase item)
    {
        bool pdf = SweepPdfReworks.Contains(item.Kind);
        string main =
            !pdf ? item.Scenario.Main
            : item.Scenario.Main == "Released" ? "Loose"
            : "Filed";
        return item.Scenario.Second ? new[] { main, pdf ? "Spare" : "Beta" } : new[] { main };
    }

    private static bool IsSweepPdf(string path)
    {
        return path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
    }

    // Under any name it is given, such as with REWORK_ in front or _1 after it.
    private static bool IsSweepPdfDocument(string path)
    {
        return IsSweepPdf(path)
            && SweepPdfDocuments.Any(name => Path.GetFileName(path).Contains("Sample_" + name + "_"));
    }

    private static string SweepPdfPath(string name)
    {
        return SweepFolder + ReworkPdfName(name);
    }

    // The PDFs, on the system folder only; the records name two of them.
    private static void SweepAddPdfs(MoveFixture fixture, Dictionary<string, object> database)
    {
        foreach (string name in SweepPdfDocuments)
        {
            AddSharedPdf(fixture, name);
            if (name != "Loose")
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
        if (kind != "rework-pdf" && kind != "rework-fixed")
        {
            Dictionary<string, object> first =
                kind == "rework-zip-relabel"
                    ? Relabel(fixture, path, "GOV", "Relabeled_" + Path.GetFileName(path), null)
                    : OrganizeBatchItem(fixture, path, "DTA Training");
            if (!Equals(first["queued"], true))
                throw run.Broken("sweep", "the first move was not queued: " + Json.Serialize(first));
            path = (string)first[kind == "rework-zip-relabel" ? "path" : "organized"];
        }
        Dictionary<string, object> answer = ReworkBatch(fixture, path, false);
        if (SweepPdfReworks.Contains(kind) != answer.ContainsKey("queued"))
            throw run.Broken("sweep", "the rework was not queued: " + Json.Serialize(answer));
        document.Target = SweepPdfReworks.Contains(kind) ? (string)answer["reworked"] : path;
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
        if (kind != "rework-fixed" || run.Documents.Any(item => item.Name == "Fixed"))
            return;
        byte[] correct = TaggedPdf("sweep corrected");
        File.WriteAllBytes(LocalOrganizationFile(fixture, document.Target), correct);
        SweepRecord(run.Page, "Fixed", document.Target, Sha256(correct));
        run.Documents.Add(
            new SweepDocument
            {
                Name = "Fixed",
                Source = SweepFolder + Path.GetFileName(document.Target) + ".zip",
                Pdf = Sha256(correct),
                Recorded = true,
            }
        );
    }
}
