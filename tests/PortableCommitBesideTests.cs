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

    // Whatever the switch says (CommitSideBySideReleased).
    private static void RunCommitBeside(string parent)
    {
        PortableStorage.CommitSideBySideForTests = true;
        try
        {
            RunBesideTogether(parent);
            RunBesideLocks(parent);
            RunBesideFailed(parent);
            RunBesideOtherSections(parent);
            RunBesideLeaseLost(parent);
            RunBesideLeaseUnknown(parent);
            RunBesideTakenOver(parent);
            RunBesideChecksumAway(parent);
            RunBesideStopped(parent);
            RunBesideStopPoints(parent);
            RunBesideDocumentFailed(parent);
            RunBesideJob(parent);
            RunBesideClosing(parent);
        }
        finally
        {
            PortableStorage.CommitSideBySideForTests = null;
        }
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

    // Runs work and tells begin of every small file just before it is written in the system folder, on its own thread, and
    // read of every one that is about to be read there, which is how each write ends.
    // Answers the written files in order. Every thread that wrote one must have ended when work has.
    private static string[] BesideWrites(string shared, Action<string> begin, Action work, Action<string> read = null)
    {
        var files = new List<string>();
        var threads = new HashSet<Thread>();
        string prefix = "write " + Path.GetFullPath(shared) + "\\",
            reads = "read " + Path.GetFullPath(shared) + "\\";
        ShareTouchProbe.TouchForTests = touch =>
        {
            if (read != null && touch.StartsWith(reads, StringComparison.OrdinalIgnoreCase))
                read(BesideFile(touch));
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

    // Until the thread of the Commit waits for the other threads: for a quarter of a second it does nothing but wait.
    private static void WaitForJoin(Thread commit, string name)
    {
        int waiting = 0;
        WaitUntil(
            () =>
            {
                waiting = (commit.ThreadState & ThreadState.WaitSleepJoin) != 0 ? waiting + 1 : 0;
                return waiting == 5;
            },
            20,
            name + ": the Commit waits for the other threads"
        );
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
            Thread commit = Thread.CurrentThread;
            foreach (bool off in new[] { false, true })
            foreach (string tag in new[] { "One", "Slow", null })
            {
                string name = "Side by side " + (off ? "off " : "") + (tag ?? "records only");
                PortableStorage.CommitSideBySideForTests = !off;
                fixture.User("user-1")["first"] = name;
                SendUserWithDocuments(
                    fixture,
                    "user-1",
                    "MODIFY USER: " + name,
                    tag == null ? new string[0] : new[] { tag + (off ? "Off" : "") }
                );
                byte[] records = fixture.Records();
                bool met = true,
                    listBegun = false;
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
                            if (tag != "Slow" || file != "receipt list")
                                return;
                            // The slow part begins when the Commit has nothing left to do but to wait for it.
                            if (!off)
                                WaitForJoin(commit, name);
                            Thread.Sleep(1500);
                            listBegun = true;
                        },
                        () => answer = fixture.Storage.PublishForSession(UploadSystem, records, "e2e-session"),
                        file =>
                        {
                            if (!listBegun || file != "receipt list")
                                return;
                            listBegun = false;
                            Thread.Sleep(1200);
                        }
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
                // 1.5 s in the write of the list and 1.2 s in its read back.
                if (tag == "Slow")
                    Assert(
                        CommitTimesSteps(times)["receipts"] >= 2.6
                            && (off || CommitSeconds(times.Groups["beside"].Value.Split(' ', ',')[1]) >= 2.6)
                            && CommitSeconds(times.Groups["time"].Value) >= 2.6
                            && CommitSeconds(times.Groups["read"].Value) >= 1.1,
                        name
                            + ": the wait for the slower side is told as its step, and the time of its files is with that "
                            + "of the others. "
                            + text
                    );
            }
            AssertReceipts(fixture, "Side by side", "One", "Slow", "OneOff", "SlowOff");
        }
        finally
        {
            PortableStorage.CommitSideBySideForTests = true;
            fixture.Context.StopE2E();
        }
    }

    // user-2 is of another organization, so a Commit that changes both users writes two sections.
    private static UploadFixture NewTwoSectionFixture(string parent, string name)
    {
        UploadFixture fixture = NewUploadFixture(parent, name);
        SendUserWithDocuments(fixture, "user-2", "ADD USER: second");
        fixture.User("user-2")["organization"] = "LM";
        SendUserWithDocuments(fixture, "user-2", "MODIFY USER: second");
        fixture.Storage.PublishWorkspace(UploadSystem, fixture.Records());
        return fixture;
    }

    private static void ChangeTwoSections(UploadFixture fixture, string name, params string[] tags)
    {
        fixture.User("user-2")["first"] = name;
        fixture.User("user-1")["first"] = name;
        SendUserWithDocuments(fixture, "user-1", "MODIFY USER: " + name, tags);
    }

    // The other threads need no lock of the launcher. The Commit's own thread, which holds RootLock, stands still at the
    // journal, and mapGate is held by this test, from before the first file of each of them until their last one is
    // written.
    private static void RunBesideLocks(string parent)
    {
        UploadFixture fixture = NewTwoSectionFixture(parent, "beside-locks");
        try
        {
            ChangeTwoSections(fixture, "Locks", "K");
            byte[] records = fixture.Records();
            object mapGate = typeof(PortableStorage)
                .GetField("mapGate", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(fixture.Storage);
            Thread commit = Thread.CurrentThread;
            bool finished = false;
            using (var held = new ManualResetEvent(false))
            using (var ended = new CountdownEvent(BesideReceipts.Length + 2))
            {
                string[] files = BesideWrites(
                    fixture.Shared,
                    file =>
                    {
                        if (Thread.CurrentThread != commit)
                            held.WaitOne(60000);
                        if (file != "journal")
                            return;
                        using (var release = new ManualResetEvent(false))
                        {
                            var holder = new Thread(() =>
                            {
                                lock (mapGate)
                                {
                                    held.Set();
                                    release.WaitOne();
                                }
                            });
                            holder.Start();
                            finished = ended.Wait(20000);
                            release.Set();
                            holder.Join();
                        }
                    },
                    () => fixture.Storage.PublishWorkspace(UploadSystem, records),
                    file =>
                    {
                        if (Thread.CurrentThread != commit)
                            ended.Signal();
                    }
                );
                Assert(
                    finished && files.Count(file => file == "section") == 2,
                    "The other threads write all their files without a lock of the launcher. "
                        + String.Join(", ", files)
                );
            }
            AssertBesideWhole(fixture, "Locks", new List<string> { "K" });
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    // The Commit fails while the first of two sections is written: the second one is not begun.
    private static void RunBesideOtherSections(string parent)
    {
        UploadFixture fixture = NewTwoSectionFixture(parent, "beside-sections");
        try
        {
            ChangeTwoSections(fixture, "Sections");
            byte[] records = fixture.Records();
            string before = BesideRecords(fixture);
            Thread commit = Thread.CurrentThread;
            var thrown = new InvalidDataException("Synthetic damage.");
            Exception error = null;
            using (var section = new ManualResetEvent(false))
            using (var failed = new ManualResetEvent(false))
            {
                string[] files = BesideWrites(
                    fixture.Shared,
                    file =>
                    {
                        if (file == "journal")
                        {
                            section.WaitOne(20000);
                            failed.Set();
                            throw thrown;
                        }
                        if (file != "section")
                            return;
                        section.Set();
                        failed.WaitOne(20000);
                        WaitForJoin(commit, "Two sections");
                    },
                    () => error = BesideError(() => fixture.Storage.PublishWorkspace(UploadSystem, records))
                );
                Assert(
                    Object.ReferenceEquals(error, thrown)
                        && files.Count(file => file == "section") == 1
                        && !files.Contains("records")
                        && BesideRecords(fixture) == before
                        && RecordsJournals(fixture.Shared) == 0,
                    "After an error no other section is begun. " + error + String.Join(", ", files)
                );
            }
            fixture.Storage.PublishWorkspace(UploadSystem, records);
            Assert(
                fixture.Storage.VerifyLatest(UploadSystem, "system-1").Contains("\"Sections\""),
                "The same Commit then writes both."
            );
        }
        finally
        {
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
    // the list is being written, and at the last question, when everything is there. The receipts are finished each time.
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
                    bool journal = false;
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
                            && files.Where(BesideReceipts.Contains).SequenceEqual(BesideReceipts)
                            && (last || !files.Contains("journal")),
                        at
                            + ": the receipts are finished, and no records or journal follow. "
                            + String.Join(", ", files)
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

    // The question for Full Access is answered no while the receipt section is written, because the Full Access record
    // cannot be read or because the lock is gone. The list and its checksum are finished, so the next Commit has nothing
    // to repair.
    private static void RunBesideLeaseUnknown(string parent)
    {
        foreach (bool gone in new[] { false, true })
        {
            string name = gone ? "The lock is gone" : "The Full Access record cannot be read";
            UploadFixture fixture = NewUploadFixture(parent, "beside-unknown-" + (gone ? "gone" : "busy"));
            try
            {
                SendUserWithDocuments(fixture, "user-1", "MODIFY USER: first", "U0", "U1");
                fixture.Storage.PublishWorkspace(UploadSystem, fixture.Records());
                SendUserWithDocuments(fixture, "user-1", "MODIFY USER: next", "U2");
                byte[] records = fixture.Records();
                string before = BesideRecords(fixture),
                    placed = Path.Combine(fixture.Shared, UploadFolder.Replace('/', '\\'), UploadName("U2")),
                    fence = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json");
                Thread commit = Thread.CurrentThread;
                Exception error = null;
                using (var began = new ManualResetEvent(false))
                using (var refused = new ManualResetEvent(false))
                {
                    int asked = 0;
                    string[] files = BesideWrites(
                        fixture.Shared,
                        file =>
                        {
                            if (file != "receipt section")
                                return;
                            if (gone)
                                DropLeaseLock(fixture.Storage, UploadSystem);
                            using (gone ? null : new FileStream(fence, FileMode.Open, FileAccess.Read, FileShare.None))
                            {
                                began.Set();
                                refused.WaitOne(60000);
                            }
                            WaitForJoin(commit, name);
                        },
                        () =>
                            error = BesideError(() =>
                                fixture.Storage.PublishWorkspace(
                                    UploadSystem,
                                    records,
                                    () =>
                                    {
                                        // The first question once the Document is there comes before the receipts.
                                        if (File.Exists(placed) && ++asked > 1)
                                            Assert(began.WaitOne(20000), name + ": the receipts are being written.");
                                        bool owns = fixture.Storage.OwnsLease(UploadSystem, "e2e-session");
                                        if (!owns)
                                            refused.Set();
                                        return owns;
                                    }
                                )
                            )
                    );
                    Assert(
                        error != null
                            && error.GetType().Name == "PublicationLeaseLostException"
                            && fixture.Storage.OwnsLease(UploadSystem, "e2e-session") == !gone
                            && BesideRecords(fixture) == before
                            && files.Where(BesideReceipts.Contains).SequenceEqual(BesideReceipts)
                            && !files.Contains("records"),
                        name + ": the Commit stops, and the receipts are finished. " + error + String.Join(", ", files)
                    );
                }
                string answer = fixture.Storage.PublishWorkspace(UploadSystem, records);
                Assert(!answer.Contains(ReceiptWarning), name + ": the next Commit finds a list that fits. " + answer);
                AssertBesideWhole(fixture, name + ", again", new List<string> { "U0", "U1", "U2" });
            }
            finally
            {
                fixture.Context.StopE2E();
            }
        }
    }

    // While the Commit waits for the last file of the receipts, this computer loses its lock, and another one opens the
    // folder with Full Access and saves. Its records stay: a background Commit asks for Full Access after the wait, and a
    // foreground Commit finds its journal gone. The same when the records of the Commit are those in the system folder,
    // and only a Document waited: the local copy must not take the other records for its own.
    private static void RunBesideTakenOver(string parent)
    {
        foreach (bool background in new[] { false, true })
        foreach (bool unchanged in new[] { false, true })
        {
            string name = (background ? "background" : "foreground") + (unchanged ? "-same" : "-new");
            UploadFixture fixture = NewUploadFixture(parent, "beside-taken-" + name);
            try
            {
                SendUserWithDocuments(fixture, "user-1", "MODIFY USER: first", "A");
                fixture.Storage.PublishWorkspace(UploadSystem, fixture.Records());
                if (unchanged)
                {
                    string document = UploadName("B");
                    AssertAnswered(
                        fixture.Send(
                            "POST",
                            "evidence?organization=GOV&kind=DoD%20Cyber%20Cert&filename=" + document,
                            EvidenceZip(document.Substring(0, document.Length - 4), TaggedPdf("taken over " + name))
                        ),
                        name + ": storing the Document"
                    );
                }
                else
                    SendUserWithDocuments(fixture, "user-1", "MODIFY USER: next", "B");
                byte[] records = fixture.Records();
                Func<string> local = () =>
                    (string)Decode(fixture.Storage.LocalWorkspaceInfo(UploadSystem))["baseSharedSha256"];
                string localBefore = local(),
                    others = null;
                Thread commit = Thread.CurrentThread;
                Exception error = null;
                string[] files = BesideWrites(
                    fixture.Shared,
                    file =>
                    {
                        if (file != "receipt checksum" || others != null)
                            return;
                        WaitForJoin(commit, name);
                        Action<string> told = ShareTouchProbe.TouchForTests;
                        ShareTouchProbe.TouchForTests = null;
                        DropLeaseLock(fixture.Storage, UploadSystem);
                        using (
                            var other = new PortableStorage(
                                "DOMAIN\\other",
                                Path.Combine(parent, "beside-taken-" + name + "-cache", "m.json")
                            )
                        )
                        {
                            Assert(
                                other.MapForFullSession(UploadSystem, fixture.Shared, "session-other-0001"),
                                name + ": another computer opens the folder."
                            );
                            other.SaveManifest(UploadSystem, MultiOrganizationDatabase("other@example.mil"));
                            other.ReleaseLease(UploadSystem, "session-other-0001");
                        }
                        others = BesideRecords(fixture);
                        ShareTouchProbe.TouchForTests = told;
                    },
                    () =>
                        error = BesideError(() =>
                            fixture.Storage.PublishWorkspace(
                                UploadSystem,
                                records,
                                background
                                    ? () => fixture.Storage.OwnsLease(UploadSystem, "e2e-session")
                                    : (Func<bool>)null
                            )
                        )
                );
                Assert(
                    error != null
                        && (
                            background ? error.GetType().Name == "PublicationLeaseLostException"
                            : unchanged ? error.Message.Contains("changed during this session")
                            : error.GetType().Name == "WriteSettledException"
                        ),
                    name + ": the Commit stops. " + error
                );
                Assert(
                    others != null
                        && BesideRecords(fixture) == others
                        && !files.Contains("records")
                        && files.Contains("journal") == !unchanged
                        && RecordsJournals(fixture.Shared) == 0
                        && local() == localBefore,
                    name + ": the records of the other computer stay. " + String.Join(", ", files)
                );
                fixture.User("user-1")["last"] = "Later";
                error = BesideError(() => fixture.Storage.PublishWorkspace(UploadSystem, fixture.Records()));
                Assert(
                    error != null
                        && error.Message.Contains("changed during this session")
                        && BesideRecords(fixture) == others,
                    name + ": the next Commit does not write over them either. " + error
                );
            }
            finally
            {
                fixture.Context.StopE2E();
            }
        }
    }

    // A foreground Commit of a Document alone: after the wait the checksum of the records file is not found, as when the
    // system folder does not answer for a moment. It is there again at the third look, or it never comes, or another one
    // comes. Only the last is told as records that changed.
    private static void RunBesideChecksumAway(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "beside-away");
        Func<int, int> delays = PortableStorage.NetworkRetryDelayForTests;
        string checksum = GateCatalog(fixture.Shared) + ".sha256",
            away = Path.Combine(parent, "beside-away-checksum.txt");
        var tags = new List<string> { "A0" };
        try
        {
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: first", "A0");
            fixture.Storage.PublishWorkspace(UploadSystem, fixture.Records());
            Thread commit = Thread.CurrentThread;
            foreach (string then in new[] { "back", "never", "other" })
            {
                string tag = "A" + tags.Count,
                    document = UploadName(tag),
                    before = BesideRecords(fixture);
                tags.Add(tag);
                AssertAnswered(
                    fixture.Send(
                        "POST",
                        "evidence?organization=GOV&kind=DoD%20Cyber%20Cert&filename=" + document,
                        EvidenceZip(document.Substring(0, document.Length - 4), TaggedPdf("checksum away " + then))
                    ),
                    then + ": storing the Document"
                );
                byte[] records = fixture.Records();
                int looks = 0;
                PortableStorage.NetworkRetryDelayForTests = delay =>
                {
                    if (Thread.CurrentThread != commit || !File.Exists(away) || ++looks != 2 || then == "never")
                        return delays == null ? delay / 50 : delays(delay);
                    if (then == "back")
                        File.Move(away, checksum);
                    else
                        File.WriteAllText(
                            checksum,
                            new string('a', 64) + "  " + Path.GetFileName(GateCatalog(fixture.Shared)) + "\r\n"
                        );
                    return 0;
                };
                string answer = null;
                Exception error = null;
                string[] files = BesideWrites(
                    fixture.Shared,
                    file =>
                    {
                        if (file != "receipt checksum")
                            return;
                        WaitForJoin(commit, then);
                        File.Move(checksum, away);
                    },
                    () => error = BesideError(() => answer = fixture.Storage.PublishWorkspace(UploadSystem, records))
                );
                PortableStorage.NetworkRetryDelayForTests = delays;
                if (File.Exists(away))
                {
                    File.Delete(checksum);
                    File.Move(away, checksum);
                }
                Assert(
                    looks >= 2
                        && !files.Contains("records")
                        && BesideRecords(fixture) == before
                        && (
                            then == "back" ? error == null && answer.Contains("\"unchanged\":true")
                            : then == "never"
                                ? error is IOException && error.Message.Contains("cannot be found right now")
                            : error is InvalidDataException && error.Message.Contains("changed during this session")
                        ),
                    then + ": the Commit asks again, and tells what it found. " + looks + " " + error + answer
                );
                if (then != "back")
                    fixture.Storage.PublishWorkspace(UploadSystem, records);
                AssertReceipts(fixture, then, tags.ToArray());
            }
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delays;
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
                    && stages.IndexOf("receipt-section-written") >= 0
                    && stages.IndexOf("receipt-section-written") < stages.IndexOf("receipt-list-before-checksum")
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
