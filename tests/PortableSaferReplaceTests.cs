using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// The records file, its checksum, the list of catalog copies and the list of added files are put in place by a rename
// (AtomicReplace), and a records file that a stop left torn is put back (PutBackTornRecords). All names are synthetic.
internal static partial class PortableStorageTests
{
    private const string SaferRecords = "information-system-user-tracker.json",
        SaferHeads = "catalog-heads.json",
        SaferReceipts = "published-evidence.json";

    private const string SaferPutBack = "RECORDS PUT BACK: ";

    private static readonly string[] SaferFiles = { SaferReceipts, SaferRecords, SaferRecords + ".sha256", SaferHeads };

    private static void RunSaferReplace(string parent)
    {
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        try
        {
            RunSaferReplaceCommits(parent);
            RunSaferReplaceHeld(parent);
            RunSaferReplaceReadOnly(parent);
            RunSaferReplaceStopped(parent);
            RunSaferReplaceErrorText(parent);
            RunTornRecordsPutBack(parent);
            RunTornRecordsLeft(parent);
            RunTornRecordsJob(parent);
            RunTornRecordsAudit(parent);
            RunRecordsTakenOver(parent);
            RunRecordsUndone(parent);
            RunRestoreLate(parent);
            RunRestoreLateStopped(parent);
        }
        finally
        {
            PortableStorage.FenceRenameForTests = null;
            ShareTouchProbe.TouchForTests = null;
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
    }

    private static string[] SaferLeftovers(string shared)
    {
        return Directory.GetFiles(shared, ".isut-*", SearchOption.AllDirectories);
    }

    // Whole Commits with a Document while the rename works, is refused, works although its answer is lost, or says that
    // it worked and did not. The four files are asked for in order, and the Commit is whole each time.
    private static void RunSaferReplaceCommits(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "safer-commit");
        try
        {
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: first", "One");
            AssertAnswered(fixture.Send("POST", "workspace-publish", fixture.Records()), "The first Commit");
            foreach (string how in new[] { "works", "refused", "answer lost", "untrue" })
            {
                fixture.User("user-1")["first"] = "Name " + how;
                SendUserWithDocuments(fixture, "user-1", "MODIFY USER: next", "Safer" + how.Replace(" ", ""));
                byte[] records = fixture.Records();
                var asked = new List<string>();
                int waits = 0;
                PortableStorage.NetworkRetryDelayForTests = milliseconds =>
                {
                    waits++;
                    return 0;
                };
                PortableStorage.FenceRenameForTests = (temporary, path) =>
                {
                    asked.Add(Path.GetFileName(path));
                    if (Path.GetFileName(path) == SaferRecords)
                        Thread.Sleep(400);
                    if (how == "refused")
                        return 5;
                    if (how == "untrue")
                        return 0;
                    int error = PortableStorage.RenameOver(temporary, path);
                    Assert(error == 0, how + ": the rename itself works, error " + error);
                    return how == "works" ? 0 : 64;
                };
                string answer = null;
                string[] touches = UploadTouches(
                    fixture,
                    () => answer = fixture.Send("POST", "workspace-publish", records)
                );
                PortableStorage.FenceRenameForTests = null;
                AssertAnswered(answer, how);
                Assert(
                    asked.SequenceEqual(SaferFiles),
                    how + ": these files are renamed into place, once each: " + String.Join("; ", asked)
                );
                Assert(waits == (how == "untrue" ? 4 : 0), how + ": the Commit waited " + waits + " times.");
                foreach (string name in SaferFiles)
                {
                    int reads = touches.Count(item =>
                        item.StartsWith("read ", StringComparison.Ordinal)
                        && Path.GetFileName(item.Substring(5)) == name
                    );
                    // A Commit reads the other two for its own checks too.
                    Assert(
                        touches.Count(item =>
                            item.StartsWith("write ", StringComparison.Ordinal)
                            && Path.GetFileName(item.Substring(6)) == name
                        ) == 1
                            && (name == SaferRecords || name == SaferReceipts || reads == (how == "works" ? 1 : 2)),
                        how + ": " + name + " is written once and read " + reads + " times."
                    );
                }
                Match times = CommitTimesText.Match((string)((object[])Decode(ResponseBody(answer))["commitTimes"])[0]);
                Assert(
                    times.Success && CommitSeconds(times.Groups["replace"].Value) >= 0.4,
                    how + ": the time of a rename is in the time for replaced files. " + times.Value
                );
                Assert(SaferLeftovers(fixture.Shared).Length == 0, how + ": no temporary file is left.");
                string catalog = GateCatalog(fixture.Shared);
                Assert(
                    File.ReadAllText(catalog + ".sha256").StartsWith(Sha256(File.ReadAllBytes(catalog)))
                        && fixture.Storage.VerifyLatest(UploadSystem, "system-1").Contains("Name " + how),
                    how + ": the records are whole and new."
                );
            }
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    // A program holds the records file. One that lets it be written over all the time: the copy, as before. One that is
    // gone after the first wait, as a virus scanner: the next try renames, so nothing is copied over the file.
    private static void RunSaferReplaceHeld(string parent)
    {
        foreach (bool scanner in new[] { false, true })
        {
            string id = "safer-held-" + (scanner ? "once" : "always"),
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                string catalog = GateCatalog(shared);
                var answers = new List<int>();
                int waits = 0;
                FileStream held = null;
                PortableStorage.StageReachedForTests = stage =>
                {
                    if (stage == "records-journal")
                        held = new FileStream(
                            catalog,
                            FileMode.Open,
                            FileAccess.Read,
                            scanner ? FileShare.Read : FileShare.ReadWrite
                        );
                    if (stage == "manifest-write-before-checksum")
                        held.Dispose();
                };
                PortableStorage.NetworkRetryDelayForTests = milliseconds =>
                {
                    waits++;
                    held.Dispose();
                    return 0;
                };
                PortableStorage.FenceRenameForTests = (temporary, path) =>
                {
                    int error = PortableStorage.RenameOver(temporary, path);
                    if (path == catalog)
                        answers.Add(error);
                    return error;
                };
                try
                {
                    storage.SaveManifest(id, MultiOrganizationDatabase("held@example.mil"));
                }
                finally
                {
                    PortableStorage.StageReachedForTests = null;
                    PortableStorage.FenceRenameForTests = null;
                    held.Dispose();
                }
                Assert(
                    answers.Count == (scanner ? 2 : 1)
                        && answers[0] != 0
                        && (!scanner || answers[1] == 0)
                        && waits == (scanner ? 1 : 0),
                    id + ": renames answered " + String.Join(", ", answers) + ", waits " + waits
                );
                Assert(
                    storage.VerifyLatest(id, "system-1").Contains("held@example.mil")
                        // A copy that was refused half-way keeps the old file it saved first, as before.
                        && SaferLeftovers(shared).Length == (scanner ? 1 : 0)
                        && SaferLeftovers(shared).All(path => path.EndsWith(".previous")),
                    id + ": the save is whole. " + String.Join("; ", SaferLeftovers(shared))
                );
            }
        }
    }

    // A records file marked read-only is refused at once, stays as it is and leaves nothing that stops a later save.
    private static void RunSaferReplaceReadOnly(string parent)
    {
        const string id = "safer-read-only";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string catalog = GateCatalog(shared),
                before = RepairFiles(shared);
            byte[] old = File.ReadAllBytes(catalog);
            int waits = 0;
            PortableStorage.NetworkRetryDelayForTests = milliseconds =>
            {
                waits++;
                return 0;
            };
            File.SetAttributes(catalog, FileAttributes.ReadOnly);
            Exception refused = null;
            try
            {
                storage.SaveManifest(id, MultiOrganizationDatabase("read-only@example.mil"));
            }
            catch (UnauthorizedAccessException error)
            {
                refused = error;
            }
            finally
            {
                File.SetAttributes(catalog, FileAttributes.Normal);
            }
            Assert(
                refused != null
                    && waits == 0
                    && File.ReadAllBytes(catalog).SequenceEqual(old)
                    && RecordsJournals(shared) == 0
                    && SaferLeftovers(shared).Length == 0,
                "A read-only records file is left alone. " + refused + before
            );
            storage.SaveManifest(id, MultiOrganizationDatabase("read-only@example.mil"));
            Assert(storage.VerifyLatest(id, "system-1").Contains("read-only@example.mil"), "Later saves work.");
        }
    }

