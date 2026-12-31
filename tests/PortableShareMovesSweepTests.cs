using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// A sweep over Commit's file moves: each scenario and kind of move is stopped at every stop point a Commit passes
// (FailAfter in the launcher, plus the two sides of the audit append), then finished in every way an operator can, and
// the same rules are checked each time (PortableShareMovesSweepRules.cs). The stop points are the ones the Commit
// itself reports, so a new one is swept without a change here; the sweep also fails when the launcher sources have one
// that no case reached and that SweepElsewhere does not list.
//
// "throw" stops with an exception in a launcher that keeps running. "kill" keeps the files exactly as they were at the
// stop point and goes on from them in a new launcher, as after a power loss.
//
// Test-PortableStorage.ps1 runs a fixed part of the cases that still covers every stop point (SweepShipped).
// All the cases are more than 300,000 and take days, so a larger check before a merge runs one part of a hundred
// (=full:7/100, about 3,100 cases) and says which.
// With RAPTOR_MOVE_SWEEP set, only the sweep runs: =shipped runs that part, =full:1/8 the first of eight equal parts of
// all the cases (=full:1/8:restore-saar the same of one kind of move only), and =case:plain/archive/move-copy the cases
// whose name starts with that text (archive-user, archive-panel, archive-file and archive-deleted are archives;
// relabel-user, restore-saar, relabel-matched, relabel-collision and archive-relabel are relabels; organize-sync,
// organize-normalize and organize-relabel are organizes; rename-sync, relabel-rename and rename-archive are renames;
// archive-unarchive and unarchive-relabel unarchive the archived file (PortableShareMovesSweepUnarchiveTests.cs);
// rework-pdf, rework-chain, rework-unsaved, rework-fixed, rework-same, rework-same-back, rework-unsupported,
// rework-zip-waiting, rework-zip-relabel, rework-zip-fixed and rework-zip-back are reworks
// (PortableShareMovesSweepReworkTests.cs); all made through the launcher's routes. held-organize, held-rename and
// held-with-receipt are moves of a Full Rescan run whose review is open (PortableShareMovesSweepHeldTests.cs), and
// organize-run, rename-run, archive-run, relabel-run, rework-run, collision-run, drop-run, archive-retention,
// update-organize-run and update-rename-run are moves of such a run after Apply (PortableShareMovesSweepRunTests.cs);
// held-restore, held-restore-lost, restore-run and restore-declined are the same of Archive recovery). All names and files are synthetic.
internal static partial class PortableStorageTests
{
    private const string SweepStop = "Sweep stop";

    // Stop points outside PublishWorkspace. One that a swept Commit reaches must not be listed here.
    private static readonly string[] SweepElsewhere =
    {
        // Only a background job has late copies (PortableCommitLateTests.cs).
        "after-records-backup",
        "after-records-heads",
        "after-records-noted",
        "archive-move",
        "organize-move",
        "relabel-user-evidence-move",
        "rename-move",
        "restore-before-write",
        "rework-move",
        "rework-retention-move",
        "scan-file-pending",
        "scan-start",
        "settle-lines-kept",
    };
    private static readonly string[] SweepKinds = { "archive", "relabel", "organize", "rename" };

    // An archive is also made through the launcher's own entry points, as the page calls them (local-first PR 8c):
    // archive-user sends the user's files in an evidence batch with their recorded hashes; a user-panel archive uses the
    // Archive route with the recorded hash; archive-file uses it with the hash the release kept, for a file no record
    // names any more; archive-deleted-user uses it with no hash. "archive" queues the move directly.
    private static readonly string[] SweepRecordedArchives =
    {
        "archive",
        "archive-user",
        "archive-panel",
        "archive-deleted",
    };
    private static readonly string[] SweepReleasedArchives = { "archive", "archive-file", "archive-deleted" };

    // A relabel is also made through the relabel route, as the page calls it (local-first PR 8d): relabel-user with the
    // recorded hash; restore-saar with no hash; relabel-matched (a daily-Sync matched user) with the recorded hash into
    // another organization; relabel-collision first asks for a name another record holds, which the route refuses
    // locally, then for the free name; archive-relabel archives the file through the Archive route and then relabels the
    // archived file (a restore-saar), which chains onto the waiting archive. "relabel" queues the move directly. A
    // released file (no record) is only ever relabeled directly.
    private static readonly string[] SweepRecordedRelabels =
    {
        "relabel",
        "relabel-user",
        "restore-saar",
        "relabel-matched",
        "relabel-collision",
        "archive-relabel",
    };

    // An organize or rename is also made through the organize and normalize routes, as the page calls them
    // (local-first PR 8e): organize-sync and rename-sync send the batches a Sync sends; organize-normalize organizes
    // the file and then normalizes its name, which chains into one move P to R; organize-relabel relabels the file
    // whose organize waits; relabel-rename renames the file whose relabel waits; rename-archive archives the file
    // whose rename waits. Each is queued with no hash in the request: the launcher finds the recorded one. "organize"
    // and "rename" queue the move directly. A released file (no record) is organized and renamed too (PR 9a), with the
    // hash the launcher reads from the file; a relabel of it stays with "relabel".
    private static readonly string[] SweepRecordedOrganizes =
    {
        "organize",
        "organize-sync",
        "organize-normalize",
        "organize-relabel",
    };
    private static readonly string[] SweepRecordedRenames =
    {
        "rename",
        "rename-sync",
        "relabel-rename",
        "rename-archive",
    };
    private static readonly string[] SweepReleasedOrganizes = { "organize", "organize-sync", "organize-normalize" };
    private static readonly string[] SweepReleasedRenames = { "rename", "rename-sync", "rename-archive" };

    // reopen-stopped: the reopen itself stops once. The last two apply only where a move can be left for review.
    private static readonly string[] SweepStyles = { "same", "reopen", "new", "reopen-stopped", "dismiss", "retry" };

    // As reopen, while another program has the file at the new name open, for the kinds whose move the records may not
    // show done: a file that the page dropped from them, and one that Archive recovery brings back.
    private const string SweepReopenLocked = "reopen-locked";

    // What the operator does with the released file's waiting organize or rename after the stop, instead of the next
    // Commit: gives it another name or folder, or puts it back. No record names the file, so only the stopped Commit's
    // journal knows whether the move is done (PortableShareMovesSettle.cs). With reopen- the system is opened first, with
    // edited- after a record was edited, which only the local copy has then.
    private static readonly string[] SweepAgainStyles =
    {
        "reopen-rename",
        "reopen-organize",
        "reopen-cancel",
        "edited-rename",
        "edited-organize",
        "edited-cancel",
        "again-rename",
        "again-organize",
        "again-cancel",
    };

    // Where the Commit sent again after the stop stops as well, before SweepAgainStyles: with its first journal, and with
    // the one it writes just before the records.
    private static readonly string[] SweepSecondStops = { "moves-staging", "publication-prepared" };

    // After the stop the released file gets a record at its old name, as from a page that still has that name, instead
    // of another move. recorded-same sends the record with the next Commit; recorded-reopen saves it and opens the
    // system first; recorded-resend sends it, opens the system and sends the same request again, as a background job
    // does. The record cancels a move that was not done, and the file stays. A move that was done is never turned
    // back: the record follows the file (PortableShareMovesNames.cs). found- is the same with a record that gives no
    // hash, as the page makes for a file that Sync found. put- is found- while the old file is still at its old name.
    // Once the stopped Commit has removed it, another file is put at the old name instead and recorded there for
    // another user with no hash: that file is not the old copy, so its record stays with it, the file is not
    // touched, and nothing lists it or says it was left in place (PortableShareMovesSettle.cs). put-opened opens the
    // system first, then puts and records the file, sends the record with a Commit that may stop too, and sends the
    // same request again.
    private static readonly string[] SweepRecordedStyles =
    {
        "recorded-same",
        "recorded-reopen",
        "recorded-resend",
        "found-same",
        "found-reopen",
        "found-resend",
        "put-same",
        "put-reopen",
        "put-resend",
        "put-opened",
    };

    // Where the Commit that has the new record stops (the -resend styles, before the system is opened, and put-opened):
    // as SweepSecondStops, after it wrote the records, and after it dropped the names it kept, with the local
    // evidence map still as it was.
    private static readonly string[] SweepRecordedStops =
    {
        "moves-staging",
        "publication-prepared",
        "publication-manifest-committed",
        "move-names-kept",
    };

    private sealed class SweepScenario
    {
        public string Name;

        // The Document that moves: Alpha, Gamma (its local ZIP is another container than the published one) or Released
        // (no record names it and there is no local copy).
        public string Main = "Alpha";

        // A second waiting move (Beta).
        public bool Second;
        public bool Taken;
        public bool Changed;
        public bool Missing;
        public bool NewFile;

