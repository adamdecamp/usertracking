using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

// The Full Access record is put in place by one rename (PortableLeaseFenceRename.cs), with the way every other write
// uses as the fallback. All names and folders are synthetic.
internal static partial class PortableStorageTests
{
    private const string RenameSystem = "fence-rename";
    private const string RenameSession = "fence-rename-session";

    private sealed class FenceRenameFixture
    {
        public string Shared;
        public string Fence;
        public PortableStorage Storage;

        public Dictionary<string, object> Acquire()
        {
            return LeaseTimesAnswer(Storage.LeaseAcquireJson(RenameSystem, RenameSession, null, null));
        }

        public void Release()
        {
            Storage.ReleaseLease(RenameSystem, RenameSession);
        }

        public string[] Leftovers()
        {
            return Directory.GetFiles(Shared, ".isut-*", SearchOption.AllDirectories);
        }
    }

    // A record is whole when it parses and names a session; the generation is answered.
    private static long WholeFence(string text, string context)
    {
        try
        {
            var record = (Dictionary<string, object>)Json.DeserializeObject(text);
            Assert(!String.IsNullOrEmpty((string)record["sessionId"]), context + " names a session. " + text);
            return Convert.ToInt64(record["generation"]);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException(context + " is not a whole record: '" + text + "'.", error);
        }
    }

    // The fields that say which way was used, without those that are absent.
    private static string FenceWay(Dictionary<string, object> answer)
    {
        return String.Join(
            ", ",
            new[] { "acquired", "writeAttempt", "copyFallback", "placedBy", "renameError" }
                .Where(answer.ContainsKey)
                .Select(key => key + " " + answer[key])
        );
    }

