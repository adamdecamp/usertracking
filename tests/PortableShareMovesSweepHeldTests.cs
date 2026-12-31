using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The file move sweep's held moves (PortableShareMovesSweepTests.cs, local-first PR 9d): a move that a Full Rescan run
// queued, with its Sync review open and the record still at the old name. held-organize and held-rename move Filed, a
// PDF that only the system folder has; held-with-receipt organizes the scenario's own Document, which this computer
// committed. held-restore and held-restore-lost are moves back of an archived file by Archive recovery (PR 9h,
// PortableRestoreActiveQueue.cs): of one that the record names in the Archive, and of one that no record names. In a
// scenario with a second move that one is an ordinary organize, which the records follow.
//
// However the Commit stops and is finished, the held move waits, its record and its file stay at the old name and it has
// no line (SweepCheckHeld). Then the operator applies the review, and the next Commit does the move as any other. The
// styles of their own say what happens to the review between the stop and the next Commit:
// - drop-same and drop-reopen: it is cleared, so the move is cancelled, once and with one line. A Commit whose records
//   were written leaves that to the next one;
// - apply-same and apply-reopen: it is applied, so the records follow the move;
// - begin-same: it is saved only then, so the Commit that stopped was cancelling the move. It is cancelled or waits,
//   never both.
internal static partial class PortableStorageTests
{
    private static readonly string[] SweepHeldKinds =
    {
        "held-organize",
        "held-rename",
        "held-with-receipt",
        "held-restore",
        "held-restore-lost",
    };
    private static readonly string[] SweepRestores =
    {
        "held-restore",
        "held-restore-lost",
        "restore-run",
        "restore-declined",
    };
    private static readonly string[] SweepHeldStyles =
    {
        "same",
        "reopen",
        "new",
        "reopen-stopped",
        "drop-same",
        "drop-reopen",
        "apply-same",
        "apply-reopen",
        "begin-same",
    };

    // A file that was changed or is missing says nothing about a hold, which is decided before any file is looked at.
    private static readonly string[] SweepHeldScenarios =
    {
        "plain",
        "taken",
        "two",
        "new-file",
        "late-taken",
        "container",
        "never-hash",
    };

    // Each once with a scenario that shows it: a file that has the new name already, which the receipt must not take
    // for the Document, and a second move that is done; a restore with a new Document in the same Commit, and one by
    // itself.
    private static readonly string[][] SweepShippedHeld =
    {
        new[] { "taken", "held-with-receipt" },
        new[] { "two", "held-rename" },
        new[] { "new-file", "held-restore" },
        new[] { "plain", "held-restore-lost" },
    };

    private static IEnumerable<string> SweepHeldKindsOf(SweepScenario scenario)
    {
        return SweepHeldKinds.Where(kind =>
            SweepHeldScenarios.Contains(scenario.Name)
            && (kind == "held-with-receipt" || (scenario.Main == "Alpha" && !scenario.NeverHash))
        );
    }

    // A Commit added the hash that no record of the Document gave, and its records are the local copy's starting point.
    // Then the second operator moves the file, and the request from before, with no hash, is sent again. Both changed the
    // record since that starting point, so opening the system asks the operator to reconcile the two, as it does for a
    // record that lost its hash with no move waiting (SweepNeedsReconciling). An error in the backup does not stop a
    // Commit, so that Commit completed too.
    private static bool SweepHeldNeedsReconciling(
        SweepScenario scenario,
        string kind,
        string stop,
        bool kill,
        string other
    )
    {
        return SweepHeldKinds.Contains(kind)
            && scenario.NeverHash
            && other == "same"
            && (stop == "completed" || stop == "publication-local-finalize#1" || (stop == "commit-backup#1" && !kill));
    }

