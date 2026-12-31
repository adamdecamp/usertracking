using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

// Start-up, step 1: the stage times in the lease-acquire answer (PortableLeaseTimes.cs). They measure one acquire and
// change nothing about it: the system-folder operations are the ones made before, and every other write is not timed.
// All names and folders are synthetic.
internal static partial class PortableStorageTests
{
    private static readonly string[] LeaseStageNames =
    {
        "preparation",
        "open",
        "marker",
        "readRecord",
        "write",
        "replace",
        "readBack",
        "tidyUp",
        "lockDetails",
    };

    private static Dictionary<string, object> LeaseTimesAnswer(string text)
    {
        return (Dictionary<string, object>)Json.DeserializeObject(text);
    }

    private static Dictionary<string, object> LeaseTimesStages(Dictionary<string, object> answer, string context)
    {
        object value;
        answer.TryGetValue("stageMilliseconds", out value);
        var stages = value as Dictionary<string, object>;
        Assert(
            Equals(answer["acquired"], true)
                && stages != null
                && stages.Keys.SequenceEqual(LeaseStageNames)
                && stages.Values.All(item => Convert.ToInt64(item) >= 0),
            context + " answers the nine stages in order. " + Json.Serialize(answer)
        );
        return stages;
    }

    private static bool LeaseTimesSent(Dictionary<string, object> answer)
    {
        return answer.ContainsKey("stageMilliseconds")
            || answer.ContainsKey("writeAttempt")
            || answer.ContainsKey("copyFallback");
    }

    private static void RunLeaseTimes(string parent)
    {
        const string system = "lease-times",
            session = "lease-times-session";
        string shared = Path.Combine(parent, "lease-times-share"),
            fence = Path.Combine(shared, "System", "exclusive-editor-fence.json"),
            cacheDirectory = Path.Combine(parent, "lease-times-cache"),
            mappings = Path.Combine(cacheDirectory, "mappings.json");
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(cacheDirectory);
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        try
        {
            using (var storage = new PortableStorage("DOMAIN\\lease-tester", mappings))
            {
                storage.Map(system, shared);
                Func<long, Dictionary<string, object>> acquire = requestStart =>
                    LeaseTimesAnswer(storage.LeaseAcquireJson(system, session, null, null, requestStart));

                // The first lock on the folder: there is no record to read or replace yet.
                Dictionary<string, object> first = acquire(0);
                Dictionary<string, object> stages = LeaseTimesStages(first, "The first acquire");
                Assert(
                    Convert.ToInt64(stages["preparation"]) == 0
                        && !first.ContainsKey("writeAttempt")
                        && !first.ContainsKey("copyFallback"),
                    "Without a request start no preparation is claimed, and one plain write names no counter."
                );
                Assert(
                    !LeaseTimesSent(acquire(0)),
                    "A session that holds Full Access already takes no lock, so no stage is answered."
                );
                storage.ReleaseLease(system, session);

                RunLeaseTimesStages(storage, acquire, session, shared, fence);
                RunLeaseTimesFallback(storage, acquire, session, fence, mappings);
                RunLeaseTimesRetry(storage, acquire, session, fence);
                RunLeaseTimesOtherWrites(parent);

                // A refused acquire answers no stage.
                using (
                    var other = new PortableStorage(
                        "DOMAIN\\lease-other",
                        Path.Combine(parent, "lease-times-other", "mappings.json")
                    )
                )
                {
                    other.Map(system, shared);
                    LeaseTimesStages(acquire(0), "The last acquire");
                    Dictionary<string, object> refused = LeaseTimesAnswer(
                        other.LeaseAcquireJson(system, "lease-other-session", null, null, 1)
                    );
                    Assert(
                        Equals(refused["acquired"], false) && !LeaseTimesSent(refused),
                        "A refused acquire answers no stage. " + Json.Serialize(refused)
                    );
                    storage.ReleaseLease(system, session);
                }
                // As before the timing: a first try that failed in its copy fallback leaves its copy of the old record.
                string[] left = Directory.GetFiles(shared, ".isut-*", SearchOption.AllDirectories);
                Assert(
                    left.Length == 1 && left[0].EndsWith(".previous", StringComparison.Ordinal),
                    "Only the failed first try leaves a file, its copy of the old record. " + String.Join("; ", left)
                );
            }
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
            PortableStorage.AfterLeaseLockOpenedForTests = null;
        }
        RunLeaseTimesTakeOver(parent);
    }

