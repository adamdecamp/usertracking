using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The file move sweep's moves of a Full Rescan run (PortableShareMovesSweepTests.cs, local-first PR 9e), made through
// the launcher's routes with the run flag, as the page calls them. The records follow each and the review is cleared
// before the Commit, as after Apply. organize-run and rename-run are moves of the scan, archive-run one of Clean Up and
// relabel-run one of a matched user. rework-run organizes the file in the scan, which holds its move, and reworks it in
// Apply (PortableShareMovesSweepReworkTests.cs). collision-run keeps the incoming file: the other one is archived and
// dropped from the records, and the kept file is recorded where it is, as its new name is not free before the Commit.
// Moves whose review is still open are the held kinds (PortableShareMovesSweepHeldTests.cs).
internal static partial class PortableStorageTests
{
    private static readonly string[] SweepRuns =
    {
        "organize-run",
        "rename-run",
        "archive-run",
        "relabel-run",
        "collision-run",
    };

    // Each once with a scenario that shows it: a name taken after it was looked up, a changed file, a file no record
    // names, another container, a second move, and a file that takes the name after the Commit stopped.
    private static readonly string[][] SweepShippedRuns =
    {
        new[] { "taken", "organize-run" },
        new[] { "released", "rename-run" },
        new[] { "changed", "archive-run" },
        new[] { "container", "relabel-run" },
        new[] { "plain", "collision-run" },
        new[] { "two", "rework-run" },
    };

    private static IEnumerable<string> SweepRunKinds(SweepScenario scenario)
    {
        return SweepRuns.Where(kind =>
            (scenario.Main != "Released" || (kind != "relabel-run" && kind != "collision-run"))
            // The dropped record has no hash to lose.
            && (kind != "collision-run" || (!scenario.NoHash && !scenario.NeverHash))
        );
    }

    private static void SweepInRun(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        string kind = run.Case.Kind,
            source = document.Source,
            name = Path.GetFileName(source),
            recorded = document.Recorded ? SweepHash(SweepArtifact(run.Page, document.Name)) : null;
        // The second operator asks for the same move outside a run, where the copy that a stopped Commit left at the new
        // name does not have the name taken.
        bool inRun = run.Where != "second operator";
        Dictionary<string, object> answer;
        if (kind == "relabel-run")
            answer = Decode(
                fixture.Storage.RelabelUserEvidence(
                    fixture.SystemId,
                    source,
                    "GOV",
                    "DoD Cyber Cert",
                    "Relabeled_" + name,
                    recorded,
                    inRun
                )
            );
        else if (kind == "organize-run")
            answer = Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, source, "DTA Training", inRun));
        else if (kind == "rename-run")
            answer = Decode(
                fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, source, "Renamed_" + name, inRun)
            );
        else
            answer = Decode(
                fixture.Storage.ArchiveEvidence(
                    fixture.SystemId,
                    source,
                    "",
                    kind == "collision-run",
                    recorded,
                    inRun,
                    kind == "collision-run"
                )
            );
        if (!Equals(answer["queued"], true))
            throw run.Broken("sweep", "the " + kind + " was not queued: " + Json.Serialize(answer));
        document.Target = (string)
            answer[
                kind == "relabel-run" ? "path"
                : kind == "organize-run" ? "organized"
                : kind == "rename-run" ? "renamed"
                : "archived"
            ];
        bool held = MoveLedgerMap(fixture.Storage, fixture.SystemId)[document.Target].ContainsKey(HeldField);
        if (held != (inRun && document.Recorded))
            throw run.Broken("sweep", "the move is " + (held ? "" : "not ") + "held");
        if (kind == "collision-run")
            SweepKeepIncoming(run, document);
        if (inRun)
            ClearSyncReview(fixture);
    }

    // The page drops the archived file and records the kept one, once, where it is.
    private static void SweepKeepIncoming(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        SweepUser(run.Page, document.Name)["artifacts"] = new object[0];
        document.Recorded = false;
        if (document != run.Main || run.Documents.Any(item => item.Name == "Fixed"))
            return;
        string incoming = SweepFolder + "Incoming_" + Path.GetFileName(document.Source);
        byte[] bytes = AddSharedFile(fixture, incoming, "sweep incoming");
        Dictionary<string, object> kept = Decode(
            fixture.Storage.NormalizeEvidenceFilename(
                fixture.SystemId,
                incoming,
                Path.GetFileName(document.Source),
                true
            )
        );
        if (!Equals(kept["collision"], true) || (string)kept["renamed"] != incoming)
            throw run.Broken("sweep", "the kept file got the name before the Commit: " + Json.Serialize(kept));
        SweepRecord(run.Page, "Fixed", incoming, Sha256(bytes));
        run.Documents.Add(
            new SweepDocument
            {
                Name = "Fixed",
                Source = incoming,
                Pdf = SweepPdfHash(bytes, incoming),
                Recorded = true,
            }
        );
    }
}
