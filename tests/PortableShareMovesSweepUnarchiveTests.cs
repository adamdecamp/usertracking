using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// Unarchive in the file move sweep (local-first PR 8g). archive-unarchive archives the file through the Archive route
// and unarchives the archived file (its archive waits); unarchive-relabel then relabels it too (a restore-saar, which
// keeps it in its archive folder under the new name). Each case also checks:
//  I5  each unarchived Document has one COMMIT UNARCHIVE or COMMIT UNARCHIVE REVIEW line (two when a second operator
//      unarchived it too on their computer), and a COMMIT UNARCHIVE line names a PDF that is there;
//  I6  a PDF on the system folder is the unarchived Document's, beside its ZIP in an Archive folder, at most once; an
//      unarchived Document with no PDF there is listed for review (or was, until the operator dismissed it); no
//      unarchived PDF still waits once a Commit has finished;
//  I2  after a stop and a reopen, the PDF of a ZIP that Commit restored under a _1 name is copied beside it;
//  I7  no unarchived PDF is on the system folder before the Commit's records are.
// All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private static readonly string[] SweepRecordedUnarchives = { "archive-unarchive", "unarchive-relabel" };

    // Each kind with a scenario that shows it: an archive name taken on the system folder only (the ZIP gets _1, and
    // the PDF is copied beside it), the same with a ZIP that Commit restores from the local copy, which is another
    // container (SweepShipped takes the cases that open the system once the records are written), and a file removed
    // from the system folder before Commit (no ZIP in the archive, so the PDF is listed for review).
    private static readonly string[][] SweepShippedUnarchives =
    {
        new[] { "taken", "archive-unarchive" },
        new[] { "container-changed-taken", "archive-unarchive" },
        new[] { "missing", "unarchive-relabel" },
    };

    private static void SweepUnarchive(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        string recorded = SweepHash(SweepArtifact(run.Page, document.Name));
        Dictionary<string, object> archived = Decode(
            fixture.Storage.ArchiveEvidence(fixture.SystemId, document.Source, "", false, recorded)
        );
        if (!Equals(archived["queued"], true))
            throw run.Broken("sweep", "the archive was not queued: " + Json.Serialize(archived));
        string target = (string)archived["archived"];
        Dictionary<string, object> unarchived = UnarchiveRoute(fixture, target);
        if (!Equals(unarchived["queued"], true))
            throw run.Broken("sweep", "the unarchive did not go to the local copy: " + Json.Serialize(unarchived));
        if (run.Case.Kind == "unarchive-relabel")
        {
            Dictionary<string, object> relabeled = Decode(
                fixture.Storage.RelabelUserEvidence(
                    fixture.SystemId,
                    target,
                    "GOV",
                    "DoD Cyber Cert",
                    "Relabeled_" + Path.GetFileName(document.Source),
                    null
                )
            );
            if (!Equals(relabeled["queued"], true))
                throw run.Broken("sweep", "the relabel was not queued: " + Json.Serialize(relabeled));
            target = (string)relabeled["path"];
        }
        document.Target = target;
        document.Unarchived = true;
    }

    // Every PDF under Organizations on the system folder but the sweep's own Documents, with its SHA-256.
    private static Dictionary<string, string> SweepSharePdfs(SweepRun run)
    {
        return Directory
            .GetFiles(Path.Combine(run.Fixture.Shared, "Organizations"), "*.pdf", SearchOption.AllDirectories)
            .Where(path => !IsSweepPdfDocument(path))
            .ToDictionary(
                path => path.Substring(run.Fixture.Shared.Length + 1).Replace('\\', '/'),
                path => Sha256(File.ReadAllBytes(path)),
                StringComparer.OrdinalIgnoreCase
            );
    }

    // I7 at the stop point.
    private static void SweepCheckUnpublishedPdfs(SweepRun run)
    {
        if (run.Published)
            return;
        string early = SweepSharePdfs(run).Keys.FirstOrDefault();
        if (early != null)
            throw run.Broken("I7", early + " is on the system folder before the Commit's records");
    }

    private static void SweepCheckUnarchived(
        SweepRun run,
        Dictionary<string, KeyValuePair<string, string>> files,
        Dictionary<string, object>[] reviews,
        string state
    )
    {
        Dictionary<string, string> pdfs = SweepSharePdfs(run);
        string[] lines = AuditActions(run.Fixture)
            .Where(action => action.StartsWith("COMMIT UNARCHIVE", StringComparison.Ordinal))
            .ToArray();
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // While another program has the ZIP open its place cannot be checked: the PDF waits, with a warning, for the next
        // Commit (UnarchiveNotDone), which finds the ZIP readable.
        bool waits =
            run.Case.Scenario.Lock == "plan"
            && run.Case.Scenario.Held
            && run.Where == "after the resume"
            && PendingUnarchives(run.Fixture) == run.Documents.Count(item => item.Unarchived);
        if (waits && lines.Length > 0)
            throw run.Broken("I5", "an unarchive line for a PDF that still waits: " + lines[0] + state);
        foreach (SweepDocument document in run.Documents.Where(item => item.Unarchived && !waits))
        {
            // The ZIPs of this Document in an Archive folder, and the PDFs beside them.
            string[] zips = files
                .Where(file =>
                    file.Value.Value == document.Pdf
                    && file.Key.IndexOf(" Archive/", StringComparison.OrdinalIgnoreCase) >= 0
                )
                .Select(file => file.Key)
                .ToArray();
            string[] beside = pdfs
                .Keys.Where(path =>
                    pdfs[path] == document.Pdf
                    && zips.Any(zip =>
                        Regex.IsMatch(
                            path,
                            "^" + Regex.Escape(zip.Substring(0, zip.Length - ".pdf.zip".Length)) + "(_[0-9]+)?\\.pdf$",
                            RegexOptions.IgnoreCase
                        )
                    )
                )
                .ToArray();
            owned.UnionWith(beside);
            string stem = Path.GetFileName(DocumentPath(document.Name)).Replace(".pdf.zip", "");
            string[] own = lines.Where(line => line.Contains(stem)).ToArray();
            bool listed =
                run.Dismissed.Any(path => path.Contains(stem))
                || reviews.Any(item => (string)item["kind"] == "unarchive" && ((string)item["path"]).Contains(stem));
            if (beside.Length > 1)
                throw run.Broken("I6", "two PDFs of " + document.Name + ": " + String.Join(", ", beside) + state);
            if (beside.Length == 0 && !listed)
                throw run.Broken("I6", "the PDF of " + document.Name + " is neither copied nor listed" + state);
            if (own.Length == 0 || own.Length > (run.Case.Other == "same" ? 2 : 1))
                throw run.Broken("I5", own.Length + " unarchive lines for " + document.Name + state);
            foreach (string line in own.Where(text => text.StartsWith("COMMIT UNARCHIVE: ", StringComparison.Ordinal)))
            {
                string published = line.Substring("COMMIT UNARCHIVE: ".Length);
                int copiedAt = published.IndexOf(" copied beside ", StringComparison.Ordinal);
                published = published.Substring(
                    0,
                    copiedAt >= 0 ? copiedAt : published.IndexOf(" already beside ", StringComparison.Ordinal)
                );
                if (!beside.Contains(published, StringComparer.OrdinalIgnoreCase))
                    throw run.Broken("I5", "the line names " + published + ", which is not there" + state);
            }
            // The ZIP is safe under its _1 name, so the PDF is copied beside it, not left for review (KeptNameOfZip).
            if (
                run.Case.Scenario.Name == "container-changed-taken"
                && run.Case.Kind == "archive-unarchive"
                && (run.Case.Style == "reopen" || run.Case.Style == "reopen-stopped")
                && !(
                    beside.Length == 1
                    && own[0].StartsWith("COMMIT UNARCHIVE: ", StringComparison.Ordinal)
                    && zips.Any(zip => zip.EndsWith("_1.pdf.zip", StringComparison.Ordinal) && own[0].Contains(zip))
                )
            )
                throw run.Broken("I2", "the PDF of " + document.Name + " is not beside its _1 ZIP: " + own[0] + state);
        }
        string extra = pdfs.Keys.FirstOrDefault(path => !owned.Contains(path));
        if (extra != null)
            throw run.Broken("I6", extra + " is left over" + state);
        if (PendingUnarchives(run.Fixture) > 0 && !waits)
            throw run.Broken("I6", "an unarchived PDF still waits after a finished Commit" + state);
    }
}
