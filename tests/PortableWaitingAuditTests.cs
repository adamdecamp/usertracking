using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Audit lines that wait on this computer for Commit (PortableWaitingAudit.cs): how they are kept, when they are written
// to the shared log at once instead, and what the Audit Log window and the shutdown line say about them. What Commit, a
// start, a restore and a reset do with them is in PortableWaitingAuditCommitTests.cs. All names are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunWaitingAudit(string parent)
    {
        RunWaitingAuditKept(parent);
        RunWaitingAuditKeptWithoutShare(parent);
        RunWaitingAuditRequest(parent);
        RunWaitingAuditTimeOfWork(parent);
        RunWaitingAuditClock(parent);
        RunWaitingAuditFallback(parent);
        RunWaitingAuditFull(parent);
        RunWaitingAuditShown(parent);
        RunWaitingAuditShutdown(parent);
        RunWaitingAuditOtherLines(parent);
        RunWaitingAuditCommit(parent);
        RunWaitingAuditCases(parent);
    }

    // A committed system whose audit log this computer has checked, so that lines can be kept.
    private static MoveFixture NewWaitingFixture(string parent, string name)
    {
        MoveFixture fixture = NewMoveFixture(parent, name);
        fixture.Storage.AppendAudit(fixture.SystemId, "FULL ACCESS SESSION START: synthetic session");
        return fixture;
    }

    private static string KeepBody(string atUtc, params string[] lines)
    {
        return Json.Serialize(new Dictionary<string, object> { { "atCommit", lines }, { "atUtc", atUtc } });
    }

    private static void Keep(MoveFixture fixture, params string[] lines)
    {
        fixture.Storage.AppendAuditBatchJson(fixture.SystemId, KeepBody(PageTime(DateTime.UtcNow), lines));
    }

    private static string PageTime(DateTime time)
    {
        return time.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    // The entries of the shared log whose action starts so, with every field.
    private static Dictionary<string, object>[] LoggedEntries(string shared, string start)
    {
        return Directory
            .GetFiles(Path.Combine(shared, "System", "Audit Logs"), "audit-*.jsonl")
            .OrderBy(path => path, StringComparer.Ordinal)
            .SelectMany(path => File.ReadAllLines(path))
            .Where(line => line.Length > 0)
            .Select(Decode)
            .Where(entry => ((string)entry["action"]).StartsWith(start, StringComparison.Ordinal))
            .ToArray();
    }

    private static int WaitingCount(MoveFixture fixture)
    {
        return Convert.ToInt32(Decode(fixture.Storage.ReadAuditLogs(fixture.SystemId))["waitingCount"]);
    }

    private static Dictionary<string, object>[] WaitingShown(MoveFixture fixture)
    {
        return ((object[])Decode(fixture.Storage.ReadAuditLogs(fixture.SystemId))["waiting"])
            .Cast<Dictionary<string, object>>()
            .ToArray();
    }

    private static string WaitingFileText(MoveFixture fixture)
    {
        return (string)InvokePrivate(
            fixture.Storage,
            "ReadProtectedLocalJson",
            MoveAuditFile(fixture),
            "workspace-move-audit",
            64L * 1024 * 1024
        );
    }

    private static void WriteWaitingFile(MoveFixture fixture, string text)
    {
        InvokePrivate(fixture.Storage, "WriteProtectedLocalJson", MoveAuditFile(fixture), "workspace-move-audit", text);
    }

    private static Dictionary<string, object> WaitingLine(string key, string atUtc, string line, string move)
    {
        return new Dictionary<string, object>
        {
            { "key", key },
            { "id", Guid.NewGuid().ToString("N") },
            { "atUtc", atUtc },
            { "line", line },
            { "move", move },
        };
    }

    private static string WaitingFile(IEnumerable<Dictionary<string, object>> lines)
    {
        return Json.Serialize(
            new Dictionary<string, object> { { "version", 1 }, { "lines", lines.Cast<object>().ToArray() } }
        );
    }

    // Keeping a line touches nothing in the system folder, and the line survives a restart. It is written with the time
    // of the work and the operator of that moment, also after the operator's name changed.
    private static void RunWaitingAuditKept(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-kept");
        try
        {
            string system = SystemFolderSnapshot(fixture.Shared),
                at = PageTime(DateTime.UtcNow.AddMinutes(-20)),
                done = " (done " + at.Substring(0, 19) + "Z)",
                person = "DOMAIN\\" + fixture.SystemId;
            string[] touches;
            // The listing of the audit folder and the look at a daily file have a probe of their own.
            var auditReads = new List<string>();
            PortableStorage.AuditShareProbeForTests = auditReads.Add;
            ShareTouchProbe.Start();
            try
            {
                fixture.Storage.AppendAuditBatchJson(
                    fixture.SystemId,
                    KeepBody(at, "EDIT SYSTEM: one", "ADD USER: two")
                );
            }
            finally
            {
                touches = ShareTouchProbe.Stop(fixture.Shared);
                PortableStorage.AuditShareProbeForTests = null;
            }
            Assert(
                touches.Length == 0
                    && auditReads.Count == 0
                    && SystemFolderSnapshot(fixture.Shared) == system
                    && !File.ReadAllText(MoveAuditFile(fixture)).Contains("EDIT SYSTEM"),
                "Keeping lines reads and writes nothing in the system folder, and they are protected here. "
                    + String.Join("; ", touches.Concat(auditReads))
            );
            RestartLauncher(fixture, parent);
            fixture.Storage.UpdateActor("DOMAIN\\renamed-operator");
            Dictionary<string, object>[] shown = WaitingShown(fixture);
            Assert(
                WaitingCount(fixture) == 2
                    && (string)shown[0]["action"] == "ADD USER: two" + done
                    && (string)shown[1]["action"] == "EDIT SYSTEM: one" + done
                    && shown.All(line => (string)line["actor"] == person),
                "The lines are still there after a restart, newest first, with their time and person. "
                    + Json.Serialize(shown)
            );
            Publish(fixture);
            Dictionary<string, object> first = LoggedEntries(fixture.Shared, "EDIT SYSTEM: ").Single(),
                second = LoggedEntries(fixture.Shared, "ADD USER: ").Single();
            fixture.Storage.AppendAudit(fixture.SystemId, "AFTER THE COMMIT");
            Assert(
                System.Text.RegularExpressions.Regex.IsMatch(
                    (string)first["action"],
                    "^EDIT SYSTEM: one \\(done [0-9T:-]{19}Z\\); line [0-9a-f]{32}$"
                )
                    && ((string)first["action"]).Contains(done)
                    && (string)first["actor"] == person
                    && (string)second["actor"] == person
                    && Convert.ToInt64(second["sequence"]) == Convert.ToInt64(first["sequence"]) + 1
                    && (string)LoggedEntries(fixture.Shared, "AFTER THE COMMIT").Single()["actor"]
                        == "DOMAIN\\renamed-operator"
                    && !File.Exists(MoveAuditFile(fixture)),
                "Commit writes them in their order with the time and person of the work. " + Json.Serialize(first)
            );
            AssertCommitAuditChain(fixture.Storage, fixture.SystemId, "with lines of another person than the last");
        }
        finally
        {
            fixture.Storage.Dispose();
        }
    }

    // With the share gone a line is still kept, no attempt to reach the share fails on the way, and nothing makes the
    // folder again.
    private static void RunWaitingAuditKeptWithoutShare(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-no-share");
        string away = fixture.Shared + "-away";
        var held = (System.Collections.IDictionary)
            typeof(PortableStorage)
                .GetField(
                    "heldLeases",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                )
                .GetValue(fixture.Storage);
        // The open lease file would keep the folder from being renamed.
        foreach (object lease in held.Values)
            ((FileStream)lease.GetType().GetField("Stream").GetValue(lease)).Dispose();
        Directory.Move(fixture.Shared, away);
        var thrown = new List<string>();
        int thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> watch = (sender, caught) =>
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId == thread)
                thrown.Add(caught.Exception.Message);
        };
        bool made;
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += watch;
            try
            {
                Keep(fixture, "EDIT SYSTEM: without the share");
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= watch;
            }
            made = Directory.Exists(fixture.Shared);
        }
        finally
        {
            if (!Directory.Exists(fixture.Shared))
                Directory.Move(away, fixture.Shared);
        }
        Assert(
            !made && thrown.Count == 0 && WaitingFileText(fixture).Contains("EDIT SYSTEM: without the share"),
            "A line is kept without the share: " + made + " " + String.Join("; ", thrown)
        );
        fixture.Storage.Dispose();
    }

    // A line has at most 432 characters and is never cut. A request with one line that is refused keeps none.
    private static void RunWaitingAuditRequest(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-request");
        using (fixture.Storage)
        {
            string longest = "EDIT SYSTEM: " + new string('x', 432 - 13);
            foreach (
                string body in new[]
                {
                    KeepBody(null, "EDIT SYSTEM: fits", longest + "x"),
                    KeepBody(null, "EDIT SYSTEM: fits", " \r\n "),
                    KeepBody(null, "EDIT SYSTEM: fits", null),
                    "{\"atCommit\":[\"EDIT SYSTEM: fits\",7]}",
                    KeepBody(null),
                    "{\"atCommit\":\"EDIT SYSTEM: fits\"}",
                    "{}",
                    "\"EDIT SYSTEM: fits\"",
                    KeepBody(null, Enumerable.Repeat("EDIT SYSTEM: fits", 10001).ToArray()),
                }
            )
            {
                string refusal = RefusalMessage(() => fixture.Storage.AppendAuditBatchJson(fixture.SystemId, body));
                Assert(
                    refusal != null
                        && refusal.StartsWith("InvalidDataException: ", StringComparison.Ordinal)
                        && !File.Exists(MoveAuditFile(fixture))
                        && Logged(fixture, "EDIT SYSTEM") == 0,
                    "The request is refused whole: " + refusal
                );
            }
            Keep(fixture, longest);
            Publish(fixture);
            string written = AuditActions(fixture).Single(action => action.StartsWith("EDIT SYSTEM: "));
            Assert(
                written.Length == 499 && written.StartsWith(longest + " (done ", StringComparison.Ordinal),
                "A line of 432 characters is written whole with both endings: " + written.Length
            );
        }
    }

    // The page's time is used when it is a UTC time in the last hour, else the launcher's.
    private static void RunWaitingAuditTimeOfWork(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-time");
        using (fixture.Storage)
        {
            var times = new Dictionary<string, bool>
            {
                { PageTime(DateTime.UtcNow.AddMinutes(-59)), true },
                { PageTime(DateTime.UtcNow.AddMinutes(-61)), false },
                { PageTime(DateTime.UtcNow.AddMinutes(10)), false },
                { PageTime(DateTime.UtcNow.AddMinutes(-30)).TrimEnd('Z'), false },
                { "not a timeZ", false },
                { "", false },
            };
            foreach (KeyValuePair<string, bool> time in times)
            {
                DateTime before = DateTime.UtcNow.AddSeconds(-1);
                fixture.Storage.AppendAuditBatchJson(fixture.SystemId, KeepBody(time.Key, "EDIT SYSTEM: time"));
                string line = (string)WaitingShown(fixture)[0]["action"],
                    done = line.Substring("EDIT SYSTEM: time (done ".Length).TrimEnd(')');
                DateTime parsed = DateTime.Parse(
                    done,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
                );
                Assert(
                    time.Value
                        ? done == time.Key.Substring(0, 19) + "Z"
                        : parsed >= before && parsed <= DateTime.UtcNow,
                    "The time of the work for '" + time.Key + "' is " + done + "."
                );
            }
        }
    }

    // A line never waits with a clock that is behind the newest line here or the newest entry this computer knows of:
    // it goes to the log at once, which refuses it when the clock is behind the log, as for any other line.
    private static void RunWaitingAuditClock(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-clock");
        using (fixture.Storage)
        {
            string later = WaitingFile(
                new[]
                {
                    WaitingLine(
                        "work:later",
                        DateTime.UtcNow.AddHours(1).ToString("o", CultureInfo.InvariantCulture),
                        "EDIT SYSTEM: later",
                        "later"
                    ),
                }
            );
            WriteWaitingFile(fixture, later);
            Keep(fixture, "EDIT SYSTEM: behind the waiting line");
            Assert(
                Logged(fixture, "EDIT SYSTEM: behind the waiting line (done ") == 1
                    && WaitingFileText(fixture) == later,
                "A line with a clock behind the newest waiting line is written at once."
            );
            File.Delete(MoveAuditFile(fixture));
            AuditLine last = NewestAuditLine(AuditDirectory(fixture));
            AppendAuditLines(
                AuditDirectory(fixture),
                new[] { NextAuditLine(last, DateTime.UtcNow.AddMinutes(5), "DOMAIN\\operator-two", "ANOTHER COMPUTER") }
            );
            fixture.Storage.ReadAuditLogs(fixture.SystemId);
            string refusal = RefusalMessage(() => Keep(fixture, "EDIT SYSTEM: behind the log"));
            Assert(
                refusal != null
                    && refusal.Contains("The system clock is earlier than the most recent audit entry.")
                    && !File.Exists(MoveAuditFile(fixture))
                    && Logged(fixture, "EDIT SYSTEM: behind the log") == 0,
                "A clock behind the log refuses the line, as today: " + refusal
            );
        }
    }

    // Lines that cannot wait are written at once with the same endings: this launcher has no Full Access, the file
    // cannot be read or written, or this computer has not read the log yet.
    private static void RunWaitingAuditFallback(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-fallback");
        using (fixture.Storage)
        {
            Keep(fixture, "EDIT SYSTEM: kept");
            using (new FileStream(MoveAuditFile(fixture), FileMode.Open, FileAccess.Read, FileShare.None))
                Keep(fixture, "EDIT SYSTEM: file in use");
            Assert(
                Logged(fixture, "EDIT SYSTEM: file in use (done ") == 1
                    && Logged(fixture, "EDIT SYSTEM: kept") == 0
                    && WaitingCount(fixture) == 1,
                "A line that cannot be kept is written at once, and the line that waits still waits."
            );
            foreach (
                string checkpoint in Directory.GetFiles(
                    Path.Combine(parent, fixture.SystemId),
                    "*",
                    SearchOption.AllDirectories
                )
            )
                if (Path.GetFileName(checkpoint) == AuditCheckpointName())
                    File.Delete(checkpoint);
            Keep(fixture, "EDIT SYSTEM: log not read yet");
            fixture.Storage.ReleaseLease(fixture.SystemId, fixture.SystemId + "-session");
            Keep(fixture, "EDIT SYSTEM: no full access");
            string entry = AuditActions(fixture).Last();
            Assert(
                Logged(fixture, "EDIT SYSTEM: log not read yet (done ") == 1
                    && System.Text.RegularExpressions.Regex.IsMatch(
                        entry,
                        "^EDIT SYSTEM: no full access \\(done [0-9T:-]{19}Z\\); line [0-9a-f]{32}$"
                    )
                    && WaitingCount(fixture) == 1,
                "Without a checkpoint, or without Full Access, a line is written at once: " + entry
            );
            AssertCommitAuditChain(fixture.Storage, fixture.SystemId, "after lines written at once");
        }
    }

    private static string AuditCheckpointName()
    {
        return (string)
            typeof(PortableStorage)
                .GetField(
                    "LocalAuditCheckpointFilename",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
                )
                .GetValue(null);
    }

    // At most 20,000 lines wait. A request that would pass that goes to the log whole. Commit writes all of them, in
    // their order, in batches.
    private static void RunWaitingAuditFull(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-full");
        using (fixture.Storage)
        {
            string at = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            WriteWaitingFile(
                fixture,
                WaitingFile(
                    Enumerable
                        .Range(0, 19999)
                        .Select(index => WaitingLine("work:" + index, at, "EDIT USER: " + index + ".", "work-" + index))
                )
            );
            Keep(fixture, "EDIT SYSTEM: over", "EDIT SYSTEM: over");
            Assert(
                Logged(fixture, "EDIT SYSTEM: over") == 2 && WaitingCount(fixture) == 19999,
                "Lines that would not fit are all written at once."
            );
            Keep(fixture, "EDIT USER: 19999.");
            Keep(fixture, "EDIT SYSTEM: next");
            Assert(
                WaitingCount(fixture) == 20000 && Logged(fixture, "EDIT SYSTEM: next") == 1,
                "The 20,000th line waits and the next is written at once."
            );
            Publish(fixture);
            string[] written = AuditActions(fixture)
                .Where(action => action.StartsWith("EDIT USER: ", StringComparison.Ordinal))
                .ToArray();
            Assert(
                written.Length == 20000
                    && !written.Where((action, index) => !action.StartsWith("EDIT USER: " + index + ".")).Any()
                    && !File.Exists(MoveAuditFile(fixture)),
                "Commit writes 20,000 lines once, in their order: " + written.Length
            );
            AssertCommitAuditChain(fixture.Storage, fixture.SystemId, "after 20,000 waiting lines");
        }
    }

    // The Audit Log window: how many lines wait and the newest 200 of them. It makes no folder in Read-Only.
    private static void RunWaitingAuditShown(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-shown");
        using (fixture.Storage)
        {
            Assert(WaitingCount(fixture) == 0 && WaitingShown(fixture).Length == 0, "Nothing waits.");
            Keep(fixture, Enumerable.Range(0, 250).Select(index => "EDIT USER: " + index + ".").ToArray());
            var stored = ((object[])Decode(WaitingFileText(fixture))["lines"])
                .Cast<Dictionary<string, object>>()
                .ToList();
            string at = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            foreach (string move in new[] { "one", "two", "three" })
                stored.Add(WaitingLine("applied:" + move, at, "COMMIT FILE MOVE APPLIED", move));
            stored.Add(WaitingLine("old-copy:one", at, "COMMIT FILE MOVE OLD COPY: one", null));
            WriteWaitingFile(fixture, WaitingFile(stored));
            Dictionary<string, object>[] shown = WaitingShown(fixture);
            Assert(
                WaitingCount(fixture) == 252
                    && shown.Length == 200
                    && (string)shown[0]["action"] == "COMMIT FILE MOVES APPLIED: 3 (0 restored from the local copy)"
                    && (string)shown[0]["timestampUtc"] == at
                    && (string)shown[1]["action"] == "COMMIT FILE MOVE OLD COPY: one"
                    && (string)shown[1]["actor"] == ""
                    && ((string)shown[2]["action"]).StartsWith("EDIT USER: 249. (done ")
                    && !((string)shown[2]["action"]).Contains("; line ")
                    && (string)shown[2]["actor"] == "DOMAIN\\" + fixture.SystemId
                    && ((string)shown[199]["action"]).StartsWith("EDIT USER: 52. (done "),
                "The window gets the lines as Commit would write them, the applied moves as one, and the newest 200. "
                    + Json.Serialize(shown[0])
            );
            using (new FileStream(MoveAuditFile(fixture), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert(
                    WaitingCount(fixture) == -1 && WaitingShown(fixture).Length == 0,
                    "A file that cannot be read now gives -1, and the audit log is still shown."
                );
        }
        using (
            var reader = new PortableStorage(
                "DOMAIN\\reader",
                Path.Combine(parent, "wait-shown-reader", "mappings.json")
            )
        )
        {
            reader.Map(fixture.SystemId, fixture.Shared);
            string folder = (string)InvokePrivate(
                reader,
                "LocalWorkspaceFolder",
                (string)InvokePrivate(reader, "LocalWorkspaceKeyRoot", fixture.SystemId)
            );
            bool existed = Directory.Exists(folder);
            Assert(
                Equals(Decode(reader.ReadAuditLogs(fixture.SystemId))["waitingCount"], 0)
                    && Directory.Exists(folder) == existed,
                "In Read-Only no line waits and no local folder is made."
            );
        }
    }

    // The shutdown line says how many lines wait. In parts, as the page sends a long one, the last part says it, or an
    // entry of its own: no text is lost. No other line says it.
    private static void RunWaitingAuditShutdown(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-shutdown");
        using (fixture.Storage)
        {
            const string start = "FULL ACCESS APPLICATION SHUTDOWN: ";
            Func<string, string> write = action =>
            {
                fixture.Storage.AppendAuditBatchJson(fixture.SystemId, Json.Serialize(new[] { action }));
                return AuditActions(fixture).Last();
            };
            Assert(write(start + "closed") == start + "closed", "Nothing waits, so the line is as today.");
            Keep(fixture, "EDIT SYSTEM: one");
            string one = write(start + "closed"),
                other = write("FULL ACCESS SESSION END: closed");
            Keep(fixture, "EDIT SYSTEM: two");
            string many = write(start + new string('r', 600));
            string[] cut = AuditActions(fixture);
            Func<string[], string[]> writeParts = parts =>
            {
                int before = AuditActions(fixture).Length;
                fixture.Storage.AppendAuditBatchJson(fixture.SystemId, Json.Serialize(parts));
                return AuditActions(fixture).Skip(before).ToArray();
            };
            string first = start + new string('a', 440),
                note = "2 audit lines wait for Commit on this computer";
            string[] roomy = writeParts(
                    new[]
                    {
                        "EDIT USER: x",
                        first,
                        "(continued) b",
                        "(continued) the end",
                        "EDIT USER: y",
                        "(continued) z",
                    }
                ),
                full = writeParts(new[] { first, "(continued) " + new string('b', 468) });
            Assert(
                String.Join("|", roomy)
                    == String.Join(
                        "|",
                        "EDIT USER: x",
                        first,
                        "(continued) b",
                        "(continued) the end; " + note,
                        "EDIT USER: y",
                        "(continued) z"
                    )
                    && String.Join("|", full)
                        == String.Join("|", first, "(continued) " + new string('b', 468), start + note),
                "No part of a long shutdown line loses text: "
                    + String.Join("|", roomy)
                    + " / "
                    + String.Join("|", full)
            );
            string room = start + new string('c', 500 - start.Length - 2 - note.Length);
            Assert(
                writeParts(new[] { room }).Single() == room + "; " + note
                    && String.Join("|", writeParts(new[] { room + "c" })) == room + "c|" + start + note,
                "The number is added while the entry holds it, up to 500 characters."
            );
            Assert(
                one == start + "closed; 1 audit line waits for Commit on this computer"
                    && other == "FULL ACCESS SESSION END: closed"
                    && many == start + "2 audit lines wait for Commit on this computer"
                    && cut[cut.Length - 2] == start + new string('r', 500 - start.Length),
                "The shutdown line gives the number: " + one + " | " + many
            );
            Assert(WaitingCount(fixture) == 2, "Lines sent as an array are never kept.");
        }
    }

    // Lines of work do not go when a move without an identifier is cancelled. A damaged file is set aside under a name
    // that the log gives.
    private static void RunWaitingAuditOtherLines(string parent)
    {
        MoveFixture fixture = NewWaitingFixture(parent, "wait-other");
        using (fixture.Storage)
        {
            Keep(fixture, "EDIT SYSTEM: stays");
            typeof(PortableStorage)
                .GetMethod(
                    "DropLinesOfCancelledMove",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                )
                .Invoke(fixture.Storage, new object[] { fixture.Storage.LocalWorkspacePath(fixture.SystemId), null });
            Assert(WaitingCount(fixture) == 1, "A cancelled move without an identifier takes no line of work.");
            File.WriteAllText(MoveAuditFile(fixture), "damaged");
            Keep(fixture, "EDIT SYSTEM: after the damage");
            string aside = Directory
                .GetFiles(Path.GetDirectoryName(MoveAuditFile(fixture)), "workspace-move-audit.corrupt-*.json")
                .Single();
            Publish(fixture);
            Assert(
                File.ReadAllText(aside) == "damaged"
                    && Logged(
                        fixture,
                        "WAITING AUDIT LINES: earlier audit lines kept on this computer could not be read; the file was set aside as "
                            + Path.GetFileName(aside)
                            + "; line "
                    ) == 1
                    && Logged(fixture, "EDIT SYSTEM: after the damage (done ") == 1,
                "The damaged file is kept, the log names it, and new lines wait as usual."
            );
        }
    }
}