    // Queues the move and leaves the record where it is. The second operator, who has no such review, queues the same
    // move and records it.
    private static void SweepHeld(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        bool main = document == run.Main;
        string name = Path.GetFileName(document.Source);
        if (main && SweepRestores.Contains(run.Case.Kind))
            SweepRestore(run, document);
        else
        {
            document.Target =
                main && run.Case.Kind == "held-rename"
                    ? SweepFolder + "Renamed_" + name
                    : "Organizations/GOV/GOV DTA Training/" + name;
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                document.Source,
                document.Target,
                main && run.Case.Kind == "held-rename" ? "rename" : "organize",
                null,
                SharedSha256(fixture, document.Source),
                true
            );
        }
        if (!main || run.Where == "second operator")
            return;
        HoldMove(fixture, document.Target);
        if (!run.Case.Style.StartsWith("begin-", StringComparison.Ordinal))
            SaveSyncReview(fixture);
    }

    private static string SweepShelfPath(string name)
    {
        return RestoreArchive + Path.GetFileName(DocumentPath(name));
    }

    // Two archived files, on the system folder only; the records name one of them, where it is.
    private static void SweepAddShelves(MoveFixture fixture, Dictionary<string, object> database)
    {
        AddSharedFile(fixture, SweepShelfPath("Shelf"), "sweep Shelf");
        SweepRecord(
            database,
            "Shelved",
            SweepShelfPath("Shelved"),
            Sha256(AddSharedFile(fixture, SweepShelfPath("Shelved"), "sweep Shelved"))
        );
    }

    // Archive recovery of a Full Rescan. A second Document is organized in the same run.
    private static void SweepRestore(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        string name = Path.GetFileName(document.Source);
        if (document != run.Main)
        {
            document.Target = (string)
                Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, document.Source, "DTA Training", true))[
                    "organized"
                ];
            return;
        }
        Dictionary<string, object> answer = RecoverActive(fixture, document.Recorded ? document.Source : null, name);
        document.Target = SweepFolder + name;
        bool copied =
            run.Where == "second operator"
            && SweepIsAtTarget(run)
            && Equals(RestoreRows(answer).Single()["alreadyActive"], true);
        if (!copied && !IsQueuedRestore(answer, document.Source, document.Target))
            throw run.Broken("sweep", "the restore was not queued: " + Json.Serialize(answer));
    }

    // As Apply records an archived file that no record named.
    private static void SweepRecordRestored(SweepRun run)
    {
        SweepRecord(
            run.Page,
            run.Main.Name,
            run.Main.Target,
            SweepShareFiles(run).First(file => file.Value.Value == run.Main.Pdf).Value.Key
        );
        run.Main.Recorded = true;
    }

    private static bool SweepHeldWaits(SweepRun run)
    {
        return MoveLedgerMap(run.Fixture.Storage, run.Fixture.SystemId)
            .Any(item => SweepSame(item.Key, run.Main.Target) && item.Value.ContainsKey(HeldField));
    }

    // As the page applies the review: the record follows the move, is saved, and the saved review is cleared.
    private static void SweepApplyHeld(SweepRun run)
    {
        if (run.Case.Kind == "held-restore-lost")
            SweepRecordRestored(run);
        else
            PointArtifact(SweepArtifact(run.Page, run.Main.Name), run.Main.Target);
        run.Request = SweepRequest(run.Page);
        run.Fixture.Storage.SaveSystemState(run.Fixture.SystemId, run.Request);
        ClearSyncReview(run.Fixture);
    }

    private static void SweepHeldResume(SweepRun run)
    {
        MoveFixture fixture = run.Fixture;
        string style = run.Case.Style;
        bool dropped = style.StartsWith("drop-", StringComparison.Ordinal),
            applied = style.StartsWith("apply-", StringComparison.Ordinal),
            begun = style.StartsWith("begin-", StringComparison.Ordinal);
        if (begun)
            SaveSyncReview(fixture);
        if (dropped)
            ClearSyncReview(fixture);
        if (applied)
            SweepApplyHeld(run);
        if (run.Case.Other != null)
        {
            SweepCommitOrReopen(run);
            SweepNewRequest(run);
            SweepCommitOrReopen(run);
        }
        else if (style.Contains("reopen"))
        {
            SweepReopen(run, style == "reopen-stopped");
            SweepNewRequest(run);
            SweepCommit(run);
        }
        else
        {
            if (style == "new" && !run.Case.Kill)
            {
                fixture.Storage.Dispose();
                fixture.Storage = SweepOpen(fixture);
            }
            if (applied)
                SweepCommitOrReopen(run);
            else
                SweepCommit(run);
        }
        bool waits = SweepHeldWaits(run);
        if (applied ? waits : !waits && !dropped && !begun && run.Case.Other == null)
            throw run.Broken("sweep", "the held move " + (waits ? "still waits" : "was not left waiting"));
        if (waits)
        {
            SweepCheckHeld(run);
            if (!dropped)
                SweepApplyHeld(run);
            SweepNewRequest(run);
            SweepCommit(run);
            if (SweepHeldWaits(run))
                throw run.Broken("sweep", "the move still waits after its review ended");
        }
        ClearSyncReview(fixture);
        run.Cancelled =
            Logged(
                fixture,
                "COMMIT FILE MOVE CANCELLED: "
                    + (
                        run.Case.Kind == "held-restore-lost"
                            ? "no record names " + run.Main.Target
                            : "records still name " + run.Main.Source
                    )
            ) > 0;
        if (run.Cancelled ? waits && !dropped : dropped)
            throw run.Broken("I5", "a move that waited was cancelled, or a dropped one was not");
        if (run.Cancelled)
            run.Main.Target = null;
    }

    private static void SweepCheckHeld(SweepRun run)
    {
        MoveFixture fixture = run.Fixture;
        SweepDocument main = run.Main;
        Dictionary<string, object> artifact = SweepArtifacts(SweepReadOnly(run))
            .Where(item => item.Key == main.Name)
            .Select(item => item.Value)
            .SingleOrDefault();
        Dictionary<string, KeyValuePair<string, string>> files = SweepShareFiles(run);
        if (
            (artifact != null) != main.Recorded
            || (
                artifact != null
                && (
                    !SweepSame((string)artifact["path"], main.Source)
                    || (string)artifact["filename"] != Path.GetFileName(main.Source)
                )
            )
            || !files.ContainsKey(main.Source)
            || files[main.Source].Value != main.Pdf
        )
            throw run.Broken("I1", "the record of a held move: " + Json.Serialize(artifact));
        if (files.Count(file => file.Value.Value == main.Pdf) != 1)
            throw run.Broken("I6", "a held move left a copy: " + String.Join(", ", files.Keys));
        if (
            AuditActions(fixture)
                .Any(action =>
                    action.StartsWith("COMMIT FILE MOVE ", StringComparison.Ordinal)
                    && (action.Contains(main.Source) || action.Contains(main.Target))
                )
        )
            throw run.Broken("I5", "a held move has a line: " + LoggedMoves(fixture));
        if (LedgerCount(MoveLedgerMap(fixture.Storage, fixture.SystemId)) != 1)
            throw run.Broken("I6", "another move waits beside the held one");
        foreach (KeyValuePair<string, string> file in run.Foreign)
            if (!files.ContainsKey(file.Key) || files[file.Key].Key != file.Value)
                throw run.Broken("I3", "the other file at " + file.Key + " was changed");
    }
}
