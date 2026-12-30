using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

// An audit append whose try fails after it wrote something. A retry must neither add a second copy nor write after half
// a line, the last failed try must not leave half a line behind, and bytes that are not this append's own are never
// removed. The faults are made at the steps AuditAppendStepForTests names. The audit entries are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class AuditAppendFixture : IDisposable
    {
        public PortableStorage Storage;
        public string Folder,
            Directory;

        public string Newest
        {
            get { return AuditHistoryFiles(Directory).Last(); }
        }

        public string Anchors
        {
            get { return Path.Combine(Directory, "head-anchors.jsonl"); }
        }

        public void Dispose()
        {
            Storage.Dispose();
        }
    }

    // Three earlier days and, when today is true, one entry of today.
    private static AuditAppendFixture NewAuditAppendFixture(string parent, string name, bool today)
    {
        string folder = Path.Combine(parent, "audit-append-" + name),
            cache = Path.Combine(parent, "audit-append-" + name + "-cache", "mappings.json");
        System.IO.Directory.CreateDirectory(folder);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(cache));
        var fixture = new AuditAppendFixture
        {
            Folder = folder,
            Directory = Path.Combine(folder, "System", "Audit Logs"),
            Storage = new PortableStorage("DOMAIN\\audit-tester", cache),
        };
        WriteTailHistory(fixture.Directory, 3, 2);
        fixture.Storage.Map("audit-append", folder);
        if (today)
            fixture.Storage.AppendAudit("audit-append", "FIRST TODAY");
        return fixture;
    }

    // Runs work with fault called at each step of each append to the anchor log (anchors) or to a daily file, with the
    // number of the try, from 1. The clean-up after the last try opens the file as try 4.
    private static string AuditAppendWith(bool anchors, Action<int, string, FileStream, byte[]> fault, Action work)
    {
        int attempt = 0;
        PortableStorage.AuditAppendStepForTests = (step, stream, bytes) =>
        {
            if (System.Text.Encoding.UTF8.GetString(bytes).Contains("\"anchorHash\"") != anchors)
                return;
            if (step == "open")
                attempt++;
            fault(attempt, step, stream, bytes);
        };
        try
        {
            return RefusalMessage(work);
        }
        finally
        {
            PortableStorage.AuditAppendStepForTests = null;
        }
    }

    private static void WritePartOf(FileStream stream, byte[] bytes, int count)
    {
        stream.Write(bytes, 0, count);
        stream.Flush();
        throw new IOException("There is not enough space on the disk.");
    }

    private static int AuditLinesWith(AuditAppendFixture fixture, string action)
    {
        return AuditHistoryFiles(fixture.Directory)
            .SelectMany(path => File.ReadAllLines(path))
            .Count(line => line.Contains("\"action\":\"" + action + "\""));
    }

    // The whole chain and its anchors verify, and this computer's own checkpoint, saved by the append, describes them:
    // the next append reads nothing again and marks no history as due.
    private static void AssertAuditAppendSound(AuditAppendFixture fixture, string what)
    {
        Dictionary<string, object> newest = LastAuditEntry(fixture.Directory),
            saved = SavedAuditCheckpoint(fixture.Storage, fixture.Directory),
            anchor = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllLines(fixture.Anchors).Last());
        Assert(
            Convert.ToInt64(saved["entries"]) == Convert.ToInt64(newest["sequence"])
                && (string)saved["headHash"] == (string)newest["entryHash"]
                && (string)anchor["headHash"] == (string)newest["entryHash"]
                && (string)saved["anchorHash"] == (string)anchor["anchorHash"]
                && SavedHistoryDue(fixture.Storage, fixture.Directory) == "",
            what + ": the checkpoint and the anchor describe the newest entry."
        );
        string refusal = RefusalMessage(() =>
        {
            fixture.Storage.AppendAudit("audit-append", "AFTER " + what);
            fixture.Storage.VerifyAuditLogs("audit-append");
        });
        Assert(refusal == null, what + ": the next append and the complete check pass, and gave " + refusal);
        Assert(AuditLinesWith(fixture, "AFTER " + what) == 1, what + ": the next line is there once.");
    }

    // A try that wrote part of the lines, in the first line and in a later one; one that wrote all but the last byte;
    // and one that wrote them all and then failed. The next try leaves each line once.
    private static void RunAuditAppendRetryOnce(string parent)
    {
        using (AuditAppendFixture fixture = NewAuditAppendFixture(parent, "once", true))
            foreach (bool anchors in new[] { false, true })
            foreach (string wrote in new[] { "NOTHING", "A LITTLE", "MOST", "ALL BUT THE END", "ALL" })
            {
                string what = (anchors ? "ANCHOR " : "ENTRY ") + wrote;
                string[] actions = Enumerable.Range(1, 40).Select(line => what + " " + line).ToArray();
                string refusal = AuditAppendWith(
                    anchors,
                    (attempt, step, stream, bytes) =>
                    {
                        if (attempt != 1)
                            return;
                        if (step == "write" && wrote != "ALL")
                            WritePartOf(
                                stream,
                                bytes,
                                wrote == "NOTHING" ? 0
                                    : wrote == "A LITTLE" ? 25
                                    : wrote == "MOST" ? bytes.Length * 2 / 3
                                    : bytes.Length - 1
                            );
                        if (step == "written")
                            throw new IOException("The network name is no longer available.");
                    },
                    () => fixture.Storage.AppendAuditBatch("audit-append", actions)
                );
                Assert(refusal == null, what + ": the retry succeeds, and gave " + refusal);
                Assert(
                    actions.All(action => AuditLinesWith(fixture, action) == 1),
                    what + ": each line is in the log once."
                );
                AssertAuditAppendSound(fixture, what);
            }
    }

    // All three tries fail. What they left is taken out again, so the files are as they were, the action is refused with
    // the file error, and the next append goes on. When the last try did write everything, the action succeeded.
    private static void RunAuditAppendAllTriesFail(string parent)
    {
        using (AuditAppendFixture fixture = NewAuditAppendFixture(parent, "fails", true))
        {
            foreach (bool anchors in new[] { false, true })
            {
                string path = anchors ? fixture.Anchors : fixture.Newest,
                    what = anchors ? "FAILED ANCHOR" : "FAILED ENTRY",
                    checkpoint = AuditCheckpointPath(fixture.Storage, fixture.Directory);
                byte[] before = File.ReadAllBytes(path),
                    saved = File.ReadAllBytes(checkpoint);
                string refusal = AuditAppendWith(
                    anchors,
                    (attempt, step, stream, bytes) =>
                    {
                        if (step == "write")
                            WritePartOf(stream, bytes, 60 * attempt);
                    },
                    () => fixture.Storage.AppendAudit("audit-append", what)
                );
                Assert(
                    refusal == "IOException: There is not enough space on the disk."
                        && File.ReadAllBytes(path).SequenceEqual(before)
                        && File.ReadAllBytes(checkpoint).SequenceEqual(saved),
                    what + ": the file and the checkpoint are as they were, and the action says why: " + refusal
                );
                // After the failed anchor the entry itself is in the log; the next append anchors it.
                Assert(AuditLinesWith(fixture, what) == (anchors ? 1 : 0), what + ": no half line counts.");
                fixture.Storage.AppendAudit("audit-append", what + " GOES ON");
                fixture.Storage.VerifyAuditLogs("audit-append");
                AssertAuditAppendSound(fixture, what);
            }
            string late = AuditAppendWith(
                false,
                (attempt, step, stream, bytes) =>
                {
                    if (step == "write" && attempt < 3)
                        WritePartOf(stream, bytes, 10);
                    if (step == "written")
                        throw new IOException("The network name is no longer available.");
                },
                () => fixture.Storage.AppendAudit("audit-append", "WRITTEN LAST")
            );
            Assert(
                late == null && AuditLinesWith(fixture, "WRITTEN LAST") == 1,
                "A last try that wrote everything and then failed counts as done, and gave " + late
            );
            AssertAuditAppendSound(fixture, "WRITTEN LAST TRY");

            // A refusal of the write that is not retried leaves nothing half written either.
            byte[] whole = File.ReadAllBytes(fixture.Newest);
            string denied = AuditAppendWith(
                false,
                (attempt, step, stream, bytes) =>
                {
                    if (step != "write")
                        return;
                    stream.Write(bytes, 0, 30);
                    stream.Flush();
                    throw new UnauthorizedAccessException("Access is denied.");
                },
                () => fixture.Storage.AppendAudit("audit-append", "DENIED")
            );
            Assert(
                denied == "UnauthorizedAccessException: Access is denied."
                    && File.ReadAllBytes(fixture.Newest).SequenceEqual(whole),
                "A denied write is refused and leaves the file as it was, and gave " + denied
            );
        }

        // The first entry of a day: the file this append made is gone again, because an empty audit file is refused.
        using (AuditAppendFixture fixture = NewAuditAppendFixture(parent, "new-day", false))
        {
            string[] files = AuditHistoryFiles(fixture.Directory);
            string refusal = AuditAppendWith(
                false,
                (attempt, step, stream, bytes) =>
                {
                    if (step == "write")
                        WritePartOf(stream, bytes, attempt == 3 ? 0 : 40);
                },
                () => fixture.Storage.AppendAudit("audit-append", "FIRST OF THE DAY")
            );
            Assert(
                refusal == "IOException: There is not enough space on the disk."
                    && AuditHistoryFiles(fixture.Directory).SequenceEqual(files),
                "A failed first entry of a day leaves no empty audit file, and gave " + refusal
            );
            fixture.Storage.AppendAudit("audit-append", "FIRST OF THE DAY");
            AssertAuditAppendSound(fixture, "NEW DAY");
        }
    }

    // The file is not what the append left: another computer added an entry between two tries (it can only when the
    // audit lock was lost), or the file was replaced, cut or removed. The append stops and changes nothing.
    private static void RunAuditAppendForeignBytes(string parent)
    {
        foreach (
            string change in new[]
            {
                "added before the first try",
                "added after nothing",
                "added after a part",
                "added after all",
                "replaced by a longer file",
                "replaced by a shorter file",
                "removed",
            }
        )
            using (AuditAppendFixture fixture = NewAuditAppendFixture(parent, change.Replace(' ', '-'), true))
            {
                string path = fixture.Newest,
                    refusal;
                byte[] found = null;
                refusal = AuditAppendWith(
                    false,
                    (attempt, step, stream, bytes) =>
                    {
                        if (step == "write" && attempt == 1)
                            WritePartOf(
                                stream,
                                bytes,
                                change == "added after all" ? bytes.Length
                                    : change == "added after nothing" ? 0
                                    : 50
                            );
                        if (step != "open" || attempt != (change == "added before the first try" ? 1 : 2))
                            return;
                        if (change == "added after a part")
                            File.AppendAllText(path, "{\"synthetic\":\"line\"}\n");
                        else if (change.StartsWith("added", StringComparison.Ordinal))
                            WriteAuditElsewhere(fixture.Directory, "FROM ANOTHER COMPUTER");
                        else if (change == "removed")
                            File.Delete(path);
                        else
                            File.WriteAllText(path, new string('x', change.Contains("longer") ? 3000 : 20) + "\n");
                        found = File.Exists(path) ? File.ReadAllBytes(path) : null;
                    },
                    () => fixture.Storage.AppendAudit("audit-append", "NOT CONFIRMED")
                );
                Assert(
                    change == "removed"
                        ? refusal != null
                            && refusal.StartsWith("FileNotFoundException: ", StringComparison.Ordinal)
                            && !File.Exists(path)
                        : refusal
                            == "InvalidDataException: "
                                + Path.GetFileName(path)
                                + " was changed while an audit entry was being written to it, so the entry could not be confirmed. Nothing was removed from the file. Verify the audit log before you try again."
                            && File.ReadAllBytes(path).SequenceEqual(found),
                    change + ": the append stops and leaves the file as it found it, and gave " + refusal
                );
                if (change == "added before the first try" || change == "added after nothing")
                {
                    fixture.Storage.AppendAudit("audit-append", "TRIED AGAIN");
                    fixture.Storage.VerifyAuditLogs("audit-append");
                    Assert(
                        AuditLinesWith(fixture, "FROM ANOTHER COMPUTER") == 1
                            && AuditLinesWith(fixture, "NOT CONFIRMED") == 0
                            && AuditLinesWith(fixture, "TRIED AGAIN") == 1,
                        change + ": the other computer's entry stays, and the next append follows it."
                    );
                }
            }
    }

    // The first try never opened the file, and the audit lock was lost meanwhile: another computer appended its entry and
    // its anchor, or made the day's file. The length comes from before that, so the append stops, for the anchor log and
    // for a new day's file as well, and the next append goes on from the other computer's entry.
    private static void RunAuditAppendFirstOpenFails(string parent)
    {
        foreach (bool anchors in new[] { true, false })
            using (AuditAppendFixture fixture = NewAuditAppendFixture(parent, "first-open-" + anchors, anchors))
            {
                string path = null;
                byte[] found = null;
                string refusal = AuditAppendWith(
                    anchors,
                    (attempt, step, stream, bytes) =>
                    {
                        if (step == "open" && attempt == 1)
                            throw new IOException("The network name is no longer available.");
                        if (step != "open" || attempt != 2)
                            return;
                        PortableStorage.AuditAppendStepForTests = null;
                        AppendOnAnotherComputer(fixture, "FROM ANOTHER COMPUTER");
                        path = anchors ? fixture.Anchors : fixture.Newest;
                        found = File.ReadAllBytes(path);
                    },
                    () => fixture.Storage.AppendAudit("audit-append", "NOT CONFIRMED")
                );
                Assert(
                    refusal != null
                        && refusal.StartsWith(
                            "InvalidDataException: " + Path.GetFileName(path) + " was changed while",
                            StringComparison.Ordinal
                        )
                        && File.ReadAllBytes(path).SequenceEqual(found),
                    Path.GetFileName(path)
                        + ": the append stops and leaves the other computer's line, and gave "
                        + refusal
                );
                fixture.Storage.AppendAudit("audit-append", "GOES ON");
                fixture.Storage.VerifyAuditLogs("audit-append");
                Assert(
                    AuditLinesWith(fixture, "FROM ANOTHER COMPUTER") == 1
                        && AuditLinesWith(fixture, "NOT CONFIRMED") == (anchors ? 1 : 0)
                        && AuditLinesWith(fixture, "GOES ON") == 1,
                    Path.GetFileName(path) + ": the next append follows the other computer's entry."
                );
                AssertAuditAppendSound(fixture, "FIRST OPEN FAILED");
            }
    }

    // This computer holds the audit lock file, so the other one appends in a copy of the folder, which is copied back.
    private static void AppendOnAnotherComputer(AuditAppendFixture fixture, string action)
    {
        string copy = fixture.Folder + "-elsewhere",
            cache = fixture.Folder + "-elsewhere-cache";
        foreach (string file in Directory.GetFiles(fixture.Folder, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".lock", StringComparison.Ordinal))
                continue;
            string target = copy + file.Substring(fixture.Folder.Length);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(file, target);
        }
        Directory.CreateDirectory(cache);
        using (var other = new PortableStorage("DOMAIN\\operator-two", Path.Combine(cache, "mappings.json")))
        {
            other.Map("audit-append", copy);
            other.AppendAudit("audit-append", action);
        }
        foreach (string file in Directory.GetFiles(Path.Combine(copy, "System", "Audit Logs"), "*.jsonl"))
            File.Copy(file, Path.Combine(fixture.Directory, Path.GetFileName(file)), true);
    }

    // Another computer reads the file (Verify, the Audit Log viewer) from the second try on, until the clean-up has been
    // tried once. The half line of the first try is then still taken out.
    private static void RunAuditAppendReaderHolds(string parent)
    {
        using (AuditAppendFixture fixture = NewAuditAppendFixture(parent, "reader", true))
            foreach (bool anchors in new[] { false, true })
            {
                string path = anchors ? fixture.Anchors : fixture.Newest,
                    what = anchors ? "READ ANCHOR" : "READ ENTRY";
                byte[] before = File.ReadAllBytes(path);
                FileStream reader = null;
                int last = 0;
                string refusal = AuditAppendWith(
                    anchors,
                    (attempt, step, stream, bytes) =>
                    {
                        last = attempt;
                        if (step == "write")
                            WritePartOf(stream, bytes, 60);
                        if (step == "open" && attempt == 2)
                            reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (step == "open" && attempt == 5)
                            reader.Dispose();
                    },
                    () => fixture.Storage.AppendAudit("audit-append", what)
                );
                Assert(
                    refusal != null
                        && refusal.StartsWith("IOException: ", StringComparison.Ordinal)
                        && last == 5
                        && File.ReadAllBytes(path).SequenceEqual(before),
                    what + ": the half line is taken out once the reader is done, and gave " + refusal
                );
                fixture.Storage.AppendAudit("audit-append", what + " GOES ON");
                fixture.Storage.VerifyAuditLogs("audit-append");
                AssertAuditAppendSound(fixture, what);
            }
    }

    // Windows answers a question about a file on a share by its name from a memory some seconds old: the length and time
    // from before another computer's newest entry. The append still goes on from that entry.
    private static void RunAuditAppendOldStat(string parent)
    {
        foreach (string when in new[] { "checkpoint before it", "checkpoint at it", "newer day", "no checkpoint" })
            using (
                AuditAppendFixture fixture = NewAuditAppendFixture(
                    parent,
                    "old-" + when.Replace(' ', '-'),
                    when != "newer day"
                )
            )
            {
                if (when == "newer day")
                {
                    fixture.Storage.VerifyAuditLogs("audit-append");
                    AuditLine earlier = NewestAuditLine(fixture.Directory);
                    AppendAuditLines(
                        fixture.Directory,
                        new[] { NextAuditLine(earlier, DateTime.UtcNow, "DOMAIN\\operator-two", "THEIR FIRST") }
                    );
                }
                else if (when != "checkpoint at it")
                    WriteAuditElsewhere(fixture.Directory, "THEIR FIRST");
                if (when == "no checkpoint")
                    File.Delete(AuditCheckpointPath(fixture.Storage, fixture.Directory));
                string path = fixture.Newest,
                    refusal;
                var old = new FileInfo(path);
                old.Refresh();
                long oldLength = old.Length;
                WriteAuditElsewhere(fixture.Directory, "THEIR SECOND");
                PortableStorage.AuditStatForTests = asked => asked == path ? old : null;
                try
                {
                    refusal = RefusalMessage(() => fixture.Storage.AppendAudit("audit-append", "OURS"));
                }
                finally
                {
                    PortableStorage.AuditStatForTests = null;
                }
                var files = (object[])SavedAuditCheckpoint(fixture.Storage, fixture.Directory)["files"];
                Assert(
                    refusal == null
                        && old.Length == oldLength
                        && Convert.ToInt64(((Dictionary<string, object>)files.Last())["length"])
                            == new FileInfo(path).Length
                        && AuditLinesWith(fixture, "THEIR SECOND") == 1
                        && AuditLinesWith(fixture, "OURS") == 1,
                    "An old length (" + when + ") does not stop the append, and gave " + refusal
                );
                refusal = RefusalMessage(() => fixture.Storage.VerifyAuditLogs("audit-append"));
                Assert(refusal == null, "The complete check after an old length (" + when + ") gave " + refusal);
                AssertAuditAppendSound(fixture, "OLD LENGTH");
            }
        RunAuditReadOldStat(parent);
    }

    // The same old answer for the last-logon read, and for the background check of the history after a complete check
    // that read the newer entry.
    private static void RunAuditReadOldStat(string parent)
    {
        foreach (bool history in new[] { false, true })
            using (AuditAppendFixture fixture = NewAuditAppendFixture(parent, "old-read-" + history, true))
            {
                fixture.Storage.VerifyAuditLogs("audit-append");
                string path = fixture.Newest;
                var old = new FileInfo(path);
                old.Refresh();
                // The other computer adds its anchor as well.
                using (
                    var other = new PortableStorage(
                        "DOMAIN\\operator-two",
                        Path.Combine(parent, "audit-append-old-read-other-" + history, "mappings.json")
                    )
                )
                {
                    other.Map("audit-append", fixture.Folder);
                    other.AppendAudit("audit-append", "THEIR ENTRY");
                }
                if (history)
                    fixture.Storage.VerifyAuditLogs("audit-append");
                PortableStorage.AuditStatForTests = asked => asked == path ? old : null;
                string refusal;
                try
                {
                    refusal = RefusalMessage(() =>
                    {
                        if (history)
                            InvokePrivate(
                                fixture.Storage,
                                "ReadAuditHistory",
                                Activator.CreateInstance(
                                    typeof(PortableStorage).GetNestedType("DeferredStartChecks", BindingFlags.NonPublic)
                                ),
                                fixture.Directory,
                                InvokePrivate(fixture.Storage, "LoadAuditCheckpoint", fixture.Directory)
                            );
                        else
                            fixture.Storage.ReadLastLogon("audit-append");
                    });
                }
                finally
                {
                    PortableStorage.AuditStatForTests = null;
                }
                Assert(refusal == null, "An old length makes a healthy log look damaged (" + history + "): " + refusal);
            }
    }

    // The background Commit's line, whose append is asked for again after a stop.
    private static void RunAuditAppendJobLine(string parent)
    {
        using (AuditAppendFixture fixture = NewAuditAppendFixture(parent, "job", true))
        {
            string[] from = { DateTime.UtcNow.ToString("o") };
            foreach (int part in new[] { 40, -1 })
            {
                string job = part < 0 ? "aaaa2222333344445555666677778888" : "bbbb2222333344445555666677778888",
                    line = "COMMIT LOCAL WORKSPACE: synthetic; job " + job;
                Func<bool> append = () => fixture.Storage.AppendAuditBatchIfAbsent(job, "audit-append", from, line);
                bool appended = false;
                string refusal = AuditAppendWith(
                    false,
                    (attempt, step, stream, bytes) =>
                    {
                        if (step == "write" && (part < 0 ? attempt == 1 : attempt <= 3))
                            WritePartOf(stream, bytes, part < 0 ? bytes.Length : part);
                    },
                    () => appended = append()
                );
                Assert(
                    part < 0 ? refusal == null && appended : refusal != null && AuditLinesWith(fixture, line) == 0,
                    "The job's line is written by the retry, or not at all, and gave " + refusal
                );
                Assert(
                    append() == !appended && !append() && AuditLinesWith(fixture, line) == 1,
                    "The job's next run leaves its line in the log once."
                );
            }
            // The first job's failed run gave the file a new time, so a complete check was due.
            fixture.Storage.VerifyAuditLogs("audit-append");
            AssertAuditAppendSound(fixture, "JOB LINE");
        }
    }

    private static void RunAuditAppendRetry(string parent)
    {
        RunAuditAppendRetryOnce(parent);
        RunAuditAppendAllTriesFail(parent);
        RunAuditAppendForeignBytes(parent);
        RunAuditAppendFirstOpenFails(parent);
        RunAuditAppendReaderHolds(parent);
        RunAuditAppendOldStat(parent);
        RunAuditAppendJobLine(parent);
    }
}