    private static void RunLeaseFenceRename(string parent)
    {
        string shared = Path.Combine(parent, "fence-rename-share");
        Directory.CreateDirectory(shared);
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        try
        {
            using (
                var storage = new PortableStorage(
                    "DOMAIN\\rename-tester",
                    Path.Combine(parent, "fence-rename-cache", "mappings.json")
                )
            )
            {
                storage.Map(RenameSystem, shared);
                var fixture = new FenceRenameFixture
                {
                    Shared = shared,
                    Fence = Path.Combine(shared, "System", "exclusive-editor-fence.json"),
                    Storage = storage,
                };
                RunFenceRenameWorks(fixture);
                RunFenceRenameRefused(fixture);
                RunFenceRenameAnswerLost(fixture);
                RunFenceRenameStopped(fixture);
                RunFenceRenameReaders(fixture);
                RunFenceRenameRace(parent, fixture);
            }
        }
        finally
        {
            PortableStorage.FenceRenameForTests = null;
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
        RunFenceRenameOnlyFence(parent);
    }

    // The first record of a folder and every later one, timed or not, are renamed into place and nothing is left over.
    private static void RunFenceRenameWorks(FenceRenameFixture fixture)
    {
        for (int generation = 1; generation <= 3; generation++)
        {
            Dictionary<string, object> answer = fixture.Acquire();
            Assert(
                FenceWay(answer) == "acquired True, placedBy rename"
                    && WholeFence(File.ReadAllText(fixture.Fence), "The renamed record") == generation
                    && fixture.Leftovers().Length == 0,
                "The record is put in place by the rename and no file is left. " + Json.Serialize(answer)
            );
            fixture.Release();
        }
        int renames = 0;
        PortableStorage.FenceRenameForTests = (temporary, path) =>
        {
            renames++;
            return PortableStorage.RenameOver(temporary, path);
        };
        Assert(fixture.Storage.AcquireLease(RenameSystem, RenameSession), "An acquire that is not timed takes it.");
        fixture.Release();
        PortableStorage.FenceRenameForTests = null;
        Assert(renames == 1, "An acquire that is not timed renames the record too, once.");
    }

    // A program that has the record open, and a file server that refuses the rename: the way of every other write runs,
    // with the same temporary file, and the answer says which one it was. An open reader keeps the whole old record.
    private static void RunFenceRenameRefused(FenceRenameFixture fixture)
    {
        string old = File.ReadAllText(fixture.Fence);
        using (
            var reader = new FileStream(
                fixture.Fence,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            )
        )
        {
            Dictionary<string, object> answer = fixture.Acquire();
            string way = FenceWay(answer);
            // A Windows that renames over a file whose reader allows its removal does not refuse this one.
            Assert(
                way == "acquired True, placedBy replace, renameError 5" || way == "acquired True, placedBy rename",
                "A reader that allows removal: the record is replaced. " + Json.Serialize(answer)
            );
            Assert(
                new StreamReader(reader, Encoding.UTF8).ReadToEnd() == old,
                "The reader that has the old record open reads all of it."
            );
        }
        fixture.Release();
        using (new FileStream(fixture.Fence, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Dictionary<string, object> answer = fixture.Acquire();
            Assert(
                FenceWay(answer) == "acquired True, copyFallback True, placedBy copy, renameError 5",
                "A reader that does not allow removal: the copy fallback. " + Json.Serialize(answer)
            );
        }
        fixture.Release();

        int asked = 0,
            waits = 0;
        PortableStorage.NetworkRetryDelayForTests = milliseconds =>
        {
            waits++;
            return 1;
        };
        PortableStorage.FenceRenameForTests = (temporary, path) =>
        {
            asked++;
            return 5;
        };
        Dictionary<string, object> denied = fixture.Acquire();
        Assert(
            FenceWay(denied) == "acquired True, placedBy replace, renameError 5"
                && asked == 1
                && waits == 0
                && fixture.Leftovers().Length == 0,
            "A refused rename is asked once and costs no wait. " + Json.Serialize(denied)
        );
        fixture.Release();

        // The rename that says it is done and is not: the read-back finds the old record, and the next try does not
        // rename.
        PortableStorage.FenceRenameForTests = (temporary, path) =>
        {
            asked++;
            return 0;
        };
        Dictionary<string, object> untrue = fixture.Acquire();
        Assert(
            FenceWay(untrue) == "acquired True, writeAttempt 2, placedBy replace"
                && asked == 2
                && File.ReadAllText(fixture.Fence).Contains(RenameSession)
                && fixture.Leftovers().Length == 0,
            "The read-back does not believe the rename. " + Json.Serialize(untrue)
        );
        fixture.Release();

        // No record to replace: a plain move puts the first one there, and the answer does not say that Windows file
        // replace worked on this share.
        foreach (int error in new[] { 5, 32, 64 })
        {
            File.Delete(fixture.Fence);
            PortableStorage.FenceRenameForTests = (temporary, path) => error;
            Dictionary<string, object> first = fixture.Acquire();
            Assert(
                FenceWay(first) == "acquired True, placedBy move, renameError " + error
                    && WholeFence(File.ReadAllText(fixture.Fence), "The first record") == 1
                    && fixture.Leftovers().Length == 0,
                "A first record whose rename was refused is moved into place. " + Json.Serialize(first)
            );
            fixture.Release();
        }
        PortableStorage.FenceRenameForTests = null;
    }

    // The file server made the rename and its answer was lost.
    private static void RunFenceRenameAnswerLost(FenceRenameFixture fixture)
    {
        long before = WholeFence(File.ReadAllText(fixture.Fence), "The record before");
        byte[] renamed = null;
        PortableStorage.FenceRenameForTests = (temporary, path) =>
        {
            Assert(PortableStorage.RenameOver(temporary, path) == 0, "The rename itself works.");
            renamed = File.ReadAllBytes(path);
            return 64;
        };
        Dictionary<string, object> answer = fixture.Acquire();
        Assert(
            FenceWay(answer) == "acquired True, placedBy rename"
                && File.ReadAllBytes(fixture.Fence).SequenceEqual(renamed)
                && WholeFence(File.ReadAllText(fixture.Fence), "The record after") == before + 1
                && fixture.Leftovers().Length == 0,
            "The record is found to be the new one, and nothing is written again. " + Json.Serialize(answer)
        );
        fixture.Release();

        // The record cannot be read either at that moment: nothing is copied over it, and the next try writes it anew.
        FileStream closed = null;
        PortableStorage.FenceRenameForTests = (temporary, path) =>
        {
            Assert(PortableStorage.RenameOver(temporary, path) == 0, "The rename itself works.");
            closed = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return 64;
        };
        string between = null;
        PortableStorage.NetworkRetryDelayForTests = milliseconds =>
        {
            if (closed != null)
            {
                between = new StreamReader(closed, Encoding.UTF8).ReadToEnd();
                closed.Dispose();
                closed = null;
            }
            return 1;
        };
        answer = fixture.Acquire();
        Assert(
            FenceWay(answer) == "acquired True, writeAttempt 2, placedBy replace, renameError 64"
                && WholeFence(between, "The record between the two tries") == before + 2
                && WholeFence(File.ReadAllText(fixture.Fence), "The record at the end") == before + 2
                && fixture.Leftovers().Length == 0,
            "A record that cannot be read is not copied over, and the next try finishes it. " + Json.Serialize(answer)
        );
        fixture.Release();
        PortableStorage.FenceRenameForTests = null;
    }

    // The launcher ends just before or just after the rename. What is on the disk at that moment is what the next
    // session finds: the whole old record or the whole new one, and Full Access can be taken again.
    private static void RunFenceRenameStopped(FenceRenameFixture fixture)
    {
        foreach (bool after in new[] { false, true })
        {
            byte[] old = File.ReadAllBytes(fixture.Fence),
                fresh = null,
                left = null;
            long before = WholeFence(Encoding.UTF8.GetString(old), "The record before the stop");
            PortableStorage.FenceRenameForTests = (temporary, path) =>
            {
                fresh = File.ReadAllBytes(temporary);
                if (after)
                    Assert(PortableStorage.RenameOver(temporary, path) == 0, "The rename itself works.");
                left = File.ReadAllBytes(path);
                // A process that ends removes nothing: its temporary file stays.
                if (!after)
                    File.Copy(temporary, temporary + ".left.tmp");
                throw new ApplicationException("Synthetic stop.");
            };
            Assert(
                Equals(fixture.Acquire()["acquired"], false) && left.SequenceEqual(after ? fresh : old),
                "A stop " + (after ? "after" : "before") + " the rename leaves one whole record."
            );
            PortableStorage.FenceRenameForTests = null;
            Dictionary<string, object> next = fixture.Acquire();
            Assert(
                FenceWay(next) == "acquired True, placedBy rename"
                    && WholeFence(File.ReadAllText(fixture.Fence), "The next record") == before + (after ? 2 : 1),
                "The next session takes Full Access with the next generation. " + Json.Serialize(next)
            );
            fixture.Release();
            foreach (string leftover in fixture.Leftovers())
                File.Delete(leftover);
        }
    }

    // Another computer reads the record again and again, as every launcher does, while it is renamed over: it never
    // finds a part of a record, and never finds none.
    private static void RunFenceRenameReaders(FenceRenameFixture fixture)
    {
        string path = Path.Combine(fixture.Shared, "System", "rename-readers.json");
        Func<int, string> record = generation =>
            "{\"generation\":" + generation + ",\"sessionId\":\"" + new string('s', 200 + generation % 7 * 900) + "\"}";
        File.WriteAllText(path, record(1));
        bool done = false;
        Exception failure = null;
        int reads = 0;
        var reader = new Thread(
            new ThreadStart(
                delegate
                {
                    long last = 0;
                    while (!Volatile.Read(ref done))
                        try
                        {
                            long found = WholeFence(File.ReadAllText(path), "A record read during renames");
                            Assert(found >= last, "A reader never goes back to an older record.");
                            last = found;
                            reads++;
                        }
                        catch (FileNotFoundException error)
                        {
                            failure = error;
                            return;
                        }
                        // The moment of the rename itself: the reader tries again, as ReadText does.
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        catch (Exception error)
                        {
                            failure = error;
                            return;
                        }
                }
            )
        );
        reader.Start();
        int renamed = 0,
            refused = 0;
        try
        {
            for (int generation = 2; generation <= 400; generation++)
            {
                string temporary = path + ".tmp";
                File.WriteAllText(temporary, record(generation));
                if (PortableStorage.RenameOver(temporary, path) == 0)
                    renamed++;
                else
                    refused++;
            }
        }
        finally
        {
            Volatile.Write(ref done, true);
            reader.Join();
        }
        File.Delete(path);
        File.Delete(path + ".tmp");
        Assert(
            failure == null && renamed > 0 && reads > 0,
            "Renames "
                + renamed
                + ", refused "
                + refused
                + ", whole records read "
                + reads
                + (failure == null ? "" : ". " + failure)
        );
    }

    // Two computers ask at the same moment, again and again. The lock file decides: at most one of them gets Full
    // Access, the record names that one, and the generation goes up by one each time.
    private static void RunFenceRenameRace(string parent, FenceRenameFixture fixture)
    {
        PortableStorage.NetworkRetryDelayForTests = milliseconds => 5;
        long generation = WholeFence(File.ReadAllText(fixture.Fence), "The record before the race");
        using (
            var other = new PortableStorage(
                "DOMAIN\\rename-other",
                Path.Combine(parent, "fence-rename-other", "mappings.json")
            )
        )
        {
            other.Map(RenameSystem, fixture.Shared);
            var storages = new[] { fixture.Storage, other };
            var sessions = new[] { RenameSession, "fence-rename-other-session" };
            var taken = new int[2];
            for (int round = 0; round < 30; round++)
            {
                var answers = new string[2];
                using (var start = new Barrier(2))
                {
                    Thread[] threads = Enumerable
                        .Range(0, 2)
                        .Select(index => new Thread(
                            new ThreadStart(
                                delegate
                                {
                                    start.SignalAndWait();
                                    try
                                    {
                                        answers[index] = storages[index]
                                            .LeaseAcquireJson(RenameSystem, sessions[index], null, null);
                                    }
                                    catch (Exception error)
                                    {
                                        answers[index] = error.ToString();
                                    }
                                }
                            )
                        ))
                        .ToArray();
                    foreach (Thread thread in threads)
                        thread.Start();
                    foreach (Thread thread in threads)
                        thread.Join();
                }
                int[] winners = Enumerable
                    .Range(0, 2)
                    .Where(index => answers[index].StartsWith("{\"acquired\":true", StringComparison.Ordinal))
                    .ToArray();
                Assert(
                    winners.Length == 1
                        && answers[1 - winners[0]].StartsWith("{\"acquired\":false", StringComparison.Ordinal),
                    "One of the two gets Full Access. " + String.Join(" | ", answers)
                );
                int winner = winners[0];
                taken[winner]++;
                generation++;
                string text = File.ReadAllText(fixture.Fence);
                Assert(
                    WholeFence(text, "The record after a race") == generation
                        && text.Contains("\"" + sessions[winner] + "\"")
                        && storages[winner].OwnsLease(RenameSystem, sessions[winner])
                        && !storages[1 - winner].OwnsLease(RenameSystem, sessions[1 - winner]),
                    "The record names the one that has Full Access. " + text
                );
                storages[winner].ReleaseLease(RenameSystem, sessions[winner]);
            }
        }
    }

    // A start with Full Access and a whole Commit with a Document: the rename is asked for the record and for the files
    // of AtomicReplace that are there already, and for nothing else.
    private static void RunFenceRenameOnlyFence(string parent)
    {
        var renamed = new List<string>();
        PortableStorage.FenceRenameForTests = (temporary, path) =>
        {
            lock (renamed)
                renamed.Add(Path.GetFileName(path));
            return PortableStorage.RenameOver(temporary, path);
        };
        try
        {
            UploadFixture fixture = NewUploadFixture(parent, "fence-rename-commit");
            try
            {
                SendUserWithDocuments(fixture, "user-2", "ADD USER: synthetic", "Renamed");
                string answer = fixture.Send("POST", "workspace-publish", fixture.Records());
                Assert(
                    answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                        && StoredDocuments(fixture.Shared).Length > 0,
                    "The Commit goes out. " + answer
                );
            }
            finally
            {
                fixture.Context.StopE2E();
            }
        }
        finally
        {
            PortableStorage.FenceRenameForTests = null;
        }
        Assert(
            renamed.Count > SaferFiles.Length - 1
                && renamed.Contains("exclusive-editor-fence.json")
                && renamed
                    .Where(name => name != "exclusive-editor-fence.json")
                    .SequenceEqual(SaferFiles.Where(name => name != SaferReceipts)),
            "Only the Full Access record and the files of the records are renamed into place: "
                + String.Join("; ", renamed)
        );
    }
}
