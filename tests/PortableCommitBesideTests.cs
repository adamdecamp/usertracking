using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// Files of a Commit that are written at the same time (PortableCommitBeside.cs): what overlaps, what a failure, a stop or
// a lost lock of one side leaves, and that every thread has ended by then. All names are synthetic.
internal static partial class PortableStorageTests
{
    private static readonly string[] BesideReceipts = { "receipt section", "receipt list", "receipt checksum" };

    private static void RunCommitBeside(string parent)
    {
        RunBesideTogether(parent);
        RunBesideFailed(parent);
        RunBesideLeaseLost(parent);
        RunBesideStopped(parent);
        RunBesideStopPoints(parent);
        RunBesideDocumentFailed(parent);
        RunBesideJob(parent);
        RunBesideClosing(parent);
    }

    private static string BesideFile(string path)
    {
        string name = Path.GetFileName(path);
        return name.StartsWith("published-", StringComparison.Ordinal)
            ? name.EndsWith(".sha256")
                ? "receipt checksum"
                : name == "published-evidence.json"
                    ? "receipt list"
                    : "receipt section"
            : name.StartsWith("org-", StringComparison.Ordinal)
                ? "section"
                : name.StartsWith("transaction-", StringComparison.Ordinal)
                    ? "journal"
                    : name == "information-system-user-tracker.json"
                        ? "records"
                        : name.StartsWith("catalog-", StringComparison.Ordinal) && !name.StartsWith("catalog-heads")
                            ? "copy"
                            : "other";
    }

