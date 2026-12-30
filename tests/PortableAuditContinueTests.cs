using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

// The loop that checks the audit chain moved from VerifyAuditChain into ContinueAuditChain (PortableAuditContinue.cs)
// with no change in behaviour. These tests hold the behaviour still: on generated histories they compare everything the
// check returns with values worked out here, by a second, separate statement of the rules that reads no launcher code
// except the entry hash. The same comparisons passed against the loop before it moved. The audit entries are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class AuditLine
    {
        public long Sequence;
        public DateTime Instant;
        public string Timestamp,
            Actor,
            Action,
            PreviousHash,
            EntryHash,
            File;
    }

    private static readonly string[] AuditHistoryActors =
    {
        "DOMAIN\\operator-one",
        "Operator One (DOMAIN\\operator-one)",
        "domain\\OPERATOR-ONE",
        "Operator Two (DOMAIN\\operator-two)",
        "DOMAIN\\operator-three",
        "Operator Four (no account)",
    };

    private static readonly string[] AuditHistoryActions =
    {
        "FULL ACCESS SESSION START",
        "READ-ONLY SESSION START: viewer",
        "MAP SYSTEM FOLDER: Example System",
        "SYNC STARTED: 12 users",
        "sync check",
        "CLEAN UP EVIDENCE NAMES",
        "EXPORT USER LIST: 12 users",
        "USER ADDED: user1@example.test",
        "EVIDENCE ARCHIVED: 3 files",
        "SETTINGS CHANGED: REPORT title",
        "ERROR: SYNC failed",
        "FULL ACCESS LOG OFF",
        "SESSION END",
        "APPLICATION SHUTDOWN",
        "VERIFY STORAGE",
    };

    private static string AuditLineText(AuditLine line)
    {
        return Json.Serialize(
                new Dictionary<string, object>
                {
                    { "version", 1 },
                    { "sequence", line.Sequence },
                    { "timestampUtc", line.Timestamp },
                    { "actor", line.Actor },
                    { "action", line.Action },
                    { "previousHash", line.PreviousHash },
                    { "entryHash", line.EntryHash },
                }
            ) + "\n";
    }

    // The next line of a history. Every seventh line carries its hash in capitals, which the check accepts.
    private static AuditLine NextAuditLine(AuditLine previous, DateTime instantUtc, string actor, string action)
    {
        var line = new AuditLine
        {
            Sequence = previous == null ? 1 : previous.Sequence + 1,
            Instant = instantUtc,
            Timestamp = instantUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
            Actor = actor,
            Action = action,
            PreviousHash = previous == null ? new string('0', 64) : previous.EntryHash,
            File = "audit-" + instantUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl",
        };
        line.EntryHash = (string)InvokePrivate(
            null,
            "AuditEntryHash",
            1,
            line.Sequence,
            line.Timestamp,
            line.Actor,
            line.Action,
            line.PreviousHash
        );
        if (line.Sequence % 7 == 0)
            line.EntryHash = line.EntryHash.ToUpperInvariant();
        return line;
    }

    private static void WriteAuditLines(string directory, IEnumerable<AuditLine> lines)
    {
        Directory.CreateDirectory(directory);
        foreach (IGrouping<string, AuditLine> file in lines.GroupBy(line => line.File))
            File.WriteAllText(
                Path.Combine(directory, file.Key),
                String.Concat(file.Select(AuditLineText)),
                new UTF8Encoding(false)
            );
    }

    // The same seed always gives the same history: operators and actions picked from the lists above, times that only
    // go forward, one file for each day.
    private static List<AuditLine> GenerateAuditHistory(string directory, int seed, int count, int longestStepSeconds)
    {
        var random = new Random(seed);
        var lines = new List<AuditLine>();
        DateTime instant = new DateTime(2021, 3, 1, 6, 0, 0, DateTimeKind.Utc);
        AuditLine previous = null;
        for (int index = 0; index < count; index++)
        {
            instant = instant.AddSeconds(1 + random.Next(longestStepSeconds)).AddTicks(random.Next(10000));
            previous = NextAuditLine(
                previous,
                instant,
                AuditHistoryActors[random.Next(AuditHistoryActors.Length)],
                AuditHistoryActions[random.Next(AuditHistoryActions.Length)]
            );
            lines.Add(previous);
        }
        WriteAuditLines(directory, lines);
        return lines;
    }

    private static bool AuditNameHas(string name, params string[] words)
    {
        return words.Any(word => name.Contains(word));
    }

    // What a complete check of these lines must return, one text line for each value.
    private static List<string> ExpectedAuditState(string directory, List<AuditLine> lines, int legacyFiles)
    {
        var text = new List<string>();
        AuditLine last = lines.Count == 0 ? null : lines[lines.Count - 1];
        string[] files = lines.Select(line => line.File).Distinct().ToArray();
        text.Add("entries=" + lines.Count);
        text.Add("files=" + files.Length);
        text.Add("legacyFiles=" + legacyFiles);
        text.Add("head=" + (last == null ? new string('0', 64) : last.EntryHash.ToLowerInvariant()));
        text.Add("first=" + (last == null ? "" : lines[0].Timestamp));
        text.Add("last=" + (last == null ? "" : last.Timestamp));
        text.Add("lastInstant=" + (last == null ? "none" : last.Instant.Ticks.ToString(CultureInfo.InvariantCulture)));
        foreach (string file in files)
        {
            var info = new FileInfo(Path.Combine(directory, file));
            text.Add(
                "stamp="
                    + file
                    + "|"
                    + info.Length
                    + "|"
                    + (info.LastWriteTimeUtc.Ticks - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks) / 10000
            );
        }

        // The last logon, and the actions the same operator made after it.
        string logonActor = "",
            logonTime = "",
            logonMode = "";
        var counts = new int[6];
        foreach (AuditLine line in lines)
        {
            string action = line.Action.ToUpperInvariant();
            if (
                action.StartsWith("READ-ONLY SESSION START", StringComparison.Ordinal)
                || action.StartsWith("FULL ACCESS SESSION START", StringComparison.Ordinal)
                || action.StartsWith("MAP SYSTEM FOLDER", StringComparison.Ordinal)
            )
            {
                logonActor = line.Actor;
                logonTime = line.Timestamp;
                logonMode = action.StartsWith("READ-ONLY", StringComparison.Ordinal) ? "Read-Only" : "Full Access";
                counts = new int[6];
                continue;
            }
            if (
                logonActor.Length == 0
                || line.Actor.ToUpperInvariant() != logonActor.ToUpperInvariant()
                || action.StartsWith("ERROR:", StringComparison.Ordinal)
                || AuditNameHas(action, "LOG OFF", "SESSION END", "APPLICATION SHUTDOWN")
            )
                continue;
            string name = action.Split(':')[0];
            counts[0]++;
            counts[
                AuditNameHas(name, "SYNC", "CLEAN UP", "RECONCILIATION") ? 1
                : AuditNameHas(name, "REPORT", "SNAPSHOT", "EXPORT", "OUTLOOK", "DRAFT", "NOTIFICATION", "EMAIL") ? 4
                : AuditNameHas(name, "USER", "PRIVILEGE", "ACCOUNT", "DISABLE", "REENABLE") ? 2
                : AuditNameHas(name, "EVIDENCE", "ARCHIVE", "REWORK", "COMPRESS", "ORGANIZE", "NORMALIZE") ? 3
                : 5
            ]++;
        }
        text.Add(
            "logon=" + logonActor + "|" + logonTime + "|" + logonMode + "|" + String.Join("|", counts.Cast<object>())
        );

        // The operators: "Full Name (DOMAIN\account)" and "DOMAIN\account" are one operator, whatever the letter case.
        var operators = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (AuditLine line in lines)
        {
            string fullName = "",
                account = line.Actor;
            int open = line.Actor.IndexOf(" (", StringComparison.Ordinal);
            if (open > 0 && line.Actor.Contains("\\"))
            {
                fullName = line.Actor.Substring(0, open);
                account = line.Actor.Substring(open + 2).TrimEnd(')');
            }
            string[] seen;
            if (!operators.TryGetValue(account.ToUpperInvariant(), out seen))
                operators[account.ToUpperInvariant()] = seen = new[] { "", account, line.Timestamp, "", "0" };
            if (fullName.Length > 0)
                seen[0] = fullName;
            seen[3] = line.Timestamp;
            seen[4] = (Int64.Parse(seen[4], CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
        }
        foreach (KeyValuePair<string, string[]> seen in operators)
            text.Add("operator=" + seen.Key + "|" + String.Join("|", seen.Value));

        // The newest entries: when the list passes 1,000 the oldest are dropped until 500 are left.
        var recent = new List<string>();
        foreach (AuditLine line in lines)
        {
            recent.Add(
                "recent=1|"
                    + line.Sequence
                    + "|"
                    + line.Timestamp
                    + "|"
                    + line.Actor
                    + "|"
                    + line.Action
                    + "|"
                    + line.PreviousHash
                    + "|"
                    + line.EntryHash
            );
            if (recent.Count == 1001)
                recent = recent.Skip(501).ToList();
        }
        text.AddRange(recent);
        return text;
    }

    private static object AuditStateField(object state, string name)
    {
        return state.GetType().GetField(name).GetValue(state);
    }

    // What the launcher's check returned, in the same text lines.
    private static List<string> ActualAuditState(object state)
    {
        Func<string, string> field = name =>
            Convert.ToString(AuditStateField(state, name) ?? "", CultureInfo.InvariantCulture);
        var text = new List<string>();
        var lastInstant = (DateTimeOffset?)AuditStateField(state, "LastInstant");
        text.Add("entries=" + field("Entries"));
        text.Add("files=" + field("Files"));
        text.Add("legacyFiles=" + field("LegacyFiles"));
        text.Add("head=" + field("HeadHash"));
        text.Add("first=" + field("FirstTimestamp"));
        text.Add("last=" + field("LastTimestamp"));
        text.Add(
            "lastInstant="
                + (
                    lastInstant.HasValue
                        ? lastInstant.Value.UtcTicks.ToString(CultureInfo.InvariantCulture)
                            + (lastInstant.Value.Offset == TimeSpan.Zero ? "" : " with an offset")
                        : "none"
                )
        );
        foreach (object stamp in (IEnumerable)AuditStateField(state, "FileStamps"))
            text.Add(
                "stamp="
                    + AuditStateField(stamp, "Name")
                    + "|"
                    + AuditStateField(stamp, "Length")
                    + "|"
                    + AuditStateField(stamp, "ModifiedUnixMs")
            );
        text.Add(
            "logon="
                + String.Join(
                    "|",
                    new[]
                    {
                        "LastLogonActor",
                        "LastLogonTimestamp",
                        "LastLogonAccessMode",
                        "LastLogonActionCount",
                        "LastLogonSyncActions",
                        "LastLogonUserChanges",
                        "LastLogonEvidenceActions",
                        "LastLogonReportActions",
                        "LastLogonAdministrativeActions",
                    }.Select(field)
                )
        );
        var operators = (Dictionary<string, Dictionary<string, object>>)AuditStateField(state, "Operators");
        foreach (string key in operators.Keys.OrderBy(key => key, StringComparer.Ordinal))
            text.Add(
                "operator="
                    + key
                    + "|"
                    + String.Join(
                        "|",
                        new[] { "fullName", "windowsUser", "firstSeenUtc", "lastSeenUtc", "auditEntries" }.Select(
                            name => Convert.ToString(operators[key][name], CultureInfo.InvariantCulture)
                        )
                    )
                    + (operators[key].Count == 5 ? "" : "|with other values")
            );
        foreach (Dictionary<string, object> entry in (List<Dictionary<string, object>>)AuditStateField(state, "Recent"))
            text.Add(
                "recent="
                    + String.Join(
                        "|",
                        new[]
                        {
                            "version",
                            "sequence",
                            "timestampUtc",
                            "actor",
                            "action",
                            "previousHash",
                            "entryHash",
                        }.Select(name => Convert.ToString(entry[name], CultureInfo.InvariantCulture))
                    )
                    + (entry.Count == 7 ? "" : "|with other values")
            );
        return text;
    }

    private static void AssertSameAuditState(List<string> expected, List<string> actual, string history)
    {
        for (int index = 0; index < Math.Max(expected.Count, actual.Count); index++)
        {
            string wanted = index < expected.Count ? expected[index] : "(nothing)",
                found = index < actual.Count ? actual[index] : "(nothing)";
            Assert(
                wanted == found,
                "The audit check of " + history + " should give \"" + wanted + "\" and gave \"" + found + "\"."
            );
        }
    }

    // Runs one call on the audit files and returns the share reads it made, in order.
    private static List<string> AuditShareReads(Action call)
    {
        var probes = new List<string>();
        PortableStorage.AuditShareProbeForTests = delegate(string probe)
        {
            lock (probes)
                probes.Add(probe);
        };
        try
        {
            call();
        }
        finally
        {
            PortableStorage.AuditShareProbeForTests = null;
        }
        return probes;
    }

    private static string[] AuditHistoryFiles(string directory)
    {
        return Directory
            .GetFiles(directory, "audit-*.jsonl")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();
    }

    // The complete check of a generated history returns exactly the expected values, and reads the share in the same
    // order as before: the list, then each file's length and time, in file order. That a file's length and time are
    // read before the file itself is proved by RunAuditStatBeforeRead.
    private static List<AuditLine> CheckGeneratedAuditHistory(
        PortableStorage storage,
        string directory,
        int seed,
        int count,
        int longestStepSeconds,
        int legacyFiles,
        int fewestFiles
    )
    {
        string history = "the generated history " + seed;
        List<AuditLine> lines = GenerateAuditHistory(directory, seed, count, longestStepSeconds);
        for (int index = 0; index < legacyFiles; index++)
            File.WriteAllText(Path.Combine(directory, "audit-old-" + index + ".txt"), "older format\n");
        string[] files = AuditHistoryFiles(directory);
        Assert(
            files.Length >= fewestFiles,
            history + " should fill at least " + fewestFiles + " day files and filled " + files.Length + "."
        );
        object state = null;
        List<string> reads = AuditShareReads(() => state = InvokePrivate(storage, "VerifyAuditChain", directory));
        AssertSameAuditState(ExpectedAuditState(directory, lines, legacyFiles), ActualAuditState(state), history);
        Assert(
            reads.SequenceEqual(
                new[] { "list:" + directory }.Concat(files.Select(file => "stat:" + Path.GetFileName(file)))
            ),
            "The audit check of " + history + " lists the folder once and reads each file's length and time in order."
        );
        Assert(
            !(bool)AuditStateField(state, "Incremental")
                && AuditStateField(state, "FullVerifiedAtUtc") == null
                && (long)AuditStateField(state, "AnchoredEntries") == 0
                && (string)AuditStateField(state, "AnchorHash") == new string('0', 64),
            "The audit check of " + history + " leaves the checkpoint and anchor values as a new state has them."
        );
        return lines;
    }

    // The check reads a file's length and time before it reads the file. The probe is called just before the length
    // and time are read, and here it appends one more valid entry to the newest file at that moment. So the remembered
    // length covers the new entry, and the check must have read it too: were the file read first, the remembered
    // length would cover an entry that was never checked.
    private static void RunAuditStatBeforeRead(PortableStorage storage, string directory)
    {
        List<AuditLine> lines = GenerateAuditHistory(directory, 43, 40, 3 * 60 * 60);
        string[] files = AuditHistoryFiles(directory);
        AuditLine last = lines[lines.Count - 1];
        AuditLine added = NextAuditLine(last, last.Instant.AddSeconds(1), "DOMAIN\\operator-one", "sync check");
        Assert(
            files.Length >= 2 && added.File == last.File && added.File == Path.GetFileName(files[files.Length - 1]),
            "The appended entry should belong to the newest of at least 2 day files."
        );
        long lengthBefore = new FileInfo(files[files.Length - 1]).Length;
        int appends = 0;
        object state = null;
        PortableStorage.AuditShareProbeForTests = delegate(string probe)
        {
            if (probe != "stat:" + added.File)
                return;
            appends++;
            File.AppendAllText(Path.Combine(directory, added.File), AuditLineText(added), new UTF8Encoding(false));
        };
        try
        {
            state = InvokePrivate(storage, "VerifyAuditChain", directory);
        }
        finally
        {
            PortableStorage.AuditShareProbeForTests = null;
        }
        Assert(appends == 1, "The newest audit file's length and time are read once, and were read " + appends + ".");
        lines.Add(added);
        List<string> expected = ExpectedAuditState(directory, lines, 0);
        Assert(
            new FileInfo(files[files.Length - 1]).Length > lengthBefore
                && expected.Contains("entries=41")
                && expected.Contains("head=" + added.EntryHash.ToLowerInvariant()),
            "The entry appended as the length was about to be read is in the file and in the expected values."
        );
        AssertSameAuditState(
            expected,
            ActualAuditState(state),
            "a history whose newest file grew just before its length was read"
        );
    }

    // Writes a damaged history into a new folder and returns the complete check's refusal, or null.
    private static string AuditRefusal(
        PortableStorage storage,
        string parent,
        string name,
        List<AuditLine> lines,
        Action<string> damage
    )
    {
        string directory = Path.Combine(parent, name);
        WriteAuditLines(directory, lines);
        damage(directory);
        return RefusalMessage(() => InvokePrivate(storage, "VerifyAuditChain", directory));
    }

    private static void AssertAuditRefusal(string found, string wanted)
    {
        Assert(
            found == "InvalidDataException: " + wanted,
            "A damaged audit history should be refused with \"" + wanted + "\" and gave \"" + found + "\"."
        );
    }

    // Each refusal of the complete check, with its exact words, and the first damage in reading order is the one named.
    private static void RunAuditChainRefusals(PortableStorage storage, string parent)
    {
        DateTime start = new DateTime(2021, 4, 1, 8, 0, 0, DateTimeKind.Utc);
        var lines = new List<AuditLine>();
        for (int index = 0; index < 6; index++)
            lines.Add(
                NextAuditLine(
                    lines.LastOrDefault(),
                    start.AddDays(index / 3).AddMinutes(index),
                    "DOMAIN\\operator-one",
                    "ACTION " + index
                )
            );
        const string first = "audit-2021-04-01.jsonl",
            second = "audit-2021-04-02.jsonl";
        Func<string, string, string> at = Path.Combine;
        Action<string> nothing = directory => { };
        Func<string, Action<string>, string> refusal = (name, damage) =>
            AuditRefusal(storage, parent, name, lines, damage);
        Func<string, string, string, Action<string>> replace = (file, before, after) =>
            directory =>
                File.WriteAllText(
                    at(directory, file),
                    File.ReadAllText(at(directory, file), Encoding.UTF8).Replace(before, after),
                    new UTF8Encoding(false)
                );

        Assert(refusal("intact", nothing) == null, "The undamaged history passes the complete check.");
        AssertAuditRefusal(
            refusal("name", directory => File.Copy(at(directory, second), at(directory, "audit-2021-04-2.jsonl"))),
            "An audit-log filename is invalid."
        );
        AssertAuditRefusal(
            refusal("day", directory => File.Copy(at(directory, second), at(directory, "audit-2021-04-31.jsonl"))),
            "An audit-log filename is invalid."
        );
        AssertAuditRefusal(
            refusal("empty", directory => File.WriteAllBytes(at(directory, "audit-2021-04-03.jsonl"), new byte[0])),
            "audit-2021-04-03.jsonl is empty or exceeds the audit-log size limit."
        );
        // One byte over the 100 MB limit. The file is given its length without being written, and the length refuses
        // it before any of it is read.
        AssertAuditRefusal(
            refusal(
                "too-large",
                directory =>
                {
                    using (var large = new FileStream(at(directory, "audit-2021-04-03.jsonl"), FileMode.CreateNew))
                        large.SetLength(100L * 1024 * 1024 + 1);
                }
            ),
            "audit-2021-04-03.jsonl is empty or exceeds the audit-log size limit."
        );
        File.Delete(at(at(parent, "too-large"), "audit-2021-04-03.jsonl"));
        AssertAuditRefusal(
            refusal(
                "no-entries",
                directory =>
                    File.WriteAllBytes(at(directory, "audit-2021-04-03.jsonl"), new byte[] { 0xEF, 0xBB, 0xBF })
            ),
            "audit-2021-04-03.jsonl contains no audit entries."
        );
        AssertAuditRefusal(
            refusal("blank-line", directory => File.AppendAllText(at(directory, second), "\n")),
            second + " contains an invalid audit entry length."
        );
        AssertAuditRefusal(
            refusal(
                "long-line",
                directory => File.AppendAllText(at(directory, second), "{\"pad\":\"" + new string('x', 8200) + "\"}\n")
            ),
            second + " contains an invalid audit entry length."
        );
        AssertAuditRefusal(
            refusal("not-json", directory => File.AppendAllText(at(directory, second), "not an entry\n")),
            second + " contains invalid audit JSON."
        );
        AssertAuditRefusal(
            refusal("half-line", directory => File.AppendAllText(at(directory, second), "{\"version\":1,\"sequ")),
            second + " contains invalid audit JSON."
        );
        AssertAuditRefusal(
            refusal("no-actor", replace(first, "\"actor\":", "\"author\":")),
            first + " is missing required audit fields."
        );
        AssertAuditRefusal(
            refusal("version", replace(second, "\"version\":1", "\"version\":2")),
            second + " contains an invalid sequence or UTC timestamp."
        );
        AssertAuditRefusal(
            refusal("sequence", replace(second, "\"sequence\":5", "\"sequence\":7")),
            second + " contains an invalid sequence or UTC timestamp."
        );
        AssertAuditRefusal(
            refusal("missing-file", directory => File.Delete(at(directory, first))),
            second + " contains an invalid sequence or UTC timestamp."
        );
        AssertAuditRefusal(
            refusal("no-z", replace(first, "0000Z\"", "0000\"")),
            first + " contains an invalid sequence or UTC timestamp."
        );
        AssertAuditRefusal(
            refusal(
                "other-day",
                directory =>
                {
                    File.AppendAllText(
                        at(directory, first),
                        File.ReadAllText(at(directory, second), Encoding.UTF8),
                        new UTF8Encoding(false)
                    );
                    File.Delete(at(directory, second));
                }
            ),
            first + " contains an invalid sequence or UTC timestamp."
        );
        AssertAuditRefusal(
            refusal("changed-action", replace(second, "ACTION 4", "ACTION 9")),
            second + " failed its audit-entry integrity check."
        );
        AssertAuditRefusal(
            refusal("short-hash", replace(first, lines[1].EntryHash, lines[1].EntryHash.Substring(1))),
            first + " has a broken audit hash chain."
        );

        // Lines whose own hashes are right, so only the rule under test refuses them.
        var sameTime = lines.Take(4).ToList();
        sameTime.Add(NextAuditLine(sameTime[3], sameTime[3].Instant, "DOMAIN\\operator-one", "SAME TIME"));
        AssertAuditRefusal(
            AuditRefusal(storage, parent, "same-time", sameTime, nothing),
            second + " contains a non-increasing UTC timestamp."
        );
        var otherChain = lines.Take(4).ToList();
        otherChain.Add(NextAuditLine(lines[2], lines[3].Instant.AddMinutes(1), "DOMAIN\\operator-one", "OTHER CHAIN"));
        otherChain[4].Sequence = 5;
        otherChain[4].EntryHash = (string)InvokePrivate(
            null,
            "AuditEntryHash",
            1,
            5L,
            otherChain[4].Timestamp,
            otherChain[4].Actor,
            otherChain[4].Action,
            otherChain[4].PreviousHash
        );
        AssertAuditRefusal(
            AuditRefusal(storage, parent, "other-chain", otherChain, nothing),
            second + " has a broken audit hash chain."
        );

        // The files are read in name order and the check stops at the first damage: a changed entry in the first file
        // is named before a wrong filename that sorts after it, and a wrong filename that sorts first is named first.
        AssertAuditRefusal(
            refusal(
                "order-entry-first",
                directory =>
                {
                    replace(first, "ACTION 1", "ACTION 8")(directory);
                    File.Copy(at(directory, second), at(directory, "audit-wrong-name.jsonl"));
                }
            ),
            first + " failed its audit-entry integrity check."
        );
        AssertAuditRefusal(
            refusal(
                "order-name-first",
                directory =>
                {
                    replace(first, "ACTION 1", "ACTION 8")(directory);
                    File.Copy(at(directory, second), at(directory, "audit-0000-wrong.jsonl"));
                }
            ),
            "An audit-log filename is invalid."
        );
        string busy = Path.Combine(parent, "busy");
        WriteAuditLines(busy, lines);
        using (new FileStream(at(busy, second), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert(
                (RefusalMessage(() => InvokePrivate(storage, "VerifyAuditChain", busy)) ?? "").StartsWith(
                    "IOException: ",
                    StringComparison.Ordinal
                ),
                "A daily audit file another program holds open is an input-output error, which the callers retry."
            );
    }

    // Before and after the move: the complete check's results on generated histories, and its refusals.
    private static void RunAuditChainResults(PortableStorage storage, string parent)
    {
        string missing = Path.Combine(parent, "missing"),
            empty = Path.Combine(parent, "empty");
        Directory.CreateDirectory(empty);
        foreach (string directory in new[] { missing, empty })
        {
            object state = null;
            List<string> reads = AuditShareReads(() => state = InvokePrivate(storage, "VerifyAuditChain", directory));
            AssertSameAuditState(
                ExpectedAuditState(directory, new List<AuditLine>(), 0),
                ActualAuditState(state),
                "a folder with no audit files"
            );
            Assert(
                reads.SequenceEqual(directory == missing ? new string[0] : new[] { "list:" + directory }),
                "A missing audit folder is not listed, and an empty one is listed once."
            );
        }
        CheckGeneratedAuditHistory(storage, Path.Combine(parent, "one"), 5, 1, 60, 0, 1);
        CheckGeneratedAuditHistory(storage, Path.Combine(parent, "days"), 11, 90, 3 * 60 * 60, 2, 4);
        CheckGeneratedAuditHistory(storage, Path.Combine(parent, "thousand"), 23, 1000, 300, 0, 2);
        CheckGeneratedAuditHistory(storage, Path.Combine(parent, "thousand-one"), 29, 1001, 300, 0, 2);
        CheckGeneratedAuditHistory(storage, Path.Combine(parent, "long"), 37, 2350, 240, 1, 3);
        RunAuditStatBeforeRead(storage, Path.Combine(parent, "grown"));
        RunAuditChainRefusals(storage, Path.Combine(parent, "refusals"));
    }

    private static object NewAuditState()
    {
        Type type = typeof(PortableStorage).GetNestedType("AuditState", BindingFlags.NonPublic),
            stamp = typeof(PortableStorage).GetNestedType("AuditFileStamp", BindingFlags.NonPublic);
        object state = Activator.CreateInstance(type, true);
        type.GetField("FileStamps").SetValue(state, Activator.CreateInstance(typeof(List<>).MakeGenericType(stamp)));
        return state;
    }

    // ContinueAuditChain itself: it carries a state on from any file boundary, reads only the files it is given, and
    // refuses a start inside a file or a limit on the last file, which no caller uses yet.
    private static void RunAuditChainContinued(PortableStorage storage, string parent)
    {
        string directory = Path.Combine(parent, "continued");
        List<AuditLine> lines = GenerateAuditHistory(directory, 41, 120, 3 * 60 * 60);
        string[] files = AuditHistoryFiles(directory);
        Assert(files.Length >= 5, "The continued history should fill at least 5 day files.");
        Func<object, int, int, List<string>> read = (state, first, end) =>
            AuditShareReads(() => InvokePrivate(storage, "ContinueAuditChain", state, files, first, 0L, end, -1L));
        List<string> whole = ExpectedAuditState(directory, lines, 0);
        for (int split = 0; split <= files.Length; split++)
        {
            string history = "the first " + split + " files of the continued history";
            object state = NewAuditState();
            List<string> firstReads = read(state, 0, split);
            var names = new HashSet<string>(files.Take(split).Select(Path.GetFileName), StringComparer.Ordinal);
            AssertSameAuditState(
                ExpectedAuditState(directory, lines.Where(line => names.Contains(line.File)).ToList(), 0),
                ActualAuditState(state),
                history
            );
            List<string> restReads = read(state, split, files.Length);
            AssertSameAuditState(whole, ActualAuditState(state), history + " and then the rest");
            Assert(
                firstReads.Concat(restReads).SequenceEqual(files.Select(file => "stat:" + Path.GetFileName(file)))
                    && firstReads.Count == split,
                "Continuing the audit check reads the length and time of the files it is given, in order, and no list."
            );
        }

        // A state that does not belong to the place the read starts from is refused by the entry checks.
        AssertAuditRefusal(
            RefusalMessage(() => read(NewAuditState(), 1, files.Length)),
            Path.GetFileName(files[1]) + " contains an invalid sequence or UTC timestamp."
        );
        object ahead = NewAuditState();
        read(ahead, 0, 2);
        AssertAuditRefusal(
            RefusalMessage(() => read(ahead, 1, files.Length)),
            Path.GetFileName(files[1]) + " contains an invalid sequence or UTC timestamp."
        );

        // What no caller uses yet is refused before any file is read.
        object untouched = NewAuditState();
        var refused = new List<string>();
        Func<int, long, int, long, string> refusal = (first, offset, end, lastLimit) =>
        {
            string message = null;
            refused.AddRange(
                AuditShareReads(() =>
                    message = RefusalMessage(() =>
                        InvokePrivate(storage, "ContinueAuditChain", untouched, files, first, offset, end, lastLimit)
                    )
                )
            );
            return message ?? "";
        };
        Assert(
            new[]
            {
                refusal(0, 1L, files.Length, -1L),
                refusal(0, -1L, files.Length, -1L),
                refusal(0, 0L, files.Length, 0L),
                refusal(0, 0L, files.Length, 4096L),
                refusal(-1, 0L, files.Length, -1L),
                refusal(0, 0L, files.Length + 1, -1L),
                refusal(3, 0L, 2, -1L),
            }.All(message => message.StartsWith("ArgumentOutOfRangeException: ", StringComparison.Ordinal))
                && refused.Count == 0,
            "A start inside a file, a limit on the last file and a range outside the list are refused before any read."
        );
        AssertSameAuditState(
            ExpectedAuditState(directory, new List<AuditLine>(), 0),
            ActualAuditState(untouched),
            "a state whose continuation was refused"
        );
    }

    private static void RunAuditChainContinue(string parent)
    {
        string folder = Path.Combine(parent, "audit-continue"),
            cache = Path.Combine(parent, "audit-continue-cache", "mappings.json");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        using (var storage = new PortableStorage("DOMAIN\\audit-tester", cache))
        {
            RunAuditChainResults(storage, folder);
            RunAuditChainContinued(storage, folder);
        }
    }
}