    // The launcher ends just before or just after the rename of each file: the file is the whole old one or the whole new
    // one, the temporary file that stays disturbs nothing, and the next save finishes or repeats the write.
    private static void RunSaferReplaceStopped(string parent)
    {
        foreach (string name in SaferFiles.Skip(1))
        foreach (bool after in new[] { false, true })
        {
            string id = "safer-stop-" + Array.IndexOf(SaferFiles, name) + (after ? "-after" : "-before"),
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                byte[] old = null,
                    fresh = null,
                    left = null;
                PortableStorage.FenceRenameForTests = (temporary, path) =>
                {
                    if (Path.GetFileName(path) != name)
                        return PortableStorage.RenameOver(temporary, path);
                    old = File.ReadAllBytes(path);
                    fresh = File.ReadAllBytes(temporary);
                    if (after)
                        Assert(PortableStorage.RenameOver(temporary, path) == 0, "The rename itself works.");
                    else
                        File.Copy(temporary, temporary + ".left.tmp");
                    left = File.ReadAllBytes(path);
                    throw new ApplicationException("Synthetic stop.");
                };
                bool stopped = false;
                try
                {
                    storage.SaveManifest(id, MultiOrganizationDatabase("stopped@example.mil"));
                }
                catch (ApplicationException)
                {
                    stopped = true;
                }
                finally
                {
                    PortableStorage.FenceRenameForTests = null;
                }
                Assert(stopped && left.SequenceEqual(after ? fresh : old), id + ": one whole file is there.");
                storage.SaveManifest(id, MultiOrganizationDatabase("stopped@example.mil"));
                Assert(
                    storage.VerifyLatest(id, "system-1").Contains("stopped@example.mil")
                        && RecordsJournals(shared) == 0,
                    id + ": the same save sent again makes the write whole."
                );
                storage.SaveManifest(id, MultiOrganizationDatabase("later@example.mil"));
                Assert(
                    storage.VerifyLatest(id, "system-1").Contains("later@example.mil")
                        && RecordsJournals(shared) == 0
                        && storage
                            .ReadCatalogRecoveryStatus(id)
                            .Contains(Sha256(File.ReadAllBytes(GateCatalog(shared)))),
                    id + ": the next save works."
                );
                Assert(SaferLeftovers(shared).Length == (after ? 0 : 1), id + ": only the file of the stop is left.");
            }
        }
    }

    // The error of a file that cannot be read after its rename names that file.
    private static void RunSaferReplaceErrorText(string parent)
    {
        const string id = "safer-text";
        string shared,
            text = null;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string catalog = GateCatalog(shared);
            FileStream held = null;
            int asked = 0,
                waits = 0;
            PortableStorage.NetworkRetryDelayForTests = milliseconds =>
            {
                waits++;
                return 0;
            };
            PortableStorage.FenceRenameForTests = (temporary, path) =>
            {
                asked++;
                File.Delete(temporary);
                held = held ?? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return 64;
            };
            try
            {
                storage.SaveManifest(id, MultiOrganizationDatabase("text@example.mil"));
            }
            catch (IOException error)
            {
                text = error.Message;
            }
            finally
            {
                PortableStorage.FenceRenameForTests = null;
                held.Dispose();
            }
            // Six waits between the seven tries of the write, five more for the look at the file after it failed.
            Assert(
                asked == 7
                    && waits == 11
                    && text
                        == "Compatible write failed for "
                            + SaferRecords
                            + " during create, replace, or verification after network-aware retries. "
                            + SaferRecords
                            + " could not be read after its rename failed with Windows error 64.",
                "Renames " + asked + ", waits " + waits + ", text: " + text
            );
            // The records file could not be read, so the journal stayed; nothing was written, so it goes now.
            storage.SaveManifest(id, MultiOrganizationDatabase("text@example.mil"));
            Assert(RecordsJournals(shared) == 0, "The next save works.");
        }
    }

    // Leaves what a stop during the copy over the records file leaves. The save's own journal, checksum and copy stay.
    private static void TearRecords(PortableStorage storage, string id, string shared, string kind)
    {
        string catalog = GateCatalog(shared);
        StopRecordsWrite(
            "manifest-write-before-checksum",
            true,
            () =>
            {
                byte[] bytes = File.ReadAllBytes(catalog);
                if (kind == "zeros")
                    Array.Clear(bytes, bytes.Length / 2, bytes.Length - bytes.Length / 2);
                else
                    Array.Resize(ref bytes, kind == "empty" ? 0 : bytes.Length - 1);
                File.WriteAllBytes(catalog, bytes);
            },
            () => storage.SaveManifest(id, MultiOrganizationDatabase("torn@example.mil"))
        );
        Assert(RecordsJournals(shared) == 1, id + ": the journal stays.");
    }

    // The records of before are put back when the system is opened with Full Access again, by the complete check and by
    // the next save, and never without Full Access.
    private static void RunTornRecordsPutBack(string parent)
    {
        foreach (string kind in new[] { "short", "empty", "zeros" })
        foreach (string by in new[] { "open", "check", "save" })
        {
            string id = "torn-" + kind + "-" + by,
                shared;
            using (var viewer = new PortableStorage("DOMAIN\\viewer", Path.Combine(parent, id, "viewer", "m.json")))
            using (var opener = new PortableStorage("DOMAIN\\opener", Path.Combine(parent, id, "opener", "m.json")))
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                string catalog = GateCatalog(shared),
                    before = File.ReadAllText(catalog);
                viewer.Map(id, shared);
                TearRecords(storage, id, shared, kind);
                byte[] torn = File.ReadAllBytes(catalog);
                Action untouched = () =>
                    Assert(
                        File.ReadAllBytes(catalog).SequenceEqual(torn)
                            && RecordsJournals(shared) == 1
                            && LoggedEntries(shared, SaferPutBack).Length == 0,
                        id + ": without Full Access nothing is written."
                    );
                Assert(RepairError(() => viewer.Map(id, shared)) != null, id + ": the folder is not opened.");
                untouched();
                Assert(RepairError(() => viewer.VerifyLatest(id, "system-1")) != null, id + ": the check fails.");
                untouched();
                PortableStorage used = by == "open" ? opener : storage;
                if (by == "open")
                    Assert(opener.MapForFullSession(id, shared, "session-open-0001"), id + ": Full Access is given.");
                else
                {
                    Assert(storage.AcquireLease(id, "session-open-0001"), id + ": Full Access is given.");
                    if (by == "check")
                        Assert(storage.VerifyLatest(id, "system-1").Contains(RepairSecond), id + ": the check passes.");
                    else
                        storage.SaveManifest(id, MultiOrganizationDatabase("after@example.mil"));
                }
                Assert(
                    (by == "save" || File.ReadAllText(catalog) == before)
                        && RecordsJournals(shared) == 0
                        && Directory
                            .GetFiles(Path.Combine(shared, "System", "Database Catalogs"), "damaged-*")
                            .Any(path => File.ReadAllBytes(path).SequenceEqual(torn)),
                    id + ": the records of before are back, and the torn file is kept."
                );
                Assert(
                    used.VerifyLatest(id, "system-1").Contains(by == "save" ? "after@example.mil" : RepairSecond),
                    id + ": the records are whole."
                );
                used.SaveManifest(id, MultiOrganizationDatabase("later@example.mil"));
                Assert(used.VerifyLatest(id, "system-1").Contains("later@example.mil"), id + ": later saves work.");
                AssertPutBackLine(shared, by == "open" ? "DOMAIN\\opener" : "DOMAIN\\" + id, torn);
                used.ReleaseLease(id, "session-open-0001");
            }
        }
    }

    // When one thing is not as such a stop leaves it, nothing is written, also with Full Access.
    private static void RunTornRecordsLeft(string parent)
    {
        foreach (
            string what in new[]
            {
                "whole",
                "checksum",
                "no checksum",
                "copy",
                "no copy",
                "section",
                "no section",
                "two journals",
                "taken over",
            }
        )
        {
            string id = "torn-left-" + what.Replace(" ", "-"),
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                string catalog = GateCatalog(shared),
                    section = RepairSection(shared, "LM"),
                    copy = Path.Combine(
                        shared,
                        "System",
                        "Database Catalogs",
                        "catalog-" + Sha256(File.ReadAllBytes(catalog)) + ".json"
                    );
                Assert(storage.AcquireLease(id, "session-left-0001"), what + ": Full Access is given.");
                TearRecords(storage, id, shared, "short");
                if (what == "whole")
                    File.WriteAllText(catalog, File.ReadAllText(copy).Replace(":", ": "));
                else if (what == "checksum")
                    File.WriteAllText(catalog + ".sha256", new string('0', 64) + "  " + SaferRecords);
                else if (what == "no checksum")
                    File.Delete(catalog + ".sha256");
                else if (what == "copy")
                    File.AppendAllText(copy, " ");
                else if (what == "no copy")
                    File.Delete(copy);
                else if (what == "section")
                    File.AppendAllText(section, " ");
                else if (what == "no section")
                    File.Delete(section);
                else if (what == "two journals")
                {
                    string journal = Directory
                        .GetFiles(Path.Combine(shared, "System", "Storage Transactions"), "transaction-*")
                        .Single();
                    File.Copy(journal, journal.Replace("transaction-", "transaction-0"));
                }
                else
                {
                    Dictionary<string, object> fence = Decode(File.ReadAllText(RecordsFence(shared)));
                    fence["generation"] = Convert.ToInt64(fence["generation"]) + 1;
                    File.WriteAllText(RecordsFence(shared), Json.Serialize(fence));
                }
                string files = RepairFiles(shared);
                int journals = RecordsJournals(shared);
                Assert(
                    RepairError(() => storage.SaveManifest(id, MultiOrganizationDatabase("later@example.mil")))
                        == "An interrupted manifest transaction could not be reconciled safely.",
                    what + ": the save is refused as before."
                );
                Assert(RepairError(() => storage.VerifyLatest(id, "system-1")) != null, what + ": so is the check.");
                Assert(
                    RepairFiles(shared) == files
                        && RecordsJournals(shared) == journals
                        && LoggedEntries(shared, SaferPutBack).Length == 0,
                    what + ": nothing in the folder is changed."
                );
                storage.ReleaseLease(id, "session-left-0001");
            }
        }
    }

    // A background Commit whose launcher stopped while it copied over the records file. The next launcher puts the
    // records of before back and makes the same Commit.
    private static void RunTornRecordsJob(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "torn-job", out storage);
        string catalog = GateCatalog(fixture.Shared),
            before = Sha256(File.ReadAllBytes(catalog));
        byte[] torn;
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage != "manifest-write-before-checksum")
                    return;
                PortableStorage.StageReachedForTests = null;
                File.WriteAllText(catalog, File.ReadAllText(catalog).Substring(0, 80));
                PortableStorage.FailAfterStageForTests = stage;
            };
            PortableStorage.CommitJobRunResult paused = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock)
            );
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused && RecordsJournals(fixture.Shared) == 1,
                "The job stops at the torn records file. " + paused.Outcome + " " + paused.Message
            );
            torn = File.ReadAllBytes(catalog);
        }
        using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            // As the launcher does it before a job, without looking into the folder.
            restarted.MapForCommitJob(fixture.SystemId, fixture.Shared);
            PortableStorage.CommitJobRunResult done = restarted.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(5))
            );
            Assert(
                done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && RecordsJournals(fixture.Shared) == 0
                    && Sha256(File.ReadAllBytes(catalog)) != before
                    && File.ReadAllText(catalog + ".sha256").StartsWith(Sha256(File.ReadAllBytes(catalog))),
                "The next launcher makes the Commit whole. " + done.Outcome + " " + done.Message
            );
            Assert(
                restarted.ReadCatalogRecoveryStatus(fixture.SystemId).Contains(before),
                "The records of before are the earlier records."
            );
            AssertPutBackLine(fixture.Shared, "DOMAIN\\" + fixture.SystemId, torn);
        }
    }

    // One audit line for the put-back, by the operator who held Full Access, with the name of the torn file that is kept.
    private static void AssertPutBackLine(string shared, string person, byte[] torn)
    {
        Dictionary<string, object>[] lines = LoggedEntries(shared, SaferPutBack);
        Assert(
            lines.Length == 1
                && (string)lines[0]["actor"] == person
                && Regex.IsMatch(
                    (string)lines[0]["action"],
                    "^"
                        + Regex.Escape(
                            "RECORDS PUT BACK: a stopped write had left the records file in the system folder damaged. R.A.P.T.O.R. put back the records from before that write; they do not have the changes of that write. The damaged file is kept in System\\Database Catalogs as damaged-"
                                + Sha256(torn).Substring(0, 32)
                                + ".json"
                        )
                        + @" \(done \d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ\); line [0-9a-f]{32}$"
                ),
            shared + ": the put-back has one audit line. " + String.Join("; ", lines.Select(Json.Serialize))
        );
    }

    // The audit log cannot be written when the records are put back: the repair is whole all the same, and the next
    // Commit writes the line, once, also when it had reached the log although the append failed. When it cannot be kept
    // on this computer either, the repair still stands.
    private static void RunTornRecordsAudit(string parent)
    {
        foreach (string how in new[] { "refused", "landed", "not kept" })
        {
            string id = "torn-audit-" + how.Replace(" ", "-"),
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                string catalog = GateCatalog(shared),
                    before = File.ReadAllText(catalog);
                Assert(storage.AcquireLease(id, "session-audit-0001"), how + ": Full Access is given.");
                storage.VerifyLatest(id, "system-1");
                RepairLocalChange(storage, id, RepairSecond, "uncommitted@example.mil");
                TearRecords(storage, id, shared, "short");
                byte[] torn = File.ReadAllBytes(catalog);
                string waiting = (string)InvokePrivate(storage, "ShareMoveAuditPath", storage.LocalWorkspacePath(id));
                int failed = 0;
                FileStream held = null;
                PortableStorage.AuditAppendStepForTests = (step, stream, bytes) =>
                {
                    if (
                        !Encoding.UTF8.GetString(bytes).Contains(SaferPutBack)
                        || step != (how == "landed" ? "written" : "open")
                    )
                        return;
                    failed++;
                    if (how == "not kept" && held == null)
                        held = new FileStream(waiting, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    throw new ApplicationException("Synthetic audit failure.");
                };
                try
                {
                    storage.VerifyLatest(id, "system-1");
                }
                finally
                {
                    PortableStorage.AuditAppendStepForTests = null;
                    if (held != null)
                    {
                        held.Dispose();
                        File.Delete(waiting);
                    }
                }
                Assert(
                    failed == 1
                        && File.ReadAllText(catalog) == before
                        && RecordsJournals(shared) == 0
                        && File.Exists(waiting) == (how != "not kept")
                        && LoggedEntries(shared, SaferPutBack).Length == (how == "landed" ? 1 : 0),
                    how + ": the records are back although the line failed " + failed + " times."
                );
                RepairCommit(storage, id);
                Assert(
                    storage.ReadManifest(id).Contains("uncommitted@example.mil") && !File.Exists(waiting),
                    how + ": the next Commit works."
                );
                if (how == "not kept")
                    Assert(LoggedEntries(shared, SaferPutBack).Length == 0, how + ": there is no line.");
                else
                    AssertPutBackLine(shared, "DOMAIN\\" + id, torn);
                storage.ReleaseLease(id, "session-audit-0001");
            }
        }
    }

    // The computer that writes the records sleeps or loses its link part-way. Another one opens the folder with Full
    // Access, which puts the old records back or finishes the write, and saves. Then the first one wakes and goes on:
    // it must stop and leave the records of the other one alone.
    private static void RunRecordsTakenOver(string parent)
    {
        foreach (
            string when in new[]
            {
                // Between two tries of the records file, which is torn or still the old one.
                "torn save",
                "torn restore",
                "torn earlier",
                "whole save",
                // Between two tries of a file that comes after it.
                "checksum save",
                "checksum restore",
                "checksum earlier",
                "heads save",
                "heads restore",
                "heads earlier",
                // The write that puts torn records back, and the one that finishes the write of another launcher run.
                "torn putback",
                "checksum finish",
                // While the rename hangs, which is then refused, and before a copy over the file would be made.
                "hang save",
                // While a copy over the file is read back, before the old file would be put back.
                "copy save",
                // After the last file, before old sections are removed.
                "late save",
                "late restore",
                "late earlier",
            }
        )
        {
            string id = "taken-over-" + when.Replace(" ", "-"),
                point = when.Split(' ')[0],
                shared;
            using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id, "other", "m.json")))
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                Assert(storage.AcquireLease(id, "session-first-0001"), when + ": Full Access is given.");
                string catalog = GateCatalog(shared),
                    backup = RepairBackups(storage, id).Last(),
                    target = point == "checksum" ? catalog + ".sha256"
                    : point == "heads" ? Path.Combine(shared, "System", "Database Catalogs", SaferHeads)
                    : catalog;
                if (when.EndsWith("putback"))
                    TearRecords(storage, id, shared, "short");
                else if (when.EndsWith("finish"))
                    StopRecordsWrite(
                        "manifest-write-before-checksum",
                        true,
                        () => { },
                        () => storage.SaveManifest(id, MultiOrganizationDatabase("stopped@example.mil"))
                    );
                bool begun = false,
                    slept = false;
                int reads = 0;
                FileStream held = null;
                Action sleep = () =>
                {
                    slept = true;
                    if (held != null)
                        held.Dispose();
                    DropLeaseLock(storage, id);
                    Assert(other.MapForFullSession(id, shared, "session-other-0001"), when + ": the other one opens.");
                    other.SaveManifest(id, MultiOrganizationDatabase("other@example.mil"));
                };
                PortableStorage.FenceRenameForTests = (temporary, path) =>
                {
                    if (path != target || begun || point == "late")
                        return PortableStorage.RenameOver(temporary, path);
                    begun = true;
                    if (point == "hang")
                        sleep();
                    if (point == "hang" || point == "copy")
                    {
                        // Refuses the rename and File.Replace, not the copy.
                        held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        return 5;
                    }
                    if (point == "torn")
                        File.WriteAllBytes(path, File.ReadAllBytes(temporary).Take(200).ToArray());
                    File.Delete(temporary);
                    held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    return 64;
                };
                PortableStorage.NetworkRetryDelayForTests = milliseconds =>
                {
                    if (begun && !slept)
                        sleep();
                    return 0;
                };
                ShareTouchProbe.TouchForTests = touch =>
                {
                    if (slept)
                        return;
                    // The first read is that of the refused rename, the second that of the copy.
                    if (point == "copy" && begun && touch == "read " + catalog && ++reads == 2)
                        sleep();
                    if (point == "late" && touch.StartsWith("write ") && touch.EndsWith(SaferHeads + ".sha256"))
                        sleep();
                };
                string text = null;
                try
                {
                    if (when.EndsWith("restore"))
                        storage.Restore(id, "system-1", backup);
                    else if (when.EndsWith("earlier"))
                        storage.RestorePreviousCatalog(id);
                    else
                        storage.SaveManifest(id, MultiOrganizationDatabase("first@example.mil"));
                }
                catch (IOException error)
                {
                    text = error.Message;
                }
                finally
                {
                    PortableStorage.FenceRenameForTests = null;
                    ShareTouchProbe.TouchForTests = null;
                    if (held != null)
                        held.Dispose();
                }
                // The late one had written all its records before the other one saved, so its answer is true.
                Assert(
                    slept
                        && text
                            == (
                                point == "late"
                                    ? null
                                    : "This write of the records stopped and was not tried again, because another R.A.P.T.O.R. with Full Access has finished or undone it since. Open the information system again to see which records are in the system folder."
                            ),
                    when + ": the first one stops. " + text
                );
                Assert(
                    File.ReadAllText(catalog + ".sha256").StartsWith(Sha256(File.ReadAllBytes(catalog)))
                        && RecordsJournals(shared) == 0
                        && other.VerifyLatest(id, "system-1").Contains("other@example.mil"),
                    when + ": the records of the other one are whole."
                );
                Assert(
                    point == "late" || other.ReadCatalogRecoveryStatus(id).Contains(Sha256(File.ReadAllBytes(catalog))),
                    when + ": so is its list of catalog copies."
                );
                other.SaveManifest(id, MultiOrganizationDatabase("next@example.mil"));
                Assert(
                    other.VerifyLatest(id, "system-1").Contains("next@example.mil")
                        && other.ReadCatalogRecoveryStatus(id).Contains(Sha256(File.ReadAllBytes(catalog))),
                    when + ": its later saves work."
                );
                other.ReleaseLease(id, "session-other-0001");
            }
        }
    }

    private static void SaferWrite(PortableStorage storage, string id, string by, string backup)
    {
        if (by == "restore")
            storage.Restore(id, "system-1", backup);
        else if (by == "earlier")
            storage.RestorePreviousCatalog(id);
        else
            storage.SaveManifest(id, MultiOrganizationDatabase("first@example.mil"));
    }

    // The computer that writes the records sleeps before the first one is written. Another one opens the folder, which
    // removes the journal, and closes it without a save. The first one wakes and puts its records in place, and its
    // checksum then needs the copy or another try: it is still written, or nobody could open the folder again.
    private static void RunRecordsUndone(string parent)
    {
        foreach (string by in new[] { "save", "restore", "earlier" })
        foreach (bool copy in new[] { true, false })
        {
            string id = "undone-" + by + (copy ? "-copy" : "-try"),
                shared;
            using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id, "other", "m.json")))
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                Assert(storage.AcquireLease(id, "session-first-0001"), id + ": Full Access is given.");
                string checksum = GateCatalog(shared) + ".sha256",
                    backup = RepairBackups(storage, id).Last();
                byte[] old = File.ReadAllBytes(GateCatalog(shared));
                int asked = 0;
                FileStream held = null;
                PortableStorage.StageReachedForTests = stage =>
                {
                    if (stage != (by == "save" ? "records-journal" : "restore-before-write"))
                        return;
                    PortableStorage.StageReachedForTests = null;
                    DropLeaseLock(storage, id);
                    Assert(other.MapForFullSession(id, shared, "session-other-0001"), id + ": the other one opens.");
                    other.ReleaseLease(id, "session-other-0001");
                    Assert(RecordsJournals(shared) == 0, id + ": the journal is gone.");
                };
                PortableStorage.FenceRenameForTests = (temporary, path) =>
                {
                    if (path != checksum || asked++ > 0)
                        return PortableStorage.RenameOver(temporary, path);
                    held = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        copy ? FileShare.ReadWrite : FileShare.None
                    );
                    if (copy)
                        return PortableStorage.RenameOver(temporary, path);
                    File.Delete(temporary);
                    return 64;
                };
                PortableStorage.NetworkRetryDelayForTests = milliseconds =>
                {
                    if (held != null)
                        held.Dispose();
                    return 0;
                };
                try
                {
                    SaferWrite(storage, id, by, backup);
                }
                finally
                {
                    PortableStorage.StageReachedForTests = null;
                    PortableStorage.FenceRenameForTests = null;
                    if (held != null)
                        held.Dispose();
                }
                byte[] records = File.ReadAllBytes(GateCatalog(shared));
                Assert(
                    asked == (copy ? 1 : 2)
                        && !records.SequenceEqual(old)
                        && File.ReadAllText(checksum).StartsWith(Sha256(records)),
                    id + ": the new records have their checksum. Renames " + asked
                );
                Assert(other.MapForFullSession(id, shared, "session-other-0002"), id + ": the folder opens again.");
                other.VerifyLatest(id, "system-1");
                other.SaveManifest(id, MultiOrganizationDatabase("next@example.mil"));
                Assert(other.VerifyLatest(id, "system-1").Contains("next@example.mil"), id + ": later saves work.");
                other.ReleaseLease(id, "session-other-0002");
            }
        }
    }

    // A restore that sleeps near its end wakes while the computer that took over writes its records: the journal of
    // that write stays, so the write can go on, and a stop in it could be put right.
    private static void RunRestoreLate(string parent)
    {
        foreach (string by in new[] { "restore", "earlier", "earlier again" })
        {
            string id = "restore-late-" + by.Replace(" ", "-"),
                shared;
            using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id, "other", "m.json")))
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            using (var asleep = new ManualResetEvent(false))
            using (var wake = new ManualResetEvent(false))
            {
                Assert(storage.AcquireLease(id, "session-first-0001"), id + ": Full Access is given.");
                string catalog = GateCatalog(shared),
                    backup = RepairBackups(storage, id).Last(),
                    expected = null;
                if (by == "earlier again")
                {
                    StopRecordsWrite(
                        "manifest-write-before-checksum",
                        true,
                        () => { },
                        () => storage.RestorePreviousCatalog(id)
                    );
                    expected = Sha256(File.ReadAllBytes(catalog));
                }
                Exception failed = null;
                int checksums = 0,
                    renames = 0,
                    journals = -1;
                var first = new Thread(() =>
                {
                    try
                    {
                        if (expected != null)
                            storage.RestorePreviousCatalog(id, expected);
                        else
                            SaferWrite(storage, id, by, backup);
                    }
                    catch (Exception error)
                    {
                        failed = error;
                    }
                    asleep.Set();
                });
                ShareTouchProbe.TouchForTests = touch =>
                {
                    if (Thread.CurrentThread != first || !touch.StartsWith("write "))
                        return;
                    // Again: the journal of the stopped restore is finished first, with a checksum of its own.
                    if (
                        expected == null
                            ? touch.EndsWith(SaferHeads + ".sha256")
                            : touch.EndsWith(SaferRecords + ".sha256") && ++checksums == 2
                    )
                    {
                        asleep.Set();
                        wake.WaitOne(60000);
                    }
                };
                try
                {
                    first.Start();
                    Assert(asleep.WaitOne(60000) && first.IsAlive, id + ": the restore sleeps. " + failed);
                    DropLeaseLock(storage, id);
                    Assert(other.MapForFullSession(id, shared, "session-other-0001"), id + ": the other one opens.");
                    PortableStorage.FenceRenameForTests = (temporary, path) =>
                    {
                        if (path != catalog || renames++ > 0)
                            return PortableStorage.RenameOver(temporary, path);
                        wake.Set();
                        Assert(first.Join(60000), id + ": the restore ends.");
                        journals = RecordsJournals(shared);
                        // The rename is refused and the temporary file is gone, so the write asks for its journal.
                        File.Delete(temporary);
                        return 64;
                    };
                    other.SaveManifest(id, MultiOrganizationDatabase("other@example.mil"));
                }
                finally
                {
                    PortableStorage.FenceRenameForTests = null;
                    ShareTouchProbe.TouchForTests = null;
                    wake.Set();
                    first.Join(60000);
                }
                Assert(
                    failed == null && journals == 1 && renames == 2 && RecordsJournals(shared) == 0,
                    id + ": the journal of the other one stays. Journals " + journals + "; " + failed
                );
                Assert(
                    other.VerifyLatest(id, "system-1").Contains("other@example.mil"),
                    id + ": the records of the other one are whole."
                );
                other.ReleaseLease(id, "session-other-0001");
            }
        }
    }

    // A journal that fits nothing stops every opening, and a restore removes it. That is also so when another computer
    // tried to open the folder while the restore slept, which removed the restore's own journal and then was refused.
    private static void RunRestoreLateStopped(string parent)
    {
        foreach (string by in new[] { "restore", "earlier" })
        {
            string id = "restore-stuck-" + by,
                shared;
            using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id, "other", "m.json")))
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                Assert(storage.AcquireLease(id, "session-first-0001"), id + ": Full Access is given.");
                StopRecordsWrite(
                    "records-journal",
                    true,
                    () => { },
                    () => storage.SaveManifest(id, MultiOrganizationDatabase("stuck@example.mil"))
                );
                string path = Directory
                    .GetFiles(Path.Combine(shared, "System", "Storage Transactions"), "transaction-*")
                    .Single();
                Dictionary<string, object> journal = Decode(File.ReadAllText(path));
                journal["sourceHash"] = new string('1', 64);
                journal["destinationHash"] = new string('2', 64);
                File.Delete(path);
                // Looked at after the restore's own journal.
                File.WriteAllText(
                    Path.Combine(Path.GetDirectoryName(path), "transaction-zzz.json"),
                    Json.Serialize(journal)
                );
                string refused = null;
                PortableStorage.StageReachedForTests = stage =>
                {
                    if (stage != "restore-before-write")
                        return;
                    PortableStorage.StageReachedForTests = null;
                    DropLeaseLock(storage, id);
                    refused = RepairError(() => other.MapForFullSession(id, shared, "session-other-0001"));
                    Assert(RecordsJournals(shared) == 1, id + ": the restore's own journal is gone.");
                };
                try
                {
                    SaferWrite(storage, id, by, RepairBackups(storage, id).Last());
                }
                finally
                {
                    PortableStorage.StageReachedForTests = null;
                }
                Assert(refused != null && RecordsJournals(shared) == 0, id + ": no journal is left. " + refused);
                Assert(other.MapForFullSession(id, shared, "session-other-0002"), id + ": the folder opens again.");
                other.SaveManifest(id, MultiOrganizationDatabase("next@example.mil"));
                Assert(other.VerifyLatest(id, "system-1").Contains("next@example.mil"), id + ": later saves work.");
                other.ReleaseLease(id, "session-other-0002");
            }
        }
    }

    // The file server gives up the lock of a computer that it does not hear from.
    private static void DropLeaseLock(PortableStorage storage, string id)
    {
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        object lease = ((IDictionary)typeof(PortableStorage).GetField("heldLeases", fields).GetValue(storage))[id];
        ((FileStream)lease.GetType().GetField("Stream", fields).GetValue(lease)).Dispose();
    }
}