    // Runs work and tells begin of every small file just before it is written in the system folder, on its own thread.
    // Answers those files in order. Every thread that wrote one must have ended when work has.
    private static string[] BesideWrites(string shared, Action<string> begin, Action work)
    {
        var files = new List<string>();
        var threads = new HashSet<Thread>();
        string prefix = "write " + Path.GetFullPath(shared) + "\\";
        ShareTouchProbe.TouchForTests = touch =>
        {
            if (!touch.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return;
            string file = BesideFile(touch);
            lock (files)
            {
                files.Add(file);
                threads.Add(Thread.CurrentThread);
            }
            if (begin != null)
                begin(file);
        };
        try
        {
            work();
        }
        finally
        {
            ShareTouchProbe.TouchForTests = null;
            threads.Remove(Thread.CurrentThread);
            Assert(threads.All(thread => !thread.IsAlive), "No thread of the Commit is left behind.");
        }
        return files.ToArray();
    }

    private static Exception BesideError(Action work)
    {
        try
        {
            work();
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    private static string BesideRecords(UploadFixture fixture)
    {
        return File.ReadAllText(GateCatalog(fixture.Shared))
            + File.ReadAllText(GateCatalog(fixture.Shared) + ".sha256");
    }

    private static void AssertBesideWhole(UploadFixture fixture, string name, List<string> tags)
    {
        AssertReceipts(fixture, name, tags.ToArray());
        Assert(
            RecordsJournals(fixture.Shared) == 0
                && fixture.Storage.VerifyLatest(UploadSystem, "system-1").Contains(UploadName(tags.Last())),
            name + ": the records name the last Document and no journal is left."
        );
    }

    private static void RunBesideTogether(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "beside-together");
        try
        {
            object mapGate = typeof(PortableStorage)
                .GetField("mapGate", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(fixture.Storage);
            foreach (bool off in new[] { false, true })
            foreach (string tag in new[] { "One", "Slow", null })
            {
                string name = "Side by side " + (off ? "off " : "") + (tag ?? "records only");
                PortableStorage.CommitSideBySideDisabledForTests = off;
                fixture.User("user-1")["first"] = name;
                SendUserWithDocuments(
                    fixture,
                    "user-1",
                    "MODIFY USER: " + name,
                    tag == null ? new string[0] : new[] { tag + (off ? "Off" : "") }
                );
                byte[] records = fixture.Records();
                var began = new HashSet<string>();
                var seen = new HashSet<string>();
                bool met = true;
                string[] together =
                    tag == null ? new[] { "section", "journal" } : new[] { "receipt section", "section", "journal" };
                var gate = new Barrier(together.Length);
                string answer = null;
                string[] files;
                using (gate)
                    files = BesideWrites(
                        fixture.Shared,
                        file =>
                        {
                            // Each waits for the others: they can only all be there when they overlap.
                            if (!off && together.Contains(file))
                                met &= gate.SignalAndWait(20000);
                            if (tag == "Slow" && file == "receipt list")
                                Thread.Sleep(1500);
                            // Neither helper thread may need the launcher's own lock.
                            if (!off && (file == "receipt list" || file == "section"))
                            {
                                var locked = new ManualResetEvent(false);
                                var holder = new Thread(() =>
                                {
                                    lock (mapGate)
                                    {
                                        locked.Set();
                                        Thread.Sleep(200);
                                    }
                                });
                                holder.Start();
                                locked.WaitOne();
                            }
                        },
                        () => answer = fixture.Storage.PublishForSession(UploadSystem, records, "e2e-session")
                    );
                Assert(met, name + ": the files that do not depend on each other are written at the same time.");
                string[] before =
                    tag == null
                        ? new[] { "section", "journal", "copy" }
                        : BesideReceipts.Concat(new[] { "section", "journal", "copy" }).ToArray();
                string order = String.Join(", ", files);
                Assert(
                    // The copy of the records in use is there since the Commit before, so it is not written again.
                    files
                        .Take(before.Length - 1)
                        .OrderBy(file => file)
                        .SequenceEqual(before.Where(file => file != "copy").OrderBy(file => file))
                        && files[before.Length - 1] == "records"
                        && files
                            .Where(BesideReceipts.Contains)
                            .SequenceEqual(tag == null ? new string[0] : BesideReceipts)
                        && (!off || files.Take(before.Length - 1).SequenceEqual(before.Where(file => file != "copy"))),
                    name + ": all of them are there before the records file, each chain in its order. " + order
                );
                string text = (string)((object[])Decode(answer)["commitTimes"])[0];
                System.Text.RegularExpressions.Match times = CommitTimesText.Match(text);
                Assert(times.Success, name + ": the times read as they should. " + text);
                AssertCommitTimesAddUp(times, text);
                Assert(
                    Int32.Parse(times.Groups["files"].Value) == files.Length
                        && (
                            !times.Groups["added"].Success
                            || CommitSeconds(times.Groups["time"].Value) >= CommitSeconds(times.Groups["total"].Value)
                        )
                        && times.Groups["beside"].Success == !off
                        && (off || times.Groups["beside"].Value.Contains("receipts ") == (tag != null))
                        && (off || times.Groups["beside"].Value.Contains("sections ")),
                    name + ": the files of every thread are counted, and the line says what ran together. " + text
                );
                if (!off)
                    foreach (string item in times.Groups["beside"].Value.Split(new[] { ", " }, StringSplitOptions.None))
                        Assert(
                            CommitSeconds(item.Substring(item.LastIndexOf(' ') + 1))
                                <= CommitSeconds(times.Groups["total"].Value) + 0.1,
                            name + ": none of them took longer than the Commit. " + text
                        );
                if (tag == "Slow")
                    Assert(
                        CommitTimesSteps(times)["receipts"] >= 1
                            && (off || CommitSeconds(times.Groups["beside"].Value.Split(' ', ',')[1]) >= 1.5),
                        name + ": the wait for the slower side is told as its step. " + text
                    );
            }
            AssertReceipts(fixture, "Side by side", "One", "Slow", "OneOff", "SlowOff");
        }
        finally
        {
            PortableStorage.CommitSideBySideDisabledForTests = false;
            fixture.Context.StopE2E();
        }
    }

    // One side fails: its own error reaches the caller, the records stay, no journal is left, and the receipts of the
    // Documents are finished when it was another side. The same Commit then works.
    private static void RunBesideFailed(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "beside-failed");
        var tags = new List<string>();
        try
        {
            foreach (string at in BesideReceipts.Concat(new[] { "section", "journal" }))
            foreach (
                Exception thrown in new Exception[]
                {
                    new IOException("Synthetic file error."),
                    new UnauthorizedAccessException("Synthetic refusal."),
                    new InvalidDataException("Synthetic damage."),
                }
            )
            {
                string tag = "F" + tags.Count,
                    name = at + " " + thrown.GetType().Name;
                tags.Add(tag);
                SendUserWithDocuments(fixture, "user-1", "MODIFY USER: " + tag, tag);
                byte[] records = fixture.Records();
                string before = BesideRecords(fixture);
                Exception error = null;
                string[] files = BesideWrites(
                    fixture.Shared,
                    file =>
                    {
                        if (file == at)
                            throw thrown;
                    },
                    () => error = BesideError(() => fixture.Storage.PublishWorkspace(UploadSystem, records))
                );
                Assert(Object.ReferenceEquals(error, thrown), name + ": the error is the one of that side. " + error);
                Assert(
                    BesideRecords(fixture) == before
                        && !files.Contains("records")
                        && RecordsJournals(fixture.Shared) == 0,
                    name + ": the records are the ones of before, without a journal. " + String.Join(", ", files)
                );
                if (!BesideReceipts.Contains(at))
                    AssertReceipts(fixture, name, tags.ToArray());
                fixture.Storage.PublishWorkspace(UploadSystem, records);
                AssertBesideWhole(fixture, name + ", again", tags);
            }
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    // Full Access is lost while two sides write: at the first question after the receipts began, while the section or
    // the list is being written, and at the last question, when everything is there.
    private static void RunBesideLeaseLost(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "beside-lease");
        var tags = new List<string>();
        try
        {
            foreach (string at in new[] { "receipt section", "receipt list", "last", "cancel" })
            {
                string tag = "L" + tags.Count;
                tags.Add(tag);
                SendUserWithDocuments(fixture, "user-1", "MODIFY USER: " + tag, tag);
                byte[] records = fixture.Records();
                string before = BesideRecords(fixture);
                using (var began = new ManualResetEvent(false))
                using (var lost = new ManualResetEvent(false))
                {
                    bool last = at == "last" || at == "cancel";
                    int askedInside = 0;
                    bool journal = false,
                        receipts = false;
                    Func<bool> held = () =>
                    {
                        if (last)
                        {
                            if (at == "cancel" && journal)
                                throw new OperationCanceledException("Synthetic close.");
                            return !journal;
                        }
                        // The question before the receipts is asked once the Document is there.
                        if (
                            !File.Exists(Path.Combine(fixture.Shared, UploadFolder.Replace('/', '\\'), UploadName(tag)))
                        )
                            return true;
                        if (++askedInside == 1)
                            return true;
                        Assert(began.WaitOne(20000), at + ": the receipts are being written.");
                        lost.Set();
                        return false;
                    };
                    Exception error = null;
                    string[] files = BesideWrites(
                        fixture.Shared,
                        file =>
                        {
                            journal |= file == "journal";
                            receipts |= file == "receipt checksum";
                            if (file != at)
                                return;
                            began.Set();
                            lost.WaitOne(20000);
                            Thread.Sleep(300);
                        },
                        () => error = BesideError(() => fixture.Storage.PublishWorkspace(UploadSystem, records, held))
                    );
                    Assert(
                        error != null
                            && (
                                at == "cancel"
                                    ? error is OperationCanceledException
                                    : error.GetType().Name == "PublicationLeaseLostException"
                            ),
                        at + ": the Commit stops because of the lock. " + error
                    );
                    Assert(
                        BesideRecords(fixture) == before
                            && RecordsJournals(fixture.Shared) == 0
                            && !files.Contains("records")
                            && files.Contains("receipt list") == (at != "receipt section")
                            && receipts == (at != "receipt section")
                            && (last || !files.Contains("journal")),
                        at + ": no other list, records or journal follows. " + String.Join(", ", files)
                    );
                }
                fixture.Storage.PublishWorkspace(UploadSystem, records);
                AssertBesideWhole(fixture, at + ", again", tags);
            }
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    private sealed class BesideStop : Exception { }

    // R.A.P.T.O.R. ends while the sides write: every number of finished receipt files (0 to 3), with and without the
    // section, with and without the journal. Each side goes as far as it may before any of them ends. The journal is put
    // back, as a program that ends removes none.
    private static string StopBeside(UploadFixture fixture, byte[] records, int receipts, bool section, bool journal)
    {
        string state = receipts + " receipt files" + (section ? ", section" : "") + (journal ? ", journal" : ""),
            folder = Path.Combine(fixture.Shared, "System", "Storage Transactions"),
            before = BesideRecords(fixture);
        byte[] kept = null;
        string keptPath = null;
        Exception error = null;
        string[] files;
        using (var sectionBegun = new ManualResetEvent(false))
        using (var journalBegun = new ManualResetEvent(false))
        {
            // Two sides can end at once, and the journal goes when both have.
            var keeping = new object();
            Action keep = () =>
            {
                lock (keeping)
                    if (journal && kept == null)
                        WaitUntil(
                            () =>
                            {
                                keptPath = Directory.GetFiles(folder, "transaction-*").SingleOrDefault() ?? keptPath;
                                if (keptPath == null)
                                    return false;
                                byte[] found = File.ReadAllBytes(keptPath);
                                if (Encoding.UTF8.GetString(found).EndsWith("}", StringComparison.Ordinal))
                                    kept = found;
                                return kept != null;
                            },
                            20,
                            state + ": the journal is there"
                        );
            };
            files = BesideWrites(
                fixture.Shared,
                file =>
                {
                    if (file == "section")
                        sectionBegun.Set();
                    if (file == "journal")
                        journalBegun.Set();
                    int at = Array.IndexOf(BesideReceipts, file);
                    if (
                        at >= 0 ? at < receipts
                        : file == "section" ? section
                        : file == "journal" && journal
                    )
                        return;
                    Assert(
                        sectionBegun.WaitOne(20000) && journalBegun.WaitOne(20000),
                        state + ": every side has begun before one of them ends."
                    );
                    if (file != "records")
                        keep();
                    throw new BesideStop();
                },
                () =>
                    error = BesideError(() =>
                        fixture.Storage.PublishWorkspace(
                            UploadSystem,
                            records,
                            () =>
                            {
                                if (journalBegun.WaitOne(0))
                                    keep();
                                return true;
                            }
                        )
                    )
            );
        }
        Assert(error is BesideStop, state + ": the Commit stops. " + error);
        Assert(BesideRecords(fixture) == before, state + ": the records are the ones of before.");
        if (journal)
            File.WriteAllBytes(keptPath, kept);
        Assert(
            RecordsJournals(fixture.Shared) == (journal ? 1 : 0)
                && files.Contains("records") == (receipts == 3 && section && journal)
                && files.Count(BesideReceipts.Contains) == Math.Min(3, receipts + 1),
            state + ": the folder is as that stop leaves it. " + String.Join(", ", files)
        );
        return state;
    }

    private static void RunBesideStopped(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "beside-stopped");
        var tags = new List<string>();
        try
        {
            for (int receipts = 0; receipts <= 3; receipts++)
                foreach (bool section in new[] { false, true })
                foreach (bool journal in new[] { false, true })
                {
                    string tag = "S" + tags.Count;
                    tags.Add(tag);
                    SendUserWithDocuments(fixture, "user-1", "MODIFY USER: " + tag, tag);
                    byte[] records = fixture.Records();
                    string state = StopBeside(fixture, records, receipts, section, journal);
                    fixture.Storage.PublishWorkspace(UploadSystem, records);
                    AssertBesideWhole(fixture, state + ", again", tags);
                }
        }
        finally
        {
            fixture.Context.StopE2E();
        }
        // Another computer takes over instead.
        foreach (int receipts in new[] { 1, 2, 3 })
        {
            fixture = NewUploadFixture(parent, "beside-other-" + receipts);
            try
            {
                SendUserWithDocuments(fixture, "user-1", "MODIFY USER: first", "A");
                fixture.Storage.PublishWorkspace(UploadSystem, fixture.Records());
                SendUserWithDocuments(fixture, "user-1", "MODIFY USER: next", "B");
                string state = StopBeside(fixture, fixture.Records(), receipts, receipts > 1, true);
                DropLeaseLock(fixture.Storage, UploadSystem);
                using (
                    var other = new PortableStorage(
                        "DOMAIN\\other",
                        Path.Combine(parent, "beside-other-" + receipts + "-cache", "m.json")
                    )
                )
                {
                    Assert(
                        other.MapForFullSession(UploadSystem, fixture.Shared, "session-other-0001"),
                        state + ": another computer opens the folder."
                    );
                    Assert(RecordsJournals(fixture.Shared) == 0, state + ": the journal is gone.");
                    other.SaveManifest(UploadSystem, MultiOrganizationDatabase("other@example.mil"));
                    Assert(
                        other.VerifyLatest(UploadSystem, "system-1").Contains("other@example.mil"),
                        state + ": it saves whole records."
                    );
                    other.ReleaseLease(UploadSystem, "session-other-0001");
                }
            }
            finally
            {
                fixture.Context.StopE2E();
            }
        }
    }

    // Every stop point is reached on the thread of the Commit, and no other thread writes then.
    private static void RunBesideStopPoints(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "beside-points");
        try
        {
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: points", "P");
            byte[] records = fixture.Records();
            Thread commit = Thread.CurrentThread;
            var others = new HashSet<Thread>();
            var stages = new List<string>();
            PortableStorage.StageReachedForTests = stage =>
            {
                stages.Add(stage);
                Assert(Thread.CurrentThread == commit, stage + " is reached on the thread of the Commit.");
                lock (others)
                    Assert(others.All(thread => !thread.IsAlive), stage + " is reached after the other threads ended.");
            };
            BesideWrites(
                fixture.Shared,
                file =>
                {
                    lock (others)
                        if (Thread.CurrentThread != commit)
                            others.Add(Thread.CurrentThread);
                    Thread.Sleep(20);
                },
                () => fixture.Storage.PublishWorkspace(UploadSystem, records)
            );
            Assert(
                others.Count == 2
                    && stages.IndexOf("receipt-list-before-checksum") >= 0
                    && stages.IndexOf("receipt-list-before-checksum") < stages.IndexOf("publication-evidence-verified")
                    && stages.IndexOf("publication-evidence-verified") < stages.IndexOf("records-journal"),
                "They come in the order they always had. " + String.Join(", ", stages)
            );
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
            fixture.Context.StopE2E();
        }
    }

    // A Document failed: the receipts are written before the Commit stops, on its own thread, and nothing else is.
    private static void RunBesideDocumentFailed(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "beside-document");
        try
        {
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: two", "D0", "D1");
            byte[] records = fixture.Records();
            string before = BesideRecords(fixture);
            Thread commit = Thread.CurrentThread;
            bool own = true;
            PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
            Exception error = null;
            string[] files = BesideWrites(
                fixture.Shared,
                file => own &= Thread.CurrentThread == commit,
                () => error = BesideError(() => fixture.Storage.PublishWorkspace(UploadSystem, records))
            );
            Assert(
                error != null
                    && error.Message.Contains("evidence Commit action(s) failed")
                    && own
                    && files.SequenceEqual(BesideReceipts)
                    && BesideRecords(fixture) == before,
                "A failed Document keeps the order of before. " + error + String.Join(", ", files)
            );
            fixture.Storage.PublishWorkspace(UploadSystem, records);
            AssertBesideWhole(fixture, "After the failed Document", new List<string> { "D0", "D1" });
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
            fixture.Context.StopE2E();
        }
    }

    // The background Commit: a full disk or a failed check on another thread ends the run as it always did.
    private static void RunBesideJob(string parent)
    {
        foreach (string at in new[] { "receipt list", "section" })
        {
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(parent, "beside-job-" + at.Replace(" ", "-"), out storage);
            using (storage)
            {
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                PortableStorage.CommitJobRunResult run = null;
                BesideWrites(
                    fixture.Shared,
                    file =>
                    {
                        if (file == at)
                            throw new IOException("Synthetic full disk.", unchecked((int)0x80070070));
                    },
                    () => run = RunCommitJobWith(storage, fixture.SystemId, 0)
                );
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && run.Message.StartsWith("Not enough disk space.", StringComparison.Ordinal),
                    at + ": the job pauses for a full disk. " + run.Outcome + " " + run.Message
                );
                run = RunCommitJobWith(storage, fixture.SystemId, 60);
                string plain,
                    line = CommitJobAuditLines(storage, fixture.SystemId, job.JobId).Single();
                Assert(
                    run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && CommitTimesOf(line, out plain).Groups["beside"].Success
                        && RecordsJournals(fixture.Shared) == 0,
                    at + ": the next run completes, and its line says what ran together. " + run.Message + line
                );
            }
        }
    }

    // R.A.P.T.O.R. is closed while the list of added files is written: the job pauses before the records file, no thread
    // goes on, and the next start finishes the Commit.
    private static void RunBesideClosing(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "beside-closing", out storage);
        using (storage)
        using (var began = new ManualResetEvent(false))
        {
            string before = CommitJobManifestHash(fixture);
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            CommitJobStartupEntry entry = TestStartupEntry("beside-closing");
            var runner = new CommitJobRunner(storage)
            {
                Options = () => CommitJobOptions(CommitJobClock),
                Startup = entry,
            };
            try
            {
                string[] files = BesideWrites(
                    fixture.Shared,
                    file =>
                    {
                        if (file != "receipt list")
                            return;
                        began.Set();
                        Thread.Sleep(1500);
                    },
                    () =>
                    {
                        Assert(
                            runner.Start(fixture.SystemId, job.JobId, job.MappedPath, false, CommitJobPageSession),
                            "The runner starts the job."
                        );
                        Assert(began.WaitOne(60000), "The list is being written.");
                        Assert(
                            runner.StopAtCheckpoint(TimeSpan.FromSeconds(30)),
                            "The job stops when R.A.P.T.O.R. is closed."
                        );
                    }
                );
                Assert(
                    files.Contains("receipt checksum")
                        && !files.Contains("records")
                        && RecordsJournals(fixture.Shared) == 0
                        && CommitJobManifestHash(fixture) == before,
                    "The list is finished and the records are the ones of before. " + String.Join(", ", files)
                );
            }
            finally
            {
                entry.Delete();
            }
            Assert(
                RunCommitJobWith(storage, fixture.SystemId, 60).Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && CommitJobManifestHash(fixture) != before,
                "The next start finishes the Commit."
            );
        }
    }
}
