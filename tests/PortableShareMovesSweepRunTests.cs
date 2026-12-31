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
// drop-run organizes the file in the scan and then archives it as Clean Up does an older file, dropped from the records.
// archive-retention is the archive that Archive Preflight queues (PortableRetentionQueue.cs), of a file the page then
// drops from the records or that none names.
// update-organize-run and update-rename-run move a file that somebody changed on the system folder before the scan: the
// move is queued with the recorded hash, and Apply records the hash the file has now at the new name.
// restore-run is a move back of an archived file by Archive recovery (PortableRestoreActiveQueue.cs). In restore-declined
// the scan also renames that file, and Apply records it without the new name (PortableRestoreActiveNames.cs).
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
        "drop-run",
        "archive-retention",
        "update-organize-run",
        "update-rename-run",
        "restore-run",
        "restore-declined",
    };

    // Each once with a scenario that shows it: a name taken after it was looked up, a changed file, another container,
    // and a second move; a file changed before the scan with a plain move and with its new name taken; an archived file
    // whose place is taken. rename-run, which takes the way of organize-run, is swept in full runs only.
    private static readonly string[][] SweepShippedRuns =
    {
        new[] { "taken", "organize-run" },
        new[] { "changed", "archive-run" },
        new[] { "container", "relabel-run" },
        new[] { "plain", "collision-run" },
        new[] { "two", "rework-run" },
        new[] { "plain", "drop-run" },
        new[] { "taken", "archive-retention" },
        new[] { "released", "archive-retention" },
        new[] { "plain", "update-organize-run" },
        new[] { "taken", "update-rename-run" },
        new[] { "taken", "restore-run" },
        new[] { "plain", "restore-declined" },
    };

    private static IEnumerable<string> SweepRunKinds(SweepScenario scenario)
    {
        return SweepRuns.Where(kind =>
            (
                scenario.Main != "Released"
                || kind == "archive-retention"
                || (kind != "relabel-run" && !IsSweepDrop(kind) && !IsSweepUpdate(kind))
            )
            // The dropped record has no hash to lose, and Apply gives the changed file's record one.
            && ((!IsSweepDrop(kind) && !IsSweepUpdate(kind)) || (!scenario.NoHash && !scenario.NeverHash))
            // The archived file has no receipt here to give a hash back, and the local copy has no other container of
            // it.
            // Archive recovery gives no name that is too long, and the entry has the declined name here.
            && (kind != "restore-declined" || !scenario.TooLong)
            && (!SweepRestores.Contains(kind) || (scenario.Main == "Alpha" && !scenario.NoHash && !scenario.NeverHash))
        );
    }

    // The page drops the archived file from the records.
    private static bool IsSweepDrop(string kind)
    {
        return kind == "collision-run" || kind == "drop-run" || kind == "archive-retention";
    }

    private static bool IsSweepUpdate(string kind)
    {
        return kind.StartsWith("update-", StringComparison.Ordinal);
    }

    // The Commit that stopped left the move for review and wrote the changed file's record, with its new hash, at the old
    // name. Try Again then gives the same record another name before the local copy's starting point has that Commit's
    // records, so opening the system asks the operator to reconcile the two, as after any other edit of a record that a
    // stopped Commit wrote (SweepNeedsReconciling). An error in the backup does not stop a Commit.
    private static bool SweepUpdateNeedsReconciling(string kind, List<string> stops, string stop, bool kill)
    {
        int written = stops.IndexOf("manifest-write-before-checksum#1"),
            finished = stops.IndexOf("publication-local-finalize#1"),
            index = stops.IndexOf(stop);
        return IsSweepUpdate(kind)
            && written >= 0
            && index >= written
            && index < finished
            && (kill || stop != "commit-backup#1");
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
        bool inRun = run.Where != "second operator",
            preflight = kind == "archive-retention",
            named = SweepArtifacts(run.Page).Any(item => SweepSame((string)item.Value["path"], source));
        Dictionary<string, object> answer;
        // Once, before the scan: the second operator finds the file changed already.
        if (IsSweepUpdate(kind) && inRun)
        {
            document.Updated = TimestampedEvidenceZip("Updated.pdf", TaggedPdf("updated " + document.Name), 9);
            File.WriteAllBytes(SharePath(fixture, source), document.Updated);
            document.Pdf = SweepPdfHash(document.Updated, source);
        }
        if (SweepRestores.Contains(kind))
        {
            SweepRestore(run, document);
            if (!inRun)
                return;
            if (kind == "restore-declined" && document == run.Main)
                Decode(
                    fixture.Storage.NormalizeEvidenceFilename(
                        fixture.SystemId,
                        document.Target,
                        "Renamed_" + name,
                        true
                    )
                );
            ClearSyncReview(fixture);
            return;
        }
        if (preflight)
            answer =
                (Dictionary<string, object>)
                    InvokePrivate(
                        fixture.Storage,
                        "ArchiveRetentionFile",
                        fixture.SystemId,
                        fixture.Shared,
                        SharePath(fixture, source),
                        true,
                        "Permanent SAAR",
                        "Permanent SAAR",
                        true,
                        (Func<string, bool>)(taken => false)
                    );
        else if (kind == "relabel-run")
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
        else if (kind == "organize-run" || kind == "update-organize-run")
            answer = Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, source, "DTA Training", inRun));
        else if (kind == "rename-run" || kind == "update-rename-run")
            answer = Decode(
                fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, source, "Renamed_" + name, inRun)
            );
        else
            answer = Decode(
                fixture.Storage.ArchiveEvidence(
                    fixture.SystemId,
                    kind != "drop-run"
                        ? source
                        : (string)
                            Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, source, "DTA Training", inRun))[
                                "organized"
                            ],
                    "",
                    kind == "collision-run",
                    recorded,
                    inRun,
                    IsSweepDrop(kind)
                )
            );
        if (!Equals(answer["queued"], true))
            throw run.Broken("sweep", "the " + kind + " was not queued: " + Json.Serialize(answer));
        document.Target = (string)
            answer[
                kind == "relabel-run" ? "path"
                : answer.ContainsKey("organized") ? "organized"
                : answer.ContainsKey("renamed") ? "renamed"
                : "archived"
            ];
        bool held = MoveLedgerMap(fixture.Storage, fixture.SystemId)[document.Target].ContainsKey(HeldField);
        if (held != (preflight ? named : inRun && document.Recorded))
            throw run.Broken("sweep", "the move is " + (held ? "" : "not ") + "held");
        if (kind == "collision-run")
            SweepKeepIncoming(run, document);
        if (kind == "drop-run" || preflight)
        {
            SweepUser(run.Page, document.Name)["artifacts"] = new object[0];
            document.Recorded = false;
        }
        if (IsSweepUpdate(kind))
            SweepArtifact(run.Page, document.Name)["sha256"] = SharedSha256(fixture, source);
        if (inRun || preflight)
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