    // Each wait lands in its own stage, the stages fit in the measured whole, and the system folder sees exactly the
    // operations of an acquire that is not timed.
    private static void RunLeaseTimesStages(
        PortableStorage storage,
        Func<long, Dictionary<string, object>> acquire,
        string session,
        string shared,
        string fence
    )
    {
        const string system = "lease-times";
        Func<Action, string[]> touched = work =>
        {
            ShareTouchProbe.Start();
            string[] touches;
            try
            {
                work();
            }
            finally
            {
                touches = ShareTouchProbe.Stop(shared);
            }
            return touches;
        };
        string[] expected =
        {
            "marker-read " + Path.Combine(shared, "System", "tracker-pending-publication.json"),
            "write " + fence,
            "read " + fence,
        };
        string[] untimed = touched(() =>
            Assert(storage.AcquireLease(system, session), "An acquire that is not timed takes the lock.")
        );
        storage.ReleaseLease(system, session);
        Dictionary<string, object> answer = null;
        string[] timed = touched(() => answer = acquire(System.Diagnostics.Stopwatch.GetTimestamp()));
        storage.ReleaseLease(system, session);
        LeaseTimesStages(answer, "A timed acquire");
        Assert(
            untimed.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase)
                && timed.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase),
            "Timing adds, moves and drops no system-folder operation. Not timed: "
                + String.Join("; ", untimed)
                + ". Timed: "
                + String.Join("; ", timed)
        );

        PortableStorage.AfterLeaseLockOpenedForTests = id => Thread.Sleep(150);
        long begun = System.Diagnostics.Stopwatch.GetTimestamp();
        Thread.Sleep(120);
        var handler = System.Diagnostics.Stopwatch.StartNew();
        answer = acquire(begun);
        long inHandler = handler.ElapsedMilliseconds;
        PortableStorage.AfterLeaseLockOpenedForTests = null;
        storage.ReleaseLease(system, session);
        Dictionary<string, object> stages = LeaseTimesStages(answer, "An acquire with two waits");
        long preparation = Convert.ToInt64(stages["preparation"]),
            marker = Convert.ToInt64(stages["marker"]),
            all = stages.Values.Sum(item => Convert.ToInt64(item));
        Assert(
            preparation >= 100 && marker >= 130 && all - preparation <= inHandler,
            "The wait before the handler is local preparation, the wait after the lock file opened is the Commit marker's,"
                + " and the stages take no longer than the handler. Handler "
                + inHandler
                + " ms. "
                + Json.Serialize(answer)
        );
    }

    // Another program that has the record open without allowing its removal makes File.Replace fail; the copy fallback
    // then writes it. The mapping file on this computer is held the same way, so the write after the lock was taken
    // uses the fallback too and must not be counted.
    private static void RunLeaseTimesFallback(
        PortableStorage storage,
        Func<long, Dictionary<string, object>> acquire,
        string session,
        string fence,
        string mappings
    )
    {
        const string system = "lease-times";
        Dictionary<string, object> answer;
        using (new FileStream(fence, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            answer = acquire(0);
        LeaseTimesStages(answer, "An acquire whose replace failed");
        Assert(
            Equals(answer["copyFallback"], true)
                && !answer.ContainsKey("writeAttempt")
                && File.ReadAllText(fence).Contains(session),
            "A replace that fails is finished by the copy fallback in the same try, and the answer says so. "
                + Json.Serialize(answer)
        );
        storage.ReleaseLease(system, session);
        using (new FileStream(mappings, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            answer = acquire(0);
        LeaseTimesStages(answer, "An acquire whose mapping write used the fallback");
        Assert(
            !answer.ContainsKey("copyFallback") && !answer.ContainsKey("writeAttempt"),
            "The folder mapping's own write is not the lock's and is not counted. " + Json.Serialize(answer)
        );
        storage.ReleaseLease(system, session);
    }

    // A record that can be read but not written fails the first try whole; the wait before the second try is in no
    // stage, and the answer names the second try.
    private static void RunLeaseTimesRetry(
        PortableStorage storage,
        Func<long, Dictionary<string, object>> acquire,
        string session,
        string fence
    )
    {
        const string system = "lease-times";
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        FileStream holder = new FileStream(fence, FileMode.Open, FileAccess.Read, FileShare.Read);
        int waits = 0;
        var handler = System.Diagnostics.Stopwatch.StartNew();
        Dictionary<string, object> answer;
        try
        {
            PortableStorage.NetworkRetryDelayForTests = milliseconds =>
            {
                waits++;
                holder.Dispose();
                return 400;
            };
            answer = acquire(0);
        }
        finally
        {
            PortableStorage.NetworkRetryDelayForTests = delay;
            holder.Dispose();
        }
        long inHandler = handler.ElapsedMilliseconds;
        Dictionary<string, object> stages = LeaseTimesStages(answer, "An acquire that needed two tries");
        Assert(
            waits == 1
                && Convert.ToInt32(answer["writeAttempt"]) == 2
                && Equals(answer["copyFallback"], true)
                && Equals(answer["placedBy"], "replace")
                && Convert.ToInt32(answer["renameError"]) == 5
                && File.ReadAllText(fence).Contains(session),
            "The second try is named, with the fallback the first one ran and the replace that finished it. Waits: "
                + waits
                + ". "
                + Json.Serialize(answer)
        );
        Assert(
            stages.Values.Sum(item => Convert.ToInt64(item)) <= inHandler - 380,
            "The wait between two tries is in no stage. Handler " + inHandler + " ms. " + Json.Serialize(answer)
        );
        storage.ReleaseLease(system, session);
    }

    // AtomicWrite is shared by every write. With a recorder on, a write on another thread records nothing; without
    // one, a write on this thread records nothing. The same forced fallback is recorded only for the timed write.
    private static void RunLeaseTimesOtherWrites(string parent)
    {
        BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance,
            hiddenStatic = BindingFlags.NonPublic | BindingFlags.Static;
        Type type = typeof(PortableStorage).GetNestedType("LeaseTimes", BindingFlags.NonPublic);
        FieldInfo recorder = typeof(PortableStorage).GetField("fenceWriteTimes", hiddenStatic),
            acquire = typeof(PortableStorage).GetField("leaseTimes", hiddenStatic);
        MethodInfo write = typeof(PortableStorage).GetMethod("AtomicWrite", hiddenStatic);
        string path = Path.Combine(parent, "lease-times-other-write.txt");
        Func<string, string> forced = text =>
        {
            File.WriteAllText(path, "before");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                write.Invoke(null, new object[] { path, Encoding.UTF8.GetBytes(text) });
            return File.ReadAllText(path);
        };
        object times = Activator.CreateInstance(type, hidden, null, new object[] { 0L }, null);
        Func<bool> untouched = () =>
            (int)type.GetField("WriteAttempt", hidden).GetValue(times) == 0
            && !(bool)type.GetField("CopyFallback", hidden).GetValue(times)
            && type.GetField("running", hidden).GetValue(times) == null;
        Assert(
            recorder.GetValue(null) == null && acquire.GetValue(null) == null,
            "No recorder is left on after an acquire."
        );
        acquire.SetValue(null, times);
        try
        {
            Assert(
                forced("same thread") == "same thread" && untouched(),
                "During an acquire, a write that is not the lock record records nothing."
            );
        }
        finally
        {
            acquire.SetValue(null, null);
        }
        recorder.SetValue(null, times);
        try
        {
            string written = null;
            var thread = new Thread(
                new ThreadStart(
                    delegate
                    {
                        written = forced("other thread");
                    }
                )
            );
            thread.Start();
            thread.Join();
            Assert(
                written == "other thread" && untouched(),
                "A write on another thread records nothing in this thread's acquire."
            );
            Assert(forced("timed") == "timed" && !untouched(), "The recorder does record the write it is on for.");
        }
        finally
        {
            recorder.SetValue(null, null);
        }
    }

    // A take-over: the audit line and the notice are written between the marker check and the lock record. They are not
    // the lock's stages, and only the request that took the lock answers any.
    private static void RunLeaseTimesTakeOver(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "lease-times-take-over", out storage);
        using (storage)
        {
            PortableStorage.CommitJob job = PausedCommitJobWithMarker(storage, fixture);
            using (PortableStorage other = OtherOperator(parent, fixture, "lease-taker"))
            {
                Dictionary<string, object> refused = LeaseTimesAnswer(
                    other.LeaseAcquireJson(fixture.SystemId, "lease-taker-session", null, null)
                );
                Assert(
                    Equals(refused["acquired"], false)
                        && refused["pendingPublication"] != null
                        && !LeaseTimesSent(refused),
                    "The answer that names the pending Commit has no stage."
                );
                Action<string> audited = PortableStorage.AuditShareProbeForTests;
                int slowed = 0;
                Dictionary<string, object> taken;
                var handler = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    PortableStorage.AuditShareProbeForTests = probe =>
                    {
                        if (Interlocked.Increment(ref slowed) == 1)
                            Thread.Sleep(400);
                    };
                    taken = LeaseTimesAnswer(
                        other.LeaseAcquireJson(
                            fixture.SystemId,
                            "lease-taker-session",
                            job.JobId,
                            Encoding.UTF8.GetBytes("{\"reason\":\"Synthetic take-over for the stage times\"}")
                        )
                    );
                }
                finally
                {
                    PortableStorage.AuditShareProbeForTests = audited;
                }
                long inHandler = handler.ElapsedMilliseconds;
                Dictionary<string, object> stages = LeaseTimesStages(taken, "A take-over");
                Assert(
                    slowed > 0 && stages.Values.Sum(item => Convert.ToInt64(item)) <= inHandler - 380,
                    "The take-over's audit line is in no stage. Handler " + inHandler + " ms. " + Json.Serialize(taken)
                );
                other.ReleaseLease(fixture.SystemId, "lease-taker-session");
            }
        }
    }

    // Through the launcher itself: the check for an earlier answer waits for the system's own lock, which another
    // operation holds, and that wait is local preparation. The session holds its lease before and after.
    private static void RunLeaseTimesOverHttp(TrackerContext context, object rootGate)
    {
        Assert(
            LeaseRequestWithOperation(context, "lease-release", "6d2f8a10-4c3b-4e7d-9a55-000000000005")
                .Contains("\"released\":true"),
            "The stage-time test starts without the lease."
        );
        string text = null;
        var request = new Thread(
            new ThreadStart(
                delegate
                {
                    try
                    {
                        text = LeaseRequestWithOperation(
                            context,
                            "lease-acquire",
                            "6d2f8a10-4c3b-4e7d-9a55-000000000006"
                        );
                    }
                    catch (Exception error)
                    {
                        text = error.ToString();
                    }
                }
            )
        );
        lock (rootGate)
        {
            request.Start();
            Thread.Sleep(700);
        }
        request.Join(30000);
        int body = text == null ? -1 : text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert(
            body > 0 && text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
            "The launcher answers the acquire. Response: " + text
        );
        Dictionary<string, object> stages = LeaseTimesStages(
            LeaseTimesAnswer(text.Substring(body + 4)),
            "The launcher's own answer"
        );
        Assert(
            Convert.ToInt64(stages["preparation"]) >= 400,
            "The wait before the handler is answered as local preparation. " + Json.Serialize(stages)
        );
        RunLeaseTimesRequestSentAgain(context);
    }

    // The page sends lease-acquire again under the same operation id when the first request got no answer in time, and
    // this action does not wait in the system's queue. Both requests are answered, and only the one that took the lock
    // has times: they must not make the second answer a different one for the operation receipt.
    private static void RunLeaseTimesRequestSentAgain(TrackerContext context)
    {
        const string operation = "6d2f8a10-4c3b-4e7d-9a55-000000000008";
        Assert(
            LeaseRequestWithOperation(context, "lease-release", "6d2f8a10-4c3b-4e7d-9a55-000000000007")
                .Contains("\"released\":true"),
            "The repeated-request test starts without the lease."
        );
        var answers = new string[2];
        var lockOpened = new ManualResetEvent(false);
        Func<int, Thread> send = index => new Thread(
            new ThreadStart(
                delegate
                {
                    try
                    {
                        answers[index] = LeaseRequestWithOperation(context, "lease-acquire", operation);
                    }
                    catch (Exception error)
                    {
                        answers[index] = error.ToString();
                    }
                }
            )
        );
        Thread first = send(0),
            second = send(1);
        // The first request holds the lock file open until the second is past its check for an earlier answer.
        PortableStorage.AfterLeaseLockOpenedForTests = id =>
        {
            lockOpened.Set();
            Thread.Sleep(1500);
        };
        try
        {
            first.Start();
            Assert(lockOpened.WaitOne(30000), "The first request opens the lock file.");
            second.Start();
            Assert(first.Join(30000) && second.Join(30000), "Both requests are answered.");
        }
        finally
        {
            PortableStorage.AfterLeaseLockOpenedForTests = null;
        }
        string again = LeaseRequestWithOperation(context, "lease-acquire", operation);
        Assert(
            answers
                .Concat(new[] { again })
                .All(text =>
                    text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && text.Contains("\"acquired\":true")
                ),
            "A request sent again under one operation id gives Full Access, as before the times. Responses: "
                + String.Join(" | ", answers)
                + " | "
                + again
        );
        Assert(
            answers[0].Contains("\"stageMilliseconds\":")
                && !answers[1].Contains("\"stageMilliseconds\":")
                && !again.Contains("\"stageMilliseconds\":"),
            "Only the request that took the lock has times. Responses: " + String.Join(" | ", answers) + " | " + again
        );
        const string plain = "{\"acquired\":true,\"holder\":null,\"pendingPublication\":null,\"takenOver\":null}";
        Assert(
            PortableStorage.ReceiptText(
                "lease-acquire",
                plain.TrimEnd('}') + ",\"stageMilliseconds\":{\"open\":1},\"writeAttempt\":2,\"copyFallback\":true}"
            ) == plain
                && PortableStorage.ReceiptText("lease-acquire", plain) == plain
                && PortableStorage.ReceiptText("verify", "{\"a\":1,\"stageMilliseconds\":{}}")
                    == "{\"a\":1,\"stageMilliseconds\":{}}",
            "The receipt keeps the acquire answer without its times, and every other answer whole."
        );
    }
}