        // The waiting move's new path is too long for the system folder, as one queued by an earlier release, or before
        // the system folder got a longer path, can be. Try Again is refused for it.
        public bool TooLong;

        // plan: P cannot be read; copy: only from the copy on; pin: P can be read but not removed.
        public string Lock;

        // The lock lasts through the resume instead of ending with the stopped Commit.
        public bool Held;

        // What happens on the system folder after the stop: changed, missing or taken.
        public string Late;
        public bool Reviews;

        // A second operator can commit in between.
        public bool Others;

        // The page's record of the moved Document lost its hash, and nothing else was edited: the Commit has no change in the
        // records but the new name.
        public bool NoHash;

        // No record of the moved Document gives its hash, in the system folder either, as an older release left it: this
        // computer's Commit adds it, from the receipt it has of the file.
        public bool NeverHash;

        // The kind the shipped part runs, when only one kind shows what the scenario is for.
        public string Shipped;
    }

    private static readonly SweepScenario[] SweepScenarios =
    {
        new SweepScenario { Name = "plain", Others = true },
        new SweepScenario
        {
            Name = "taken",
            Taken = true,
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "changed",
            Changed = true,
            Reviews = true,
            Others = true,
        },
        new SweepScenario
        {
            Name = "missing",
            Missing = true,
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "locked",
            Lock = "plan",
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "locked-held",
            Lock = "plan",
            Held = true,
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "locked-copy",
            Lock = "copy",
            Second = true,
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "pinned",
            Lock = "pin",
            Held = true,
        },
        new SweepScenario
        {
            Name = "released",
            Main = "Released",
            Reviews = true,
            Others = true,
        },
        new SweepScenario
        {
            Name = "released-taken",
            Main = "Released",
            Taken = true,
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "container",
            Main = "Gamma",
            Others = true,
        },
        new SweepScenario
        {
            Name = "container-changed",
            Main = "Gamma",
            Changed = true,
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "container-changed-taken",
            Main = "Gamma",
            Changed = true,
            Taken = true,
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "two",
            Second = true,
            Others = true,
        },
        new SweepScenario
        {
            Name = "two-taken",
            Second = true,
            Taken = true,
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "new-file",
            NewFile = true,
            Others = true,
        },
        new SweepScenario
        {
            Name = "late-changed",
            Late = "changed",
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "late-missing",
            Late = "missing",
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "late-taken",
            Late = "taken",
            Reviews = true,
        },
        new SweepScenario
        {
            Name = "path-too-long",
            TooLong = true,
            Reviews = true,
            Shipped = "rename",
        },
        // The planned name is taken, so an archive reserves _1, and then P cannot be moved: a request that still names
        // the planned name goes back to P as well. A second operator may record the file at the planned name as a
        // Document of their own before Try Again here.
        new SweepScenario
        {
            Name = "taken-locked",
            Taken = true,
            Lock = "plan",
            NewFile = true,
            Reviews = true,
            Others = true,
            Shipped = "archive",
        },
        new SweepScenario
        {
            Name = "taken-missing",
            Taken = true,
            Missing = true,
            NewFile = true,
            Reviews = true,
            Shipped = "archive",
        },
        new SweepScenario
        {
            Name = "no-hash",
            NoHash = true,
            Others = true,
            Shipped = "rename-sync",
        },
        new SweepScenario
        {
            Name = "never-hash",
            NeverHash = true,
            Others = true,
            Shipped = "rename-sync",
        },
    };

    // What a second operator commits in between: an unrelated record (edit), the same move (same), or a Document of
    // their own at the planned name (take): a new file, or the unrecorded file already there.
    private static readonly string[] SweepOthers = { "edit", "same", "take" };

    private sealed class SweepCase
    {
        public SweepScenario Scenario;
        public string Kind;

        // A stop point and the occurrence of it, such as move-copy#2, or "completed".
        public string Stop;
        public bool Kill;
        public string Style;
        public string Other;

        // The Commit that stops has no change in the records, only the waiting move, so the records file stays as it is and
        // the next Commit starts over.
        public bool Unchanged;

        // One of SweepSecondStops or SweepRecordedStops, or null.
        public string SecondStop;

        public override string ToString()
        {
            return Scenario.Name
                + "/"
                + Kind
                + "/"
                + Stop
                + "/"
                + (Kill ? "kill" : "throw")
                + "/"
                + Style
                + (Other == null ? "" : "/" + Other)
                + (Unchanged ? "/unchanged" : "")
                + (SecondStop == null ? "" : "/" + SecondStop);
        }
    }

    private sealed class SweepDocument
    {
        public string Name;
        public string Source;

        // The planned name of its move, or null.
        public string Target;

        // The name a new Document has instead of Source when no waiting move had it any more, or null.
        public string Plain;

        // The name before Target that the page saved in its records, when it stopped before it saved the last one.
        public string Middle;

        // Try Again read its changed file again, so a record that the page saved before gives the hash it had.
        public bool ReadAgain;
        public string Pdf;
        public bool Recorded;

        // The bytes somebody gave its file on the system folder before the scan, or null.
        public byte[] Updated;

        // The file was changed or removed on the system folder before any copy of it was there.
        public bool Damaged;

        // Its archived ZIP was unarchived before Commit.
        public bool Unarchived;
    }

    private sealed class SweepBase
    {
        public string Live;
        public string Saved;
        public string Database;

        // The same with no hash in the record of Alpha (SweepScenario.NeverHash), made for the first case that needs it.
        public string Bare;
        public string BareDatabase;
        public MoveFixture Fixture;
        public readonly List<SweepDocument> Documents = new List<SweepDocument>();
        public readonly HashSet<string> Reached = new HashSet<string>(StringComparer.Ordinal);
    }

    private sealed class SweepRun
    {
        public SweepBase Base;
        public MoveFixture Fixture;
        public SweepCase Case;
        public List<SweepDocument> Documents;

        // The page's records and the Commit request built from them.
        public Dictionary<string, object> Page;
        public byte[] Request;
        public int Note;
        public readonly List<FileStream> Locks = new List<FileStream>();

        // Files nobody here owns, by path, with the hash they must keep.
        public readonly Dictionary<string, string> Foreign = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase
        );
        public readonly HashSet<string> Dismissed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool OtherMoved;

        // The second operator's move of it was left for review instead, which is its own line.
        public bool OtherReviewed;
        public int Retries;

        // Moves that were applied, or found done, besides the one that decides where each Document is now.
        public int MoreMoves;

        // The stopped Commit's records are in the system folder.
        public bool Published;

        // A record made at the old name cancelled the move (SweepRecordedStyles).
        public bool Cancelled;
        public string Where;

        public SweepDocument Main
        {
            get { return Document(SweepMovers(Case)[0]); }
        }

        public SweepDocument Document(string name)
        {
            return Documents.First(item => item.Name == name);
        }

        public Exception Broken(string rule, string message)
        {
            return new Exception(rule + " (" + Where + "): " + message);
        }
    }

    // The folders of one case. A file that is open without sharing (the launcher's lease, or one the case locks) is left
    // out.
    private static void SweepCopy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string folder in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(to + folder.Substring(from.Length));
        foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            try
            {
                File.Copy(file, to + file.Substring(from.Length), true);
            }
            catch (IOException) { }
    }

    private static void SweepDelete(string folder)
    {
        for (int attempt = 0; Directory.Exists(folder); attempt++)
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception)
            {
                if (attempt > 40)
                    throw;
                System.Threading.Thread.Sleep(25);
            }
    }

    private static PortableStorage SweepOpen(MoveFixture fixture)
    {
        var storage = new PortableStorage(
            "DOMAIN\\" + fixture.SystemId,
            Path.Combine(Path.GetDirectoryName(fixture.Shared), fixture.SystemId, "mappings.json")
        );
        SweepTakeAccess(storage, fixture);
        return storage;
    }

    private static void SweepTakeAccess(PortableStorage storage, MoveFixture fixture)
    {
        Assert(
            storage.MapForFullSession(fixture.SystemId, fixture.Shared, fixture.SystemId + "-session"),
            "The sweep takes Full Access."
        );
    }

    private static SweepRun NewSweepRun(SweepBase start, SweepCase item)
    {
        if (item.Scenario.NeverHash && start.Bare == null)
            SweepAddBareBase(start);
        SweepDelete(start.Live);
        SweepCopy(item.Scenario.NeverHash ? start.Bare : start.Saved, start.Live);
        var run = new SweepRun
        {
            Base = start,
            Case = item,
            Fixture = start.Fixture,
            Where = "setup",
            Page = Decode(item.Scenario.NeverHash ? start.BareDatabase : start.Database),
            Documents = start
                .Documents.Select(document => new SweepDocument
                {
                    Name = document.Name,
                    Source = document.Source,
                    Pdf = document.Pdf,
                    Recorded = document.Recorded,
                })
                .ToList(),
        };
        MoveFixture fixture = run.Fixture;
        SweepScenario scenario = item.Scenario;
        fixture.Storage = SweepOpen(fixture);
        foreach (string name in SweepMovers(item))
        {
            SweepDocument document = run.Document(name);
            document.Target = SweepTarget(fixture, item.Kind, document.Source);
            SweepQueue(run, document);
            if (scenario.TooLong)
                SweepTooLong(run, document);
            if (document.Recorded && !(document == run.Main && SweepHeldKinds.Contains(item.Kind)))
                PointArtifact(SweepArtifact(run.Page, name), document.Middle ?? document.Target);
        }
        string source = SharePath(fixture, run.Main.Source);
        if (scenario.NewFile)
            SweepAddWaitingFiles(run);
        if (scenario.Taken)
            SweepForeign(run, run.Main.Target);
        if (scenario.Changed)
            File.WriteAllBytes(source, SweepChanged());
        if (scenario.Missing)
            File.Delete(source);
        run.Main.Damaged = scenario.Changed || scenario.Missing;
        if (scenario.NoHash)
            SweepArtifact(run.Page, run.Main.Name).Remove("sha256");
        if (item.Unchanged || scenario.NoHash)
            run.Request = SweepRequest(run.Page);
        else
            SweepNewRequest(run);
        // As the page does after each edit, so the edits are in the local copy before Commit.
        fixture.Storage.SaveSystemState(fixture.SystemId, run.Request);
        return run;
    }

    private static void SweepEnd(SweepRun run)
    {
        SweepUnlock(run);
        if (run.Fixture.Storage != null)
            run.Fixture.Storage.Dispose();
        run.Fixture.Storage = null;
    }

    // Gives the waiting move a new path of 262 characters on the system folder.
    private static void SweepTooLong(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        var map = MoveLedgerMap(fixture.Storage, fixture.SystemId);
        Dictionary<string, object> entry = map[document.Target];
        map.Remove(document.Target);
        string folder = document.Target.Substring(0, document.Target.LastIndexOf('/') + 1);
        document.Target =
            folder
            + PathLengthName(
                fixture.Shared.Length,
                folder,
                262,
                "DoD_Cyber_Cert",
                IsSweepPdf(document.Target) ? Path.GetExtension(document.Target) : ".pdf.zip"
            );
        entry["destination"] = document.Target;
        map[document.Target] = entry;
        InvokePrivate(fixture.Storage, "WriteLocalEvidenceMap", fixture.SystemId, map);
    }

    private static string[] SweepArchiveKinds(SweepScenario scenario)
    {
        return scenario.Main == "Released" ? SweepReleasedArchives : SweepRecordedArchives;
    }

    private static void SweepQueue(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        string kind = run.Case.Kind,
            sha256 = Sha256(File.ReadAllBytes(SharePath(fixture, document.Source)));
        if (SweepRecordedUnarchives.Contains(kind))
        {
            SweepUnarchive(run, document);
            return;
        }
        if (SweepReworks.Contains(kind))
        {
            SweepRework(run, document);
            return;
        }
        if (SweepRuns.Contains(kind))
        {
            SweepInRun(run, document);
            return;
        }
        if (SweepHeldKinds.Contains(kind))
        {
            SweepHeld(run, document);
            return;
        }
        if (SweepRecordedRelabels.Contains(kind) && kind != "relabel")
        {
            SweepRelabel(run, document);
            return;
        }
        if (
            (SweepRecordedOrganizes.Contains(kind) && kind != "organize")
            || (SweepRecordedRenames.Contains(kind) && kind != "rename")
        )
        {
            SweepOrganize(run, document);
            return;
        }
        if (!kind.StartsWith("archive-", StringComparison.Ordinal))
        {
            QueueMove(
                fixture.Storage,
                fixture.SystemId,
                document.Source,
                document.Target,
                kind,
                kind == "archive" ? fixture.Today : null,
                sha256,
                document.Recorded
            );
            return;
        }
        string recorded = document.Recorded ? SweepHash(SweepArtifact(run.Page, document.Name)) : null;
        Dictionary<string, object> answer = Decode(
            kind == "archive-user"
                ? SweepArchiveBatch(fixture, document.Source, recorded)
                : fixture.Storage.ArchiveEvidence(
                    fixture.SystemId,
                    document.Source,
                    "",
                    false,
                    kind == "archive-panel" ? recorded
                        : kind == "archive-file" ? sha256
                        : null
                )
        );
        if (!Equals(answer["queued"], true))
            throw run.Broken("sweep", "the archive was not queued: " + Json.Serialize(answer));
        // The route works out the archive name itself.
        document.Target = (string)answer["archived"];
    }

    // A relabel through the launcher's relabel route (SweepRecordedRelabels).
    private static void SweepRelabel(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        string kind = run.Case.Kind,
            recorded = SweepHash(SweepArtifact(run.Page, document.Name)),
            source = document.Source,
            organization = kind == "relabel-matched" ? "EXT" : "GOV",
            filename = Path.GetFileName(SweepTarget(fixture, "relabel", source));
        Func<string, string, string, Dictionary<string, object>> relabel = (path, name, sha256) =>
            Decode(
                fixture.Storage.RelabelUserEvidence(
                    fixture.SystemId,
                    path,
                    organization,
                    "DoD Cyber Cert",
                    name,
                    sha256
                )
            );
        if (kind == "relabel-collision")
        {
            Dictionary<string, object> refused = relabel(source, Path.GetFileName(DocumentPath("Stays")), recorded);
            if (!Equals(refused["collision"], true) || (string)refused["path"] != source)
                throw run.Broken(
                    "sweep",
                    "the relabel onto a recorded name was not a collision: " + Json.Serialize(refused)
                );
        }
        if (kind == "archive-relabel")
        {
            Dictionary<string, object> archived = Decode(
                fixture.Storage.ArchiveEvidence(fixture.SystemId, source, "", false, recorded)
            );
            if (!Equals(archived["queued"], true))
                throw run.Broken("sweep", "the archive was not queued: " + Json.Serialize(archived));
            source = (string)archived["archived"];
        }
        Dictionary<string, object> answer = relabel(
            source,
            filename,
            kind == "restore-saar" || kind == "archive-relabel" ? null : recorded
        );
        if (!Equals(answer["queued"], true))
            throw run.Broken("sweep", "the relabel was not queued: " + Json.Serialize(answer));
        // The route works out the relabel name itself.
        document.Target = (string)answer["path"];
    }

    // An organize or rename through the launcher's organize and normalize routes (SweepRecordedOrganizes and
    // SweepRecordedRenames), chained with a relabel or an archive where the kind says so.
    private static void SweepOrganize(SweepRun run, SweepDocument document)
    {
        MoveFixture fixture = run.Fixture;
        string kind = run.Case.Kind,
            source = document.Source,
            name = Path.GetFileName(source);
        Func<string, Dictionary<string, object>> organize =
                path => Decode(fixture.Storage.OrganizeEvidence(fixture.SystemId, path, "DTA Training")),
            rename =
                path => Decode(fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, path, "Renamed_" + name)),
            relabel =
                path =>
                    Decode(
                        fixture.Storage.RelabelUserEvidence(
                            fixture.SystemId,
                            path,
                            "GOV",
                            "DoD Cyber Cert",
                            "Relabeled_" + name,
                            null
                        )
                    );
        Dictionary<string, object> first = null,
            answer;
        string field;
        if (kind == "organize-sync")
            answer = OrganizeBatchItem(fixture, source, "DTA Training");
        else if (kind == "rename-sync")
            answer = NormalizeBatchItem(fixture, source, "Renamed_" + name);
        else if (kind == "organize-normalize" || kind == "organize-relabel")
        {
            first = organize(source);
            answer =
                kind == "organize-normalize" ? rename((string)first["organized"]) : relabel((string)first["organized"]);
        }
        else if (kind == "relabel-rename")
        {
            first = relabel(source);
            answer = rename((string)first["path"]);
        }
        else
        {
            first = rename(source);
            answer = Decode(fixture.Storage.ArchiveEvidence(fixture.SystemId, (string)first["renamed"]));
        }
        field =
            answer.ContainsKey("organized") ? "organized"
            : answer.ContainsKey("renamed") ? "renamed"
            : answer.ContainsKey("archived") ? "archived"
            : "path";
        if ((first != null && !Equals(first["queued"], true)) || !Equals(answer["queued"], true))
            throw run.Broken(
                "sweep",
                "the " + kind + " was not queued: " + Json.Serialize(new object[] { first, answer })
            );
        // The routes work out the name themselves.
        document.Target = (string)answer[field];
    }

    private static string SweepArchiveBatch(MoveFixture fixture, string path, string sha256)
    {
        var item = new Dictionary<string, object>
        {
            { "action", "archive" },
            { "path", path },
            { "filename", "" },
            { "rework", false },
        };
        if (sha256 != null)
            item["sha256"] = sha256;
        var outcome =
            (Dictionary<string, object>)
                (
                    (object[])
                        Json.DeserializeObject(
                            fixture.Storage.EvidenceActionBatch(
                                fixture.SystemId,
                                Encoding.UTF8.GetBytes(Json.Serialize(new object[] { item })),
                                () => true
                            )
                        )
                )[0];
        if (!Equals(outcome["ok"], true))
            throw new Exception("the archive batch failed: " + Json.Serialize(outcome));
        return Json.Serialize(outcome["result"]);
    }

    private static void SweepForeign(SweepRun run, string path)
    {
        run.Foreign[path] = Sha256(AddSharedFile(run.Fixture, path, "a file nobody here recorded"));
    }

    private static void SweepLock(SweepRun run)
    {
        string path = SharePath(run.Fixture, run.Main.Source);
        if (File.Exists(path))
            run.Locks.Add(
                new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    run.Case.Scenario.Lock == "pin" ? FileShare.Read : FileShare.None
                )
            );
    }

    private static void SweepUnlock(SweepRun run)
    {
        foreach (FileStream stream in run.Locks)
            stream.Dispose();
        run.Locks.Clear();
    }

    // Calls action and reports every stop point it passes.
    private static void SweepWatch(Action<string> reached, Action action)
    {
        PortableStorage.StageReachedForTests = reached;
        PortableStorage.BeforeShareMoveAuditAppendForTests = id => reached("move-audit-append");
        PortableStorage.AfterShareMoveAuditAppendForTests = id => reached("move-audit-appended");
        try
        {
            action();
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
            PortableStorage.BeforeShareMoveAuditAppendForTests = null;
            PortableStorage.AfterShareMoveAuditAppendForTests = null;
        }
    }

    // The stop points of a scenario's Commit, in order.
    private static List<string> SweepStops(SweepBase start, SweepScenario scenario, string kind, bool unchanged = false)
    {
        var stops = new List<string>();
        SweepRun run = NewSweepRun(
            start,
            new SweepCase
            {
                Scenario = scenario,
                Kind = kind,
                Stop = "completed",
                Style = "same",
                Unchanged = unchanged,
            }
        );
        try
        {
            SweepFirstCommit(run, stops);
        }
        finally
        {
            SweepEnd(run);
        }
        stops.Add("completed");
        return stops;
    }

    // The Commit that stops. passed, when given, collects the stop points instead.
    private static void SweepFirstCommit(SweepRun run, List<string> passed)
    {
        SweepScenario scenario = run.Case.Scenario;
        MoveFixture fixture = run.Fixture;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        string killed = run.Base.Live + "-kill",
            failure = null;
        bool stopped = false;
        run.Where = "first Commit";
        if (scenario.Lock == "plan" || scenario.Lock == "pin")
            SweepLock(run);
        else if (scenario.Lock == "copy")
            PortableStorage.BeforeShareMoveCopyForTests = relative =>
            {
                if (run.Locks.Count == 0 && relative == run.Main.Target)
                    SweepLock(run);
            };
        // A Commit that stops is compared with none.
        SweepListing listed = run.Case.Stop == "completed" ? SweepList(run) : null;
        try
        {
            SweepWatch(
                stage =>
                {
                    int count;
                    counts.TryGetValue(stage, out count);
                    counts[stage] = ++count;
                    run.Base.Reached.Add(stage);
                    string stop = stage + "#" + count.ToString(CultureInfo.InvariantCulture);
                    if (passed != null)
                        passed.Add(stop);
                    else if (!stopped && stop == run.Case.Stop)
                    {
                        stopped = true;
                        if (run.Case.Kill)
                            SweepCopy(run.Base.Live, killed);
                        throw new IOException(SweepStop);
                    }
                },
                () => failure = RefusalMessage(() => fixture.Storage.PublishWorkspace(fixture.SystemId, run.Request))
            );
        }
        finally
        {
            PortableStorage.BeforeShareMoveCopyForTests = null;
        }
        if (failure != null && (!stopped || !failure.Contains(SweepStop)))
            throw run.Broken("I4", "the Commit failed: " + failure);
        if (!stopped && run.Case.Stop != "completed")
            throw run.Broken("sweep", "the stop point was not reached");
        if (!stopped)
            SweepCheckListing(run, listed);
        bool locked = run.Locks.Count > 0,
            kill = stopped && run.Case.Kill;
        if (locked && (kill || !scenario.Held))
            SweepUnlock(run);
        if (!kill)
            return;
        string source = SharePath(fixture, run.Main.Source),
            kept = killed + source.Substring(run.Base.Live.Length);
        // A locked P could not be copied; it is as it was, or as somebody changed it before the scan.
        if (locked && !File.Exists(kept) && run.Main.Updated != null)
            File.WriteAllBytes(kept, run.Main.Updated);
        else if (locked && !File.Exists(kept))
            File.Copy(run.Base.Saved + source.Substring(run.Base.Live.Length), kept);
        fixture.Storage.Dispose();
        SweepDelete(run.Base.Live);
        Directory.Move(killed, run.Base.Live);
        SweepReadOnly(run);
        fixture.Storage = SweepOpen(fixture);
        if (locked && scenario.Held)
            SweepLock(run);
    }

    // What changes on the system folder between the stop and the resume.
    private static void SweepLate(SweepRun run)
    {
        string late = run.Case.Scenario.Late,
            source = SharePath(run.Fixture, run.Main.Source);
        if (late == null || run.Case.Stop == "completed")
            return;
        if (late == "taken")
        {
            if (!File.Exists(SharePath(run.Fixture, run.Main.Target)))
                SweepForeign(run, run.Main.Target);
            return;
        }
        if (!File.Exists(source))
            return;
        run.Main.Damaged = SweepShareFiles(run).Count(file => file.Value.Value == run.Main.Pdf) < 2;
        if (late == "missing")
            File.Delete(source);
        else
            File.WriteAllBytes(source, SweepChanged());
    }

    // The page takes the launcher's records from the result.
    private static void SweepCommit(SweepRun run)
    {
        SweepListing listed = SweepList(run);
        string result = null,
            failure = RefusalMessage(() =>
                result = run.Fixture.Storage.PublishWorkspace(run.Fixture.SystemId, run.Request)
            );
        // A stop after the section of the receipts and before the list leaves entries that the list does not prove, so
        // Commit checks each against its file, and refuses while another program has one open. It works once that file
        // is closed.
        if (
            failure != null
            && run.Case.Stop.StartsWith("receipt-section-written#", StringComparison.Ordinal)
            && run.Case.Scenario.Lock == "plan"
            && run.Locks.Count > 0
            && failure.Contains("so the list was left as it is. Another program has the file open. Try again.")
        )
        {
            SweepUnlock(run);
            SweepCommit(run);
            return;
        }
        if (failure != null)
            throw run.Broken("I4", "the Commit failed: " + failure);
        SweepCheckListing(run, listed);
        run.Page = (Dictionary<string, object>)Decode(result)["manifest"];
    }

    // Gives Full Access back and opens the system again; the page then has the launcher's records.
    private static void SweepReopen(SweepRun run, bool stopOnce)
    {
        MoveFixture fixture = run.Fixture;
        fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
        SweepTakeAccess(fixture.Storage, fixture);
        // Stopped just before the local evidence map is written when the reopen finishes a move, else at its first stop
        // point.
        foreach (string wanted in stopOnce ? new[] { "move-lines-kept", "" } : new string[0])
        {
            bool stopped = false;
            SweepWatch(
                stage =>
                {
                    if (stopped || (wanted != "" && stage != wanted))
                        return;
                    stopped = true;
                    throw new IOException(SweepStop);
                },
                () => RefusalMessage(() => fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"))
            );
            if (stopped)
                break;
        }
        string result = null,
            failure,
            target = run.Case.Style == SweepReopenLocked ? SharePath(fixture, run.Main.Target) : null;
        using (
            target != null && File.Exists(target)
                ? new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None)
                : null
        )
            failure = RefusalMessage(() => result = fixture.Storage.VerifyLatest(fixture.SystemId, "system-1"));
        if (failure != null)
            throw run.Broken("I4", "the system cannot be opened: " + failure);
        run.Page = (Dictionary<string, object>)Decode(result)["manifest"];
    }

    // Try Again or Keep Where It Is on everything left for review. Returns whether there was anything.
    private static bool SweepReviews(SweepRun run)
    {
        bool retry = run.Case.Style == "retry",
            any = false;
        foreach (Dictionary<string, object> item in ReviewItems(run.Fixture))
        {
            string kind = (string)item["kind"],
                path = (string)item["path"];
            if (kind == "retire-pending" || (retry && kind != "move"))
                continue;
            if (retry && run.Case.Scenario.TooLong)
            {
                string refusal = RefusalMessage(() => PostReview(run.Fixture, "retry", (string)item["key"], path));
                if (refusal == null || !refusal.StartsWith("PathTooLongException: ", StringComparison.Ordinal))
                    throw run.Broken("sweep", "Try Again was not refused for the path's length: " + refusal);
                continue;
            }
            if (retry && SweepNameTaken(run, item))
            {
                string refusal = RefusalMessage(() => PostReview(run.Fixture, "retry", (string)item["key"], path));
                if (
                    refusal == null
                    || !refusal.StartsWith("InvalidDataException: Another file has the name ", StringComparison.Ordinal)
                )
                    throw run.Broken("sweep", "Try Again was not refused for the name another file has: " + refusal);
                continue;
            }
            any = true;
            Dictionary<string, object> answer = PostReview(
                run.Fixture,
                retry ? "retry" : "dismiss",
                (string)item["key"],
                path
            );
            if (retry)
            {
                run.Retries++;
                SweepReadAgain(run, path);
            }
            else
                run.Dismissed.Add(path);
            if (!answer.ContainsKey("from"))
                continue;
            // The page points its records as the launcher says (retargetArtifactPath), from each path it names: only the
            // Document's own, the ones with no hash or one of its hashes. Both answers that name a path give them.
            if (!answer.ContainsKey("sha256") || Strings(answer["sha256"]).Length == 0)
                throw run.Broken("I3", "the review answer has no hashes of the Document");
            string[] hashes = Strings(answer["sha256"]);
            string[] from =
            {
                (string)answer["from"],
                answer.ContainsKey("alsoFrom") ? (string)answer["alsoFrom"] : null,
            };
            foreach (KeyValuePair<string, Dictionary<string, object>> artifact in SweepArtifacts(run.Page).ToArray())
                if (
                    from.Any(name => name != null && SweepSame((string)artifact.Value["path"], name))
                    && (
                        !artifact.Value.ContainsKey("sha256")
                        || hashes.Contains((string)artifact.Value["sha256"], StringComparer.OrdinalIgnoreCase)
                    )
                )
                    PointArtifact(artifact.Value, (string)answer["to"]);
        }
        return any;
    }

    // Try Again on an organize, a rename or a rework of a file no record names is refused while another file has the
    // new name on the system folder, and the move stays for review.
    private static bool SweepNameTaken(SweepRun run, Dictionary<string, object> item)
    {
        string action = (string)item["action"],
            intended = (string)item["intended"],
            path = SharePath(run.Fixture, intended);
        return (action == "organize" || action == "rename" || action == "rework")
            && run.Documents.Any(document =>
                (!document.Recorded || document.Middle != null) && SweepSame(document.Source, (string)item["key"])
            )
            && run.Foreign.ContainsKey(intended)
            && File.Exists(path)
            && Sha256(File.ReadAllBytes(path)) == run.Foreign[intended];
    }

    // A second operator opens the system while this computer does not have it, commits and leaves.
    private static void SweepOther(SweepRun run)
    {
        MoveFixture fixture = run.Fixture;
        PortableStorage own = fixture.Storage;
        Dictionary<string, object> page = run.Page;
        byte[] request = run.Request;
        own.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
        run.Where = "second operator";
        using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(run.Base.Live, "other", "mappings.json")))
        {
            Assert(
                other.MapForFullSession(fixture.SystemId, fixture.Shared, "other-session"),
                "The second operator takes Full Access."
            );
            fixture.Storage = other;
            try
            {
                run.Page =
                    (Dictionary<string, object>)Decode(other.VerifyLatest(fixture.SystemId, "system-1"))["manifest"];
                SweepDocument main = run.Main;
                if (
                    run.Case.Other == "same"
                    && File.Exists(SharePath(fixture, main.Source))
                    && !main.Damaged
                    && (!main.Recorded || SweepSame((string)SweepArtifact(run.Page, main.Name)["path"], main.Source))
                )
                {
                    SweepQueue(run, main);
                    if (run.Case.Kind == "held-restore-lost")
                        SweepRecordRestored(run);
                    else if (main.Recorded)
                        PointArtifact(SweepArtifact(run.Page, main.Name), main.Target);
                    else if (SweepsAgain(run.Case.Scenario, run.Case.Kind) && SweepIsAtTarget(run))
                        SweepRefusesChange(run);
                    // A restore finds the copy of a Commit that stopped at its place, and queues nothing.
                    run.OtherMoved =
                        !SweepRestores.Contains(run.Case.Kind)
                        || LedgerCount(MoveLedgerMap(other, fixture.SystemId)) > 0;
                }
                else if (
                    run.Case.Other == "take"
                    && (
                        !File.Exists(SharePath(fixture, main.Target))
                        || (
                            run.Foreign.ContainsKey(main.Target)
                            && !SweepArtifacts(run.Page).Any(item => SweepSame((string)item.Value["path"], main.Target))
                        )
                    )
                )
                {
                    if (!File.Exists(SharePath(fixture, main.Target)))
                        SweepForeign(run, main.Target);
                    SweepRecord(run.Page, "Second", main.Target, run.Foreign[main.Target]);
                }
                SweepUser(run.Page, "Second")["middle"] = "Edited";
                run.Request = SweepRequest(run.Page);
                SweepCommit(run);
                if (run.OtherMoved && !File.Exists(SharePath(fixture, main.Target)))
                {
                    run.OtherMoved = false;
                    run.OtherReviewed = true;
                }
                other.ReleaseLease(fixture.SystemId, "other-session");
            }
            finally
            {
                fixture.Storage = own;
                run.Page = page;
                run.Request = request;
            }
        }
        SweepTakeAccess(own, fixture);
    }

    // Another request than the stopped Commit's, or one from before another operator's Commit, is refused once the
    // records in the system folder have moved on. Opening the system again then works.
    private static void SweepCommitOrReopen(SweepRun run)
    {
        string refusal = RefusalMessage(() => SweepCommit(run));
        if (refusal == null)
            return;
        if (
            !refusal.Contains("records file in the system folder changed") || (run.Case.Other == null && !run.Published)
        )
            throw run.Broken("I4", refusal);
        SweepReopen(run, false);
        SweepNewRequest(run);
        SweepCommit(run);
    }

    private static void SweepResume(SweepRun run)
    {
        MoveFixture fixture = run.Fixture;
        string style = run.Case.Style;
        run.Where = "resume";
        SweepKeepsMoveDoneElsewhere(run);
        if (SweepHeldKinds.Contains(run.Case.Kind))
        {
            SweepHeldResume(run);
            return;
        }
        if (SweepAgainStyles.Contains(style))
        {
            SweepAgain(run);
            return;
        }
        if (SweepRecordedStyles.Contains(style))
        {
            SweepRecorded(run);
            return;
        }
        if (style == "reopen" || style == "reopen-stopped" || style == SweepReopenLocked)
        {
            SweepReopen(run, style == "reopen-stopped");
            SweepNewRequest(run);
            SweepCommit(run);
            return;
        }
        if (style == "new" && !run.Case.Kill)
        {
            fixture.Storage.Dispose();
            fixture.Storage = SweepOpen(fixture);
        }
        if (run.Case.Other != null && style == "retry")
        {
            // Try Again on what is left for review, once this computer has the second operator's records.
            SweepReopen(run, false);
            SweepNewRequest(run);
            if (SweepReviews(run))
                run.Request = SweepRequest(run.Page);
            SweepCommit(run);
            return;
        }
        if (run.Case.Other != null)
        {
            // The same request is refused, or finds that this computer already committed it and the next one is refused.
            SweepCommitOrReopen(run);
            SweepNewRequest(run);
            SweepCommitOrReopen(run);
            return;
        }
        // Dismiss sends the request as it was before: the launcher points its records back itself.
        bool answers = style == "dismiss" || style == "retry",
            answered = answers && SweepReviews(run);
        if (answered && style == "retry")
        {
            run.Request = SweepRequest(run.Page);
            SweepCommitOrReopen(run);
        }
        else
            SweepCommit(run);
        if (answers && !answered && SweepReviews(run))
        {
            SweepNewRequest(run);
            SweepCommit(run);
        }
    }

    // The same request again, which stops too. A Commit that had finished its moves may not reach the stop point: it then
    // completes.
    private static void SweepStopAgain(SweepRun run)
    {
        string failure = null;
        bool stopped = false;
        SweepWatch(
            stage =>
            {
                if (stopped || stage != run.Case.SecondStop)
                    return;
                stopped = true;
                throw new IOException(SweepStop);
            },
            () =>
                failure = RefusalMessage(() => run.Fixture.Storage.PublishWorkspace(run.Fixture.SystemId, run.Request))
        );
        if (stopped ? failure == null || !failure.Contains(SweepStop) : failure != null)
            throw run.Broken("I4", "the second Commit did not stop as asked: " + failure);
        SweepReadOnly(run);
    }

    // The system folder has the released file at the new name of its waiting move: the copy of the Commit that
    // stopped on the first computer, or the file as that Commit left it.
    private static bool SweepIsAtTarget(SweepRun run)
    {
        string path = SharePath(run.Fixture, run.Main.Target);
        return File.Exists(path) && SweepPdfHash(File.ReadAllBytes(path), path) == run.Main.Pdf;
    }

    // While it is there, the second operator's waiting move is not given another name and not cancelled: the file at
    // the new name would be left behind under a name nothing lists, or the answer would say the file is still at its
    // old name.
    private static void SweepRefusesChange(SweepRun run)
    {
        string target = run.Main.Target;
        foreach (string style in new[] { "rename", "cancel" })
        {
            string refusal = RefusalMessage(() => SweepAgainMove(run, style));
            if (refusal == null || !refusal.Contains("A file is already at " + target + MoveInPlaceRefusal))
                throw run.Broken("I6", "a move whose new name has the file was changed (" + style + "): " + refusal);
        }
    }

    // The second operator did the same move of the released file: it is at its new name and gone from its old one. A
    // move back that this computer asks for while its own move still waits is refused, not answered as a cancel, which
    // would say that the file is still at its old name.
    private static void SweepKeepsMoveDoneElsewhere(SweepRun run)
    {
        SweepDocument main = run.Main;
        if (
            !run.OtherMoved
            || !SweepsAgain(run.Case.Scenario, run.Case.Kind)
            || File.Exists(SharePath(run.Fixture, main.Source))
            || !SweepIsAtTarget(run)
            || !MoveLedgerMap(run.Fixture.Storage, run.Fixture.SystemId)
                .Any(item => SweepSame(item.Key, main.Target) && item.Value.ContainsKey("shareSource"))
        )
            return;
        string refusal = RefusalMessage(() => SweepAgainMove(run, "cancel"));
        if (
            refusal == null
            || !(
                refusal.Contains("A file is already at " + main.Target + MoveInPlaceRefusal)
                || refusal.Contains("The last Commit stopped while it moved this file.")
            )
        )
            throw run.Broken("I5", "a move that the second operator had done was cancelled: " + refusal);
    }

    // SweepAgainStyles. A move the stopped Commit may have done already is refused until the next Commit or until the
    // system is opened, never lost.
    private static void SweepAgain(SweepRun run)
    {
        if (run.Case.SecondStop != null)
            SweepStopAgain(run);
        bool edited = run.Case.Style.StartsWith("edited-", StringComparison.Ordinal),
            opened = edited || run.Case.Style.StartsWith("reopen-", StringComparison.Ordinal);
        if (edited)
        {
            // Not the record that the stopped Commit may have changed in the system folder.
            SweepUser(run.Page, "Second")["middle"] = "Edited";
            run.Request = SweepRequest(run.Page);
            run.Fixture.Storage.SaveSystemState(run.Fixture.SystemId, run.Request);
        }
        if (opened)
        {
            SweepReopen(run, false);
            if (edited && !Equals(SweepUser(run.Page, "Second")["middle"], "Edited"))
                throw run.Broken("I3", "opening the system lost the edit");
            SweepNewRequest(run);
        }
        string again = run.Case.Style.Substring(run.Case.Style.IndexOf('-') + 1),
            refusal = RefusalMessage(() => SweepAgainMove(run, again));
        if (refusal != null)
        {
            if (
                opened
                || run.Case.Stop == "completed"
                || !refusal.Contains("The last Commit stopped while it moved this file.")
            )
                throw run.Broken("I4", "the file cannot be moved again: " + refusal);
            SweepCommit(run);
            SweepAgainMove(run, again);
        }
        // No record changed, so the page sends the records it has.
        SweepCommitOrReopen(run);
    }

    // SweepRecordedStyles. The file is where the stopped Commit left it, at one name only, and the record is with it.
    private static void SweepRecorded(SweepRun run)
    {
        MoveFixture fixture = run.Fixture;
        SweepDocument document = run.Main;
        string style = run.Case.Style;
        bool resend = style.EndsWith("-resend", StringComparison.Ordinal),
            opened = style.EndsWith("-opened", StringComparison.Ordinal);
        // The Commit sent again as it was stops too, before the record is made.
        if (run.Case.SecondStop != null && !resend && !opened)
            SweepStopAgain(run);
        if (opened)
        {
            SweepReopen(run, false);
            SweepNewRequest(run);
        }
        bool put =
            style.StartsWith("put-", StringComparison.Ordinal) && !File.Exists(SharePath(fixture, document.Source));
        if (put)
        {
            SweepForeign(run, document.Source);
            SweepRecord(run.Page, "Second", document.Source, null);
        }
        else
        {
            SweepRecord(
                run.Page,
                document.Name,
                document.Source,
                style.StartsWith("recorded-", StringComparison.Ordinal)
                    ? SweepShareFiles(run).First(file => file.Value.Value == document.Pdf).Value.Key
                    : null
            );
            document.Recorded = true;
        }
        run.Request = SweepRequest(run.Page);
        if (opened)
        {
            // Only the Commit that has the record of the other file stops.
            if (put && run.Case.SecondStop != null)
                SweepStopAgain(run);
            SweepCommit(run);
        }
        else if (style.EndsWith("-same", StringComparison.Ordinal))
            SweepCommitOrReopen(run);
        else if (resend)
        {
            byte[] request = run.Request;
            if (run.Case.SecondStop != null)
                SweepStopAgain(run);
            else
            {
                string refusal = RefusalMessage(() => SweepCommit(run));
                if (
                    refusal != null
                    && (!refusal.Contains("records file in the system folder changed") || !run.Published)
                )
                    throw run.Broken("I4", refusal);
            }
            SweepReopen(run, false);
            run.Request = request;
            SweepCommit(run);
        }
        else
        {
            fixture.Storage.SaveSystemState(fixture.SystemId, run.Request);
            SweepReopen(run, false);
            if (!SweepArtifacts(run.Page).Any(item => item.Key == (put ? "Second" : document.Name)))
                throw run.Broken("I3", "opening the system lost the record");
            SweepNewRequest(run);
            SweepCommit(run);
        }
        run.Cancelled = AuditActions(fixture)
            .Any(action =>
                action.StartsWith(
                    "COMMIT FILE MOVE CANCELLED: records still name " + document.Source,
                    StringComparison.Ordinal
                )
            );
        if (run.Cancelled)
            document.Target = null;
    }

    private static void SweepAgainMove(SweepRun run, string style)
    {
        MoveFixture fixture = run.Fixture;
        SweepDocument document = run.Main;
        string path = document.Target,
            name = Path.GetFileName(path);
        bool finished =
                !MoveLedgerMap(fixture.Storage, fixture.SystemId)
                    .Any(item => SweepSame(item.Key, path) && item.Value.ContainsKey("shareSource")),
            cancelled = false,
            collision = false;
        Action<string, string> move = (field, text) =>
        {
            if (collision)
                return;
            Dictionary<string, object> answer = Decode(
                field == "organized"
                    ? fixture.Storage.OrganizeEvidence(fixture.SystemId, path, text)
                    : fixture.Storage.NormalizeEvidenceFilename(fixture.SystemId, path, text)
            );
            path = (string)answer[field];
            collision = answer.ContainsKey("collision");
            cancelled = answer.ContainsKey("cancelled");
            if (!collision && !Equals(answer["queued"], true))
                throw run.Broken("sweep", "the move was not queued: " + Json.Serialize(answer));
        };
        if (style == "rename")
            move("renamed", "Again_" + name);
        else if (style == "organize")
            move("organized", "SAAR");
        else
        {
            if (!SweepSame(Path.GetDirectoryName(path), Path.GetDirectoryName(document.Source)))
                move("organized", "DoD Cyber Cert");
            if (!SweepSame(name, Path.GetFileName(document.Source)))
                move("renamed", Path.GetFileName(document.Source));
        }
        if (SweepPdfHash(fixture.Storage.ReadRelativeFile(fixture.SystemId, path), path) != document.Pdf)
            throw run.Broken("I2", "the file cannot be read as " + path);
        // The old copy still has the name until the next Commit.
        if (SweepSame(path, document.Target))
        {
            if (!collision || !finished)
                throw run.Broken("sweep", "the move changed nothing");
            return;
        }
        if (cancelled != (!finished && SweepSame(path, document.Source)))
            throw run.Broken(
                "sweep",
                finished ? "a finished move was cancelled" : "the waiting move was not cancelled"
            );
        if (finished)
            run.MoreMoves++;
        document.Target = path;
        if (!SweepSame(path, document.Source))
            return;
        // Back where it was: it never moved, or it moved twice.
        document.Target = null;
        if (finished)
            run.MoreMoves++;
    }

    // Runs one case; null, or the rule it breaks.
    private static string RunSweepCase(SweepBase start, SweepCase item)
    {
        SweepRun run = null;
        try
        {
            run = NewSweepRun(start, item);
            SweepFirstCommit(run, null);
            if (!item.Kill)
                SweepReadOnly(run);
            run.Published = SweepPublished(run);
            SweepCheckUnpublishedPdfs(run);
            SweepLate(run);
            if (item.Other != null)
                SweepOther(run);
            SweepResume(run);
            if (item.Scenario.Lock != "pin")
                SweepUnlock(run);
            run.Where = "after the resume";
            SweepCheck(run);
            // The next ordinary Commit changes nothing, except that an old copy that can be removed now goes.
            SweepUnlock(run);
            run.Where = "next Commit";
            SweepNewRequest(run);
            SweepCommit(run);
            run.Where = "after the next Commit";
            SweepCheck(run);
            return null;
        }
        catch (Exception error)
        {
            return item
                + ": "
                + (run == null ? error.ToString() : error.Message)
                    .Replace("Organizations/GOV/", "")
                    .Replace(Path.GetFileName(DocumentPath("")).Substring("Sample_".Length), "");
        }
        finally
        {
            if (run != null)
                SweepEnd(run);
            SweepDelete(start.Live + "-kill");
        }
    }

    private static IEnumerable<SweepCase> SweepCases(SweepScenario scenario, string kind, IEnumerable<string> stops)
    {
        foreach (string stop in stops)
        foreach (bool kill in stop == "completed" ? new[] { false } : new[] { false, true })
        {
            Func<string, string, SweepCase> item = (style, other) =>
                new SweepCase
                {
                    Scenario = scenario,
                    Kind = kind,
                    Stop = stop,
                    Kill = kill,
                    Style = style,
                    Other = other,
                };
            foreach (string style in SweepHeldKinds.Contains(kind) ? SweepHeldStyles : SweepStyles)
                if (
                    !(kill && style == "same")
                    && (scenario.Reviews || (style != "dismiss" && style != "retry"))
                    && !SweepNeedsReconciling(scenario, kind, style, null)
                    && !(style == "retry" && SweepUpdateNeedsReconciling(kind, stops.ToList(), stop, kill))
                )
                    yield return item(style, null);
            if (IsSweepDrop(kind) || kind == "restore-run" || kind == "restore-declined")
                yield return item(SweepReopenLocked, null);
            if (SweepsAgain(scenario, kind))
                foreach (string style in SweepAgainStyles.Concat(SweepRecordedStyles))
                    yield return item(style, null);
            // With the planned name taken, the second operator records the file there as a Document of their own, and
            // this computer then tries the move left for review again.
            if (scenario.Others)
                foreach (string other in scenario.Taken ? new[] { "take" } : SweepOthers)
                foreach (string style in scenario.Taken ? new[] { "retry" } : new[] { "same", "reopen" })
                    if (
                        !SweepNeedsReconciling(scenario, kind, style, other)
                        && !SweepHeldNeedsReconciling(scenario, kind, stop, kill, other)
                    )
                        yield return item(style, other);
        }
    }

    // The page that did not save the rework (rework-unsaved) has a record with one name in the local copy, and the
    // records in the system folder give the last one: after the second operator's same move, or, when another Document
    // moves too, after this computer's own, which Try Again has overtaken. Opening the system then asks the operator to
    // reconcile the two, as after any other edit of the local copy. So does a record that lost the
    // hash that the starting point has, after the second operator's same move (no-hash); one that never had a hash is
    // merged (never-hash).
    private static bool SweepNeedsReconciling(SweepScenario scenario, string kind, string style, string other)
    {
        return (scenario.NoHash && other == "same")
            || (
                kind == "rework-unsaved"
                && (
                    other == "same"
                        ? style == "reopen" || scenario.Second
                        : other == null && scenario.Second && style == "retry"
                )
            );
    }

    private static bool SweepsAgain(SweepScenario scenario, string kind)
    {
        return scenario.Name == "released"
            && (
                SweepReleasedOrganizes.Contains(kind)
                || (SweepReleasedRenames.Contains(kind) && kind != "rename-archive")
                || kind == "rework-pdf"
            );
    }

    // SweepAgainStyles and SweepRecordedStyles after a Commit with no change in the records, and after the Commit sent
    // again stopped too.
    private static IEnumerable<SweepCase> SweepUnchangedCases(
        SweepScenario scenario,
        string kind,
        IEnumerable<string> stops
    )
    {
        return from stop in stops
            where stop != "completed"
            from kill in new[] { false, true }
            from style in SweepAgainStyles.Concat(SweepRecordedStyles)
            from second in new string[] { null }.Concat(
                style.EndsWith("-resend", StringComparison.Ordinal)
                || style.EndsWith("-opened", StringComparison.Ordinal)
                    ? SweepRecordedStops
                    : SweepSecondStops
            )
            select new SweepCase
            {
                Scenario = scenario,
                Kind = kind,
                Stop = stop,
                Kill = kill,
                Style = style,
                Unchanged = true,
                SecondStop = second,
            };
    }

    // A released file is archived, organized, renamed or reworked; a relabel of it is left for review.
    private static IEnumerable<KeyValuePair<SweepScenario, string>> SweepPairs()
    {
        return SweepScenarios.SelectMany(scenario =>
            SweepKinds
                .SelectMany(kind =>
                    kind == "archive" ? SweepArchiveKinds(scenario)
                    : kind == "relabel" && scenario.Main != "Released" ? SweepRecordedRelabels
                    : kind == "organize"
                        ? (scenario.Main == "Released" ? SweepReleasedOrganizes : SweepRecordedOrganizes)
                    : kind == "rename" ? (scenario.Main == "Released" ? SweepReleasedRenames : SweepRecordedRenames)
                    : new[] { kind }
                )
                .Concat(scenario.Main != "Released" ? SweepRecordedUnarchives : new string[0])
                .Concat(SweepReworkKinds(scenario))
                .Concat(SweepHeldKindsOf(scenario))
                .Concat(SweepRunKinds(scenario))
                .Select(kind => new KeyValuePair<SweepScenario, string>(scenario, kind))
        );
    }

    // The relabels made through the route, each once with a scenario that shows it: a name taken on the system folder
    // only, a plain move, a changed file, a second waiting move, and new files waiting for the same Commit.
    private static readonly string[][] SweepShippedRelabels =
    {
        new[] { "taken", "relabel-user" },
        new[] { "plain", "restore-saar" },
        new[] { "changed", "relabel-matched" },
        new[] { "two", "relabel-collision" },
        new[] { "new-file", "archive-relabel" },
    };

    // The organizes and renames made through the routes, each once with a scenario that shows it: a name taken on the
    // system folder only, a changed file, a second waiting move, new files waiting for the same Commit, a local ZIP
    // that is another container than the published one, a name taken after the Commit stopped, and the released file, moved
    // (organized, renamed, and both in turn) and with its new name taken.
    private static readonly string[][] SweepShippedOrganizes =
    {
        new[] { "taken", "organize-normalize" },
        new[] { "changed", "organize-relabel" },
        new[] { "two", "relabel-rename" },
        new[] { "new-file", "rename-archive" },
        new[] { "container", "organize-sync" },
        new[] { "late-taken", "rename-sync" },
        new[] { "released", "organize-sync" },
        new[] { "released", "rename-sync" },
        new[] { "released", "organize-normalize" },
        new[] { "released-taken", "organize-normalize" },
    };

    // Each scenario once, with the kinds of move in turn, and an archive's entry points in turn. The released file is
    // also archived by archive-deleted-user, whose hash is read once from the system folder.
    private static IEnumerable<KeyValuePair<SweepScenario, string>> SweepShippedPairs()
    {
        int recorded = 0,
            released = 0;
        for (int index = 0; index < SweepScenarios.Length; index++)
        {
            SweepScenario scenario = SweepScenarios[index];
            string kind =
                scenario.Shipped
                ?? (scenario.Main == "Released" ? SweepKinds[index % 2] : SweepKinds[index % SweepKinds.Length]);
            if (kind == "archive")
            {
                string[] kinds = SweepArchiveKinds(scenario);
                int turn = scenario.Main == "Released" ? released++ : recorded++;
                kind = kinds[(turn + 1) % kinds.Length];
            }
            yield return new KeyValuePair<SweepScenario, string>(scenario, kind);
            if (kind == "archive-file")
                yield return new KeyValuePair<SweepScenario, string>(scenario, "archive-deleted");
        }
        foreach (
            string[] pair in SweepShippedRelabels
                .Concat(SweepShippedOrganizes)
                .Concat(SweepShippedUnarchives)
                .Concat(SweepShippedReworks)
                .Concat(SweepShippedHeld)
                .Concat(SweepShippedRuns)
        )
            yield return new KeyValuePair<SweepScenario, string>(
                SweepScenarios.Single(scenario => scenario.Name == pair[0]),
                pair[1]
            );
    }

    // The fixed part Test-PortableStorage.ps1 runs: cases taken in order, each one that covers the most of what no case
    // taken so far covers, until every stop point, scenario, kind, way of stopping and finishing, and second operator
    // is in at least one case.
    private static List<SweepCase> SweepShipped(List<SweepCase> cases)
    {
        Func<SweepCase, string[]> features = item =>
            new[]
            {
                "stop " + item.Stop,
                "scenario " + item.Scenario.Name,
                "kind " + item.Kind + (item.Scenario.Main == "Released" ? " released" : ""),
                !SweepHeldKinds.Contains(item.Kind) ? (item.Kill ? "kill " : "throw ") + item.Style
                : SweepStyles.Contains(item.Style) ? ""
                : "held " + item.Style,
                "other " + item.Other + " " + item.Style,
                // Stopped with the review in the map: the request sent again still names the path that is too long.
                item.Scenario.TooLong
                && item.Stop == "local-evidence-map-before-count#1"
                && item.Style == "same"
                    ? "request that names a path too long"
                    : "",
                // Stopped with the review in the map: the request sent again has the name in between, which no file had.
                item.Kind == "rework-unsaved"
                && item.Stop == "publication-prepared#1"
                && item.Style == "same"
                    ? "request that names a name in between"
                    : "",
                // The same with another operator's Document at the last name.
                item.Kind == "rework-unsaved"
                && item.Stop == "moves-staging#1"
                && item.Other == "take"
                    ? "name in between, last name taken by a record"
                    : "",
                // Stopped with the corrected copy a ZIP that no record has yet, and another operator marks the file too.
                item.Kind == "rework-same"
                && item.Stop == "compression-source-delete#1"
                && item.Other == "same"
                && item.Style == "reopen"
                    ? "corrected copy compressed, other same"
                    : "",
                // Stopped with the hash added to the record in the local copy only, and the second operator commits the
                // same move without it.
                item.Scenario.NeverHash
                && item.Stop == "publication-prepared#1"
                && item.Other == "same"
                && item.Style == "reopen"
                    ? "hash added, other same"
                    : "",
                // Stopped with the receipts kept, with the records written, with the journal saying so, and with the old
                // copy removed.
                SweepAgainStyles.Contains(item.Style)
                && (
                    item.Stop == "publication-evidence-verified#1"
                    || item.Stop == "manifest-write#1"
                    || item.Stop == "publication-manifest-committed#1"
                    || item.Stop == "move-retire#1"
                )
                    ? item.Style + " " + item.Stop
                    : "",
                // Stopped as it wrote the records, and the archived file is open while the system is opened.
                item.Style == SweepReopenLocked
                && (
                    item.Stop == "manifest-write-before-checksum#1"
                    || item.Stop == "manifest-write#1"
                    || item.Stop == "publication-manifest-committed#1"
                )
                    ? item.Style + " " + item.Kind + " " + item.Stop
                    : "",
                // Stopped between the writes of the receipts, and the move of the released file is then changed or cancelled.
                (item.Stop == "receipt-section-written#1" || item.Stop == "receipt-list-before-checksum#1")
                && item.Style.StartsWith("reopen-", StringComparison.Ordinal)
                && SweepAgainStyles.Contains(item.Style)
                    ? item.Style + " " + item.Stop
                    : "",
                // A record made at the old name once the old copy is gone, and once the move has left the local
                // evidence map.
                SweepRecordedStyles.Contains(item.Style)
                && (item.Stop == "move-retire#1" || item.Stop == "move-retire-map-written#1")
                    ? item.Style + " " + item.Stop
                    : "",
                // The second operator asks for the same organize or rename of the released file while the copy of this
                // computer's stopped Commit is at the new name, and the file is still at its old name.
                item.Other == "same"
                && item.Stop == "publication-evidence-verified#1"
                && SweepsAgain(item.Scenario, item.Kind)
                    ? "other same, copy made, " + item.Kind + " " + item.Style
                    : "",
                // The archive that got a _1 name and other bytes is only known by the name kept for it once the system
                // is opened, and the unarchived PDF is copied beside it.
                item.Scenario.Name == "container-changed-taken"
                && item.Kind == "archive-unarchive"
                && item.Stop == "publication-manifest-committed#1"
                && (item.Style == "reopen" || item.Style == "reopen-stopped")
                    ? "unarchived, restored under another name, " + item.Style
                    : "",
                // Try Again on the released file's organize or rename while another file has its new name.
                item.Scenario.Name == "released-taken"
                && item.Style == "retry"
                && item.Kind != "rename-archive"
                && SweepReleasedOrganizes.Concat(SweepReleasedRenames).Contains(item.Kind)
                    ? "retry with the name taken"
                    : "",
                // The old copy is gone and the Commit sent again stopped too.
                item.SecondStop != null
                && item.Stop == "move-retire#1"
                    ? item.Style + " " + item.SecondStop
                    : "",
            };
        var open = new HashSet<string>(cases.SelectMany(features));
        var chosen = new List<SweepCase>();
        while (open.Count > 0)
        {
            SweepCase best = cases.OrderByDescending(item => features(item).Count(open.Contains)).First();
            chosen.Add(best);
            open.ExceptWith(features(best));
        }
        return chosen;
    }

    // sources: the launcher's source folder. Returns true when only the sweep was asked for.
    internal static bool RunShareMoveSweep(string parent, string sources)
    {
        string wanted = Environment.GetEnvironmentVariable("RAPTOR_MOVE_SWEEP") ?? "";
        Match part = Regex.Match(wanted, "^full:([0-9]+)/([0-9]+)(?::([a-z-]+))?$");
        string text = wanted.StartsWith("case:", StringComparison.Ordinal) ? wanted.Substring(5) : null;
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        var timer = Stopwatch.StartNew();
        var failures = new List<string>();
        int count = 0,
            total = 0;
        // The cases hold their locks through every retry, so waiting between retries changes nothing.
        PortableStorage.NetworkRetryDelayForTests = milliseconds => 0;
        try
        {
            SweepBase start = NewSweepBase(parent);
            bool shipped = text == null && !part.Success;
            var cases = new List<SweepCase>();
            foreach (KeyValuePair<SweepScenario, string> pair in shipped ? SweepShippedPairs() : SweepPairs())
                if (
                    (text == null || text.StartsWith(pair.Key.Name + "/" + pair.Value, StringComparison.Ordinal))
                    && (!part.Groups[3].Success || pair.Value == part.Groups[3].Value)
                )
                {
                    cases.AddRange(SweepCases(pair.Key, pair.Value, SweepStops(start, pair.Key, pair.Value)));
                    if (SweepsAgain(pair.Key, pair.Value))
                        cases.AddRange(
                            SweepUnchangedCases(pair.Key, pair.Value, SweepStops(start, pair.Key, pair.Value, true))
                        );
                }
            total = cases.Count;
            SweepListsScan = !shipped;
            foreach (
                SweepCase item in shipped
                    ? SweepShipped(cases)
                    : cases.Where(
                        (item, index) =>
                            text != null
                                ? item.ToString().StartsWith(text, StringComparison.Ordinal)
                                : index % Int32.Parse(part.Groups[2].Value) == Int32.Parse(part.Groups[1].Value) - 1
                    )
            )
            {
                count++;
                SweepLists = !shipped || count % 2 == 1;
                string failure = RunSweepCase(start, item);
                if (failure == null)
                    continue;
                failures.Add(failure);
                Console.WriteLine(failure);
            }
            if (text == null && !part.Groups[3].Success)
                foreach (
                    string stage in Directory
                        .GetFiles(sources, "*.cs")
                        .SelectMany(path =>
                            Regex.Matches(File.ReadAllText(path), "FailAfter\\(\"([^\"]+)\"\\)").Cast<Match>()
                        )
                        .Select(match => match.Groups[1].Value)
                        .Distinct()
                        .Where(stage => start.Reached.Contains(stage) == SweepElsewhere.Contains(stage))
                )
                    failures.Add("The stop point " + stage + " is not listed as the sweep found it.");
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
            SweepLists = SweepListsScan = true;
        }
        Console.WriteLine(
            "File move sweep: "
                + count
                + " of "
                + total
                + " cases in "
                + (timer.ElapsedMilliseconds / 1000)
                + " s, "
                + failures.Count
                + " failed."
        );
        Assert(
            failures.Count == 0,
            "The file move sweep found " + failures.Count + " broken cases; the first is " + failures.FirstOrDefault()
        );
        return wanted != "";
    }
}
