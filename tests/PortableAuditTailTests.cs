using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// When another computer has added audit entries since this computer saved its checkpoint, an append on this computer
// checks the added entries only, as the continuation of the chain the checkpoint holds (a tail read), and marks the
// checkpoint "history due". These tests hold: what a tail read accepts and what it reads from the share, every case it
// refuses, who sets and who removes "history due", that a start and a last-logon read then make the complete check,
// that a share error keeps the checkpoint, and the 30-day and 7-day limits. The audit entries are synthetic.
internal static partial class PortableStorageTests
{
    private sealed class CheckpointCheck
    {
        public object State;
        public string Refusal;
        public readonly List<string> Reads = new List<string>();

        public bool Incremental
        {
            get { return State != null && (bool)AuditStateField(State, "Incremental"); }
        }

        public string HistoryDue
        {
            get { return State == null ? null : (string)AuditStateField(State, "HistoryDueSinceUtc"); }
        }
    }

    private static string TailAuditDirectory(string parent, string name)
    {
        return Path.Combine(parent, name, "System", "Audit Logs");
    }

    // Daily files of perDay entries each, one file for each day from 1 March 2021, by several operators.
    private static List<AuditLine> WriteTailHistory(string directory, int days, int perDay)
    {
        var lines = new List<AuditLine>();
        DateTime start = new DateTime(2021, 3, 1, 6, 0, 0, DateTimeKind.Utc);
        for (int day = 0; day < days; day++)
        for (int index = 0; index < perDay; index++)
            lines.Add(
                NextAuditLine(
                    lines.LastOrDefault(),
                    start.AddDays(day).AddMinutes(index),
                    AuditHistoryActors[(day + index) % AuditHistoryActors.Length],
                    AuditHistoryActions[(day * 3 + index) % AuditHistoryActions.Length]
                )
            );
        WriteAuditLines(directory, lines);
        return lines;
    }

    private static void AppendAuditLines(string directory, IEnumerable<AuditLine> lines)
    {
        foreach (AuditLine line in lines)
            File.AppendAllText(Path.Combine(directory, line.File), AuditLineText(line), new UTF8Encoding(false));
    }

    // A line with the sequence and the previous hash given, and its own hash right for them.
    private static AuditLine ForgedAuditLine(long sequence, string previousHash, DateTime instantUtc, string action)
    {
        var line = new AuditLine
        {
            Sequence = sequence,
            Instant = instantUtc,
            Timestamp = instantUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
            Actor = "DOMAIN\\operator-two",
            Action = action,
            PreviousHash = previousHash,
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
        return line;
    }

    // The newest entry in the audit files, with what the next entry needs from it.
    private static AuditLine NewestAuditLine(string directory)
    {
        Dictionary<string, object> entry = LastAuditEntry(directory);
        string timestamp = Convert.ToString(entry["timestampUtc"], CultureInfo.InvariantCulture);
        return new AuditLine
        {
            Sequence = Convert.ToInt64(entry["sequence"], CultureInfo.InvariantCulture),
            EntryHash = Convert.ToString(entry["entryHash"], CultureInfo.InvariantCulture),
            Timestamp = timestamp,
            Instant = DateTimeOffset
                .Parse(
                    timestamp,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal
                )
                .UtcDateTime,
        };
    }

    // One valid entry written straight into the files, as another computer's launcher would add it.
    private static AuditLine WriteAuditElsewhere(string directory, string action)
    {
        AuditLine last = NewestAuditLine(directory);
        AuditLine line = NextAuditLine(last, last.Instant.AddTicks(1), "DOMAIN\\operator-two", action);
        AppendAuditLines(directory, new[] { line });
        return line;
    }

    private static string AuditCheckpointPath(PortableStorage storage, string directory)
    {
        string root = Path.GetDirectoryName(Path.GetDirectoryName(directory));
        return Path.Combine(
            (string)InvokePrivate(storage, "LocalPerformanceCacheDirectory", root, "Audit"),
            "verified-audit-head.cache"
        );
    }

    private static byte[] ProtectAuditCheckpoint(string text)
    {
        return ProtectedData.Protect(
            Encoding.UTF8.GetBytes(text),
            (byte[])InvokePrivate(null, "AuditCheckpointEntropy"),
            DataProtectionScope.CurrentUser
        );
    }

    private static Dictionary<string, object> SavedAuditCheckpoint(PortableStorage storage, string directory)
    {
        return (Dictionary<string, object>)
            Json.DeserializeObject(
                Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(
                        File.ReadAllBytes(AuditCheckpointPath(storage, directory)),
                        (byte[])InvokePrivate(null, "AuditCheckpointEntropy"),
                        DataProtectionScope.CurrentUser
                    )
                )
            );
    }

    private static string SavedHistoryDue(PortableStorage storage, string directory)
    {
        Dictionary<string, object> saved = SavedAuditCheckpoint(storage, directory);
        return saved.ContainsKey("historyDueSinceUtc") ? Convert.ToString(saved["historyDueSinceUtc"]) : "(no value)";
    }

    private static void ChangeAuditCheckpoint(
        PortableStorage storage,
        string directory,
        Action<Dictionary<string, object>> change
    )
    {
        Dictionary<string, object> saved = SavedAuditCheckpoint(storage, directory);
        change(saved);
        File.WriteAllBytes(AuditCheckpointPath(storage, directory), ProtectAuditCheckpoint(Json.Serialize(saved)));
    }

    // Sets how long ago the last complete check was, on the saved checkpoint.
    private static void AgeAuditCheckpoint(PortableStorage storage, string directory, double days)
    {
        ChangeAuditCheckpoint(
            storage,
            directory,
            saved =>
                saved["fullVerifiedAtUtc"] = DateTime.UtcNow.AddDays(-days).ToString("o", CultureInfo.InvariantCulture)
        );
    }

    // The complete check, then its result saved as this Windows user's checkpoint.
    private static object RememberAuditHistory(PortableStorage storage, string directory)
    {
        object full = InvokePrivate(storage, "VerifyAuditChain", directory);
        InvokePrivate(storage, "SaveAuditCheckpoint", directory, full);
        return full;
    }

    // Runs one check and keeps its share reads, also when it is refused. onRead may throw, as a failing share would.
    private static CheckpointCheck ProbedAuditCheck(Func<object> check, Action<string> onRead)
    {
        var result = new CheckpointCheck();
        PortableStorage.AuditShareProbeForTests = delegate(string probe)
        {
            lock (result.Reads)
                result.Reads.Add(probe);
            if (onRead != null)
                onRead(probe);
        };
        try
        {
            result.Refusal = RefusalMessage(() => result.State = check());
        }
        finally
        {
            PortableStorage.AuditShareProbeForTests = null;
        }
        return result;
    }

    // The check an append makes (tail) or a last-logon read makes (not tail).
    private static CheckpointCheck CheckWithCheckpoint(PortableStorage storage, string directory, bool tail)
    {
        return ProbedAuditCheck(
            () => InvokePrivate(storage, "VerifyAuditChainIncrementalWithRetry", directory, tail),
            null
        );
    }

    private static CheckpointCheck StartupAuditCheck(PortableStorage storage, string directory)
    {
        return ProbedAuditCheck(() => InvokePrivate(storage, "VerifyAuditChainForStartup", directory), null);
    }

    // The values a checkpoint holds. The operators and the newest entries are only gathered by a complete check.
    private static List<string> CheckpointValues(List<string> state)
    {
        return state
            .Where(line =>
                !line.StartsWith("operator=", StringComparison.Ordinal)
                && !line.StartsWith("recent=", StringComparison.Ordinal)
            )
            .ToList();
    }

    private static int AuditReadCount(CheckpointCheck check, string prefix)
    {
        return check.Reads.Count(read => read.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static string AuditReadsText(CheckpointCheck check)
    {
        return " Share reads: " + String.Join(", ", check.Reads.ToArray()) + ". Refusal: " + (check.Refusal ?? "none");
    }

    // Opens files so that no one else can open them. Reading a file's length and time still works; a check that
    // opened one of them would fail with an input-output error.
    private static List<FileStream> HoldAuditFiles(IEnumerable<string> paths)
    {
        return paths.Select(path => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)).ToList();
    }

    // One accepted tail read. The history is checked whole and remembered; then the entries another computer wrote
    // are added, and the next check with the checkpoint must: read from the share only the list, the length and time of
    // the newest remembered file and of each new file; open no file that it need not read (all of those are held open
    // here); give the same values as a complete check; and mark the history as due.
    private static void RunTailAccepted(
        PortableStorage storage,
        string parent,
        string name,
        int days,
        Func<AuditLine, List<AuditLine>> add,
        bool newTime
    )
    {
        string directory = TailAuditDirectory(parent, name),
            what = "The tail read \"" + name + "\"";
        List<AuditLine> lines = WriteTailHistory(directory, days, 3);
        RememberAuditHistory(storage, directory);
        string[] before = AuditHistoryFiles(directory);
        string newest = before[before.Length - 1],
            fullVerified = Convert.ToString(SavedAuditCheckpoint(storage, directory)["fullVerifiedAtUtc"]);
        CheckpointCheck exact = CheckWithCheckpoint(storage, directory, true);
        Assert(
            exact.Refusal == null
                && exact.Incremental
                && exact.HistoryDue == null
                && exact.Reads.SequenceEqual(new[] { "list:" + directory, "stat:" + Path.GetFileName(newest) })
                && SavedHistoryDue(storage, directory) == "",
            what + " starts from a checkpoint that matches the share, with no history due." + AuditReadsText(exact)
        );

        List<AuditLine> added = add(lines[lines.Count - 1]);
        AppendAuditLines(directory, added);
        if (newTime)
            File.SetLastWriteTimeUtc(newest, File.GetLastWriteTimeUtc(newest).AddSeconds(2));
        string[] newFiles = AuditHistoryFiles(directory).Skip(before.Length).ToArray();
        bool newestGrew = added.Any(line => line.File == Path.GetFileName(newest));
        Assert(
            before.Length == days
                && newFiles.Length == added.Select(line => line.File).Distinct().Count() - (newestGrew ? 1 : 0),
            what + " is set up with " + days + " remembered files and the new files after them."
        );

        CheckpointCheck tail;
        List<FileStream> held = HoldAuditFiles(before.Take(before.Length - (newestGrew ? 1 : 0)));
        try
        {
            tail = CheckWithCheckpoint(storage, directory, true);
        }
        finally
        {
            foreach (FileStream file in held)
                file.Dispose();
        }
        Assert(
            tail.Refusal == null
                && tail.Reads.SequenceEqual(
                    new[] { "list:" + directory, "stat:" + Path.GetFileName(newest) }.Concat(
                        newFiles.Select(file => "stat:" + Path.GetFileName(file))
                    )
                ),
            what
                + " lists the folder once, reads the length and time of the newest remembered file and of each new"
                + " file, and opens no file that holds nothing new."
                + AuditReadsText(tail)
        );
        DateTimeOffset due;
        Assert(
            tail.Incremental
                && DateTimeOffset.TryParse(tail.HistoryDue, out due)
                && (string)AuditStateField(tail.State, "FullVerifiedAtUtc") == fullVerified,
            what + " keeps the time of the last complete check and marks the history as due."
        );
        lines.AddRange(added);
        object complete = InvokePrivate(storage, "VerifyAuditChain", directory);
        AssertSameAuditState(
            CheckpointValues(ActualAuditState(complete)),
            CheckpointValues(ActualAuditState(tail.State)),
            "a tail read (" + name + "), against a complete check"
        );
        AssertSameAuditState(
            CheckpointValues(ExpectedAuditState(directory, lines, 0)),
            CheckpointValues(ActualAuditState(tail.State)),
            "a tail read (" + name + "), against the expected values"
        );

        // Saved, the mark stays on a checkpoint that matches the share exactly: an append goes on with it, a
        // last-logon read makes the complete check, and only saving a complete check removes it.
        InvokePrivate(storage, "SaveAuditCheckpoint", directory, tail.State);
        Assert(SavedHistoryDue(storage, directory) == tail.HistoryDue, what + " is saved with its mark.");
        CheckpointCheck append = CheckWithCheckpoint(storage, directory, true),
            lastLogon = CheckWithCheckpoint(storage, directory, false);
        Assert(
            append.Incremental && append.HistoryDue == tail.HistoryDue && append.Reads.Count == 2,
            what + " leaves a checkpoint an append goes on with, still marked." + AuditReadsText(append)
        );
        Assert(
            lastLogon.Refusal == null
                && !lastLogon.Incremental
                && lastLogon.HistoryDue == null
                && AuditReadCount(lastLogon, "stat:") == 1 + before.Length + newFiles.Length,
            what + " makes the next last-logon read check every file." + AuditReadsText(lastLogon)
        );
        Assert(
            SavedHistoryDue(storage, directory) == tail.HistoryDue,
            what + " stays marked until a complete check is saved."
        );
        InvokePrivate(storage, "SaveAuditCheckpoint", directory, lastLogon.State);
        Assert(SavedHistoryDue(storage, directory) == "", what + " loses its mark when a complete check is saved.");
    }

    private static void RunTailReadsAccepted(PortableStorage storage, string parent)
    {
        Func<AuditLine, int, int, int, List<AuditLine>> more = (last, sameDay, nextDay, dayAfter) =>
        {
            var added = new List<AuditLine>();
            AuditLine previous = last;
            DateTime nextMorning = last.Instant.Date.AddDays(1).AddHours(7);
            for (int index = 0; index < sameDay + nextDay + dayAfter; index++)
            {
                DateTime instant =
                    index < sameDay ? last.Instant.AddSeconds(index + 1)
                    : index < sameDay + nextDay ? nextMorning.AddSeconds(index)
                    : nextMorning.AddDays(1).AddSeconds(index);
                added.Add(
                    previous = NextAuditLine(
                        previous,
                        instant,
                        AuditHistoryActors[3 + index % 3],
                        index % 9 == 0
                            ? "FULL ACCESS SESSION START"
                            : AuditHistoryActions[(index * 5) % AuditHistoryActions.Length]
                    )
                );
            }
            return added;
        };
        RunTailAccepted(storage, parent, "one line", 4, last => more(last, 1, 0, 0), false);
        RunTailAccepted(storage, parent, "many lines", 4, last => more(last, 60, 0, 0), false);
        RunTailAccepted(storage, parent, "one new day", 4, last => more(last, 0, 2, 0), false);
        RunTailAccepted(storage, parent, "two new days", 4, last => more(last, 0, 2, 3), false);
        RunTailAccepted(storage, parent, "lines and two new days", 4, last => more(last, 2, 1, 2), false);
        RunTailAccepted(storage, parent, "new time only", 4, last => more(last, 0, 0, 0), true);
        RunTailAccepted(storage, parent, "new time and a new day", 4, last => more(last, 0, 1, 0), true);
        // The size the owner measured: 65 daily files. The 64 older ones are neither opened nor asked for their size.
        RunTailAccepted(storage, parent, "65 files", 65, last => more(last, 3, 0, 0), false);
    }

    // One refused tail read: the complete check must run in its place, in the same call, and give the answer.
    private static CheckpointCheck RunTailRefused(
        PortableStorage storage,
        string parent,
        string name,
        Action<string, List<AuditLine>> change
    )
    {
        string directory = TailAuditDirectory(parent, name);
        List<AuditLine> lines = WriteTailHistory(directory, 4, 3);
        RememberAuditHistory(storage, directory);
        byte[] saved = File.ReadAllBytes(AuditCheckpointPath(storage, directory));
        change(directory, lines);
        CheckpointCheck check = CheckWithCheckpoint(storage, directory, true);
        string[] now = AuditHistoryFiles(directory);
        Assert(
            AuditReadCount(check, "list:") == 2
                && check.Reads.Contains("stat:" + Path.GetFileName(now[0]))
                && !check.Incremental
                && check.HistoryDue == null,
            "A tail read that is refused (" + name + ") is followed by the complete check." + AuditReadsText(check)
        );
        Assert(
            File.ReadAllBytes(AuditCheckpointPath(storage, directory)).SequenceEqual(saved),
            "A refused tail read (" + name + ") leaves the saved checkpoint as it was."
        );
        return check;
    }

    private static void AssertTailRefusal(CheckpointCheck check, string name, string wanted)
    {
        Assert(
            check.Refusal == "InvalidDataException: " + wanted,
            "The refused tail read \"" + name + "\" should end with \"" + wanted + "\"." + AuditReadsText(check)
        );
    }

    private static void AssertTailRecheck(CheckpointCheck check, string name, long entries, int files)
    {
        Assert(
            check.Refusal == null
                && (long)AuditStateField(check.State, "Entries") == entries
                && AuditReadCount(check, "stat:") >= files,
            "The refused tail read \""
                + name
                + "\" should end with a complete check of "
                + entries
                + " entries."
                + AuditReadsText(check)
        );
    }

    private static void RunTailReadsRefused(PortableStorage storage, string parent)
    {
        const string first = "audit-2021-03-01.jsonl",
            second = "audit-2021-03-02.jsonl",
            newest = "audit-2021-03-04.jsonl";
        Func<string, string, string> at = Path.Combine;
        Func<AuditLine, DateTime> soon = last => last.Instant.AddMinutes(1);
        Func<string, Action<string, List<AuditLine>>, CheckpointCheck> refused = (name, change) =>
            RunTailRefused(storage, parent, name, change);
        string label;

        // The share no longer holds what the checkpoint remembers.
        AssertTailRecheck(
            refused(
                label = "newest shorter",
                (directory, lines) =>
                    File.WriteAllText(
                        at(directory, newest),
                        String.Concat(lines.Skip(9).Take(2).Select(AuditLineText)),
                        new UTF8Encoding(false)
                    )
            ),
            label,
            11,
            4
        );
        AssertTailRecheck(
            refused(label = "newest removed", (directory, lines) => File.Delete(at(directory, newest))),
            label,
            9,
            3
        );
        AssertTailRefusal(
            refused(label = "oldest removed", (directory, lines) => File.Delete(at(directory, first))),
            label,
            second + " contains an invalid sequence or UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "removed, and a new day added",
                (directory, lines) =>
                {
                    File.Delete(at(directory, second));
                    AppendAuditLines(
                        directory,
                        new[] { NextAuditLine(lines[11], lines[11].Instant.AddDays(1), "DOMAIN\\operator-two", "NEW") }
                    );
                }
            ),
            label,
            "audit-2021-03-03.jsonl contains an invalid sequence or UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "inserted before",
                (directory, lines) => File.Copy(at(directory, second), at(directory, "audit-2021-02-27.jsonl"))
            ),
            label,
            "audit-2021-02-27.jsonl contains an invalid sequence or UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "inserted after, with older entries",
                (directory, lines) => File.Copy(at(directory, second), at(directory, "audit-2021-03-05.jsonl"))
            ),
            label,
            "audit-2021-03-05.jsonl contains an invalid sequence or UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "inserted after, with a wrong name",
                (directory, lines) => File.Copy(at(directory, second), at(directory, "audit-2021-03-5.jsonl"))
            ),
            label,
            "An audit-log filename is invalid."
        );
        AssertTailRefusal(
            refused(
                label = "renamed",
                (directory, lines) => File.Move(at(directory, newest), at(directory, "audit-2021-03-09.jsonl"))
            ),
            label,
            "audit-2021-03-09.jsonl contains an invalid sequence or UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "older file renamed",
                (directory, lines) => File.Move(at(directory, second), at(directory, "audit-2021-03-08.jsonl"))
            ),
            label,
            "audit-2021-03-03.jsonl contains an invalid sequence or UTC timestamp."
        );

        // What was added does not continue the remembered chain. In each case the added entry would pass every other
        // rule, so only the rule named is what refuses it.
        AssertTailRefusal(
            refused(
                label = "not at a line end",
                (directory, lines) =>
                {
                    // The remembered length now ends in a space where the last entry's line end was, and a valid next
                    // entry follows it. Read from the remembered length alone, that entry would pass.
                    AuditLine next = NextAuditLine(lines[11], soon(lines[11]), "DOMAIN\\operator-two", "NEXT");
                    string text = File.ReadAllText(at(directory, newest), Encoding.UTF8);
                    File.WriteAllText(
                        at(directory, newest),
                        text.Substring(0, text.Length - 1) + " " + AuditLineText(next),
                        new UTF8Encoding(false)
                    );
                }
            ),
            label,
            newest + " contains invalid audit JSON."
        );
        AssertTailRecheck(
            refused(
                label = "newest written again, longer",
                (directory, lines) =>
                {
                    // Another valid last day, whose entries are longer: the remembered length ends inside an entry.
                    var other = lines.Take(9).ToList();
                    for (int index = 0; index < 4; index++)
                        other.Add(
                            NextAuditLine(
                                other[other.Count - 1],
                                lines[9].Instant.AddMinutes(index),
                                "DOMAIN\\operator-two",
                                "ANOTHER LAST DAY WITH LONGER ENTRIES " + index
                            )
                        );
                    File.WriteAllText(
                        at(directory, newest),
                        String.Concat(other.Skip(9).Select(AuditLineText)),
                        new UTF8Encoding(false)
                    );
                }
            ),
            label,
            13,
            4
        );
        AssertTailRefusal(
            refused(
                label = "wrong sequence",
                (directory, lines) =>
                    AppendAuditLines(
                        directory,
                        new[] { ForgedAuditLine(14, lines[11].EntryHash, soon(lines[11]), "SEQUENCE AHEAD") }
                    )
            ),
            label,
            newest + " contains an invalid sequence or UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "same sequence again",
                (directory, lines) =>
                    AppendAuditLines(
                        directory,
                        new[] { ForgedAuditLine(12, lines[11].EntryHash, soon(lines[11]), "SEQUENCE AGAIN") }
                    )
            ),
            label,
            newest + " contains an invalid sequence or UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "wrong previous hash",
                (directory, lines) =>
                    AppendAuditLines(
                        directory,
                        new[] { ForgedAuditLine(13, lines[10].EntryHash, soon(lines[11]), "OTHER CHAIN") }
                    )
            ),
            label,
            newest + " has a broken audit hash chain."
        );
        AssertTailRefusal(
            refused(
                label = "earlier time",
                (directory, lines) =>
                    AppendAuditLines(
                        directory,
                        new[] { ForgedAuditLine(13, lines[11].EntryHash, lines[11].Instant.AddTicks(-1), "EARLIER") }
                    )
            ),
            label,
            newest + " contains a non-increasing UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "same time",
                (directory, lines) =>
                    AppendAuditLines(
                        directory,
                        new[] { ForgedAuditLine(13, lines[11].EntryHash, lines[11].Instant, "SAME TIME") }
                    )
            ),
            label,
            newest + " contains a non-increasing UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "another day's entry",
                (directory, lines) =>
                    File.AppendAllText(
                        at(directory, newest),
                        AuditLineText(
                            ForgedAuditLine(13, lines[11].EntryHash, lines[11].Instant.AddDays(1), "NEXT DAY")
                        ),
                        new UTF8Encoding(false)
                    )
            ),
            label,
            newest + " contains an invalid sequence or UTC timestamp."
        );
        AssertTailRefusal(
            refused(
                label = "changed added entry",
                (directory, lines) =>
                    File.AppendAllText(
                        at(directory, newest),
                        AuditLineText(ForgedAuditLine(13, lines[11].EntryHash, soon(lines[11]), "ADDED"))
                            .Replace("ADDED", "OTHER"),
                        new UTF8Encoding(false)
                    )
            ),
            label,
            newest + " failed its audit-entry integrity check."
        );
        AssertTailRefusal(
            refused(
                label = "half-written",
                (directory, lines) =>
                {
                    string whole = AuditLineText(
                        ForgedAuditLine(13, lines[11].EntryHash, soon(lines[11]), "HALF WRITTEN")
                    );
                    File.AppendAllText(
                        at(directory, newest),
                        whole.Substring(0, whole.Length / 2),
                        new UTF8Encoding(false)
                    );
                }
            ),
            label,
            newest + " contains invalid audit JSON."
        );
        AssertTailRefusal(
            refused(
                label = "whole entry, then half of one",
                (directory, lines) =>
                {
                    AuditLine whole = ForgedAuditLine(13, lines[11].EntryHash, soon(lines[11]), "WHOLE");
                    string half = AuditLineText(
                        ForgedAuditLine(14, whole.EntryHash, whole.Instant.AddMinutes(1), "HALF WRITTEN")
                    );
                    File.AppendAllText(
                        at(directory, newest),
                        AuditLineText(whole) + half.Substring(0, half.Length - 9),
                        new UTF8Encoding(false)
                    );
                }
            ),
            label,
            newest + " contains invalid audit JSON."
        );
        AssertTailRefusal(
            refused(
                label = "blank line added",
                (directory, lines) => File.AppendAllText(at(directory, newest), "\n", new UTF8Encoding(false))
            ),
            label,
            newest + " contains an invalid audit entry length."
        );
        AssertTailRefusal(
            refused(
                label = "empty new day",
                (directory, lines) => File.WriteAllBytes(at(directory, "audit-2021-03-05.jsonl"), new byte[0])
            ),
            label,
            "audit-2021-03-05.jsonl is empty or exceeds the audit-log size limit."
        );
    }

    // The mark through the public calls of a mapped system: which of them set it, keep it and remove it, and that a
    // start and a last-logon read with the mark set, or with entries from another computer waiting, check every file.
    private static void RunTailMarkLifecycle(string parent)
    {
        string folder = Path.Combine(parent, "lifecycle"),
            cache = Path.Combine(parent, "lifecycle-cache", "mappings.json"),
            directory = TailAuditDirectory(parent, "lifecycle");
        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        WriteTailHistory(directory, 5, 3);
        string[] older = AuditHistoryFiles(directory);
        using (var storage = new PortableStorage("DOMAIN\\audit-tester", cache))
        {
            storage.Map("audit-tail", folder);
            Func<string> due = () => SavedHistoryDue(storage, directory);
            Func<string> fullVerified = () =>
                Convert.ToString(SavedAuditCheckpoint(storage, directory)["fullVerifiedAtUtc"]);
            Func<long> entries = () => Convert.ToInt64(SavedAuditCheckpoint(storage, directory)["entries"]);
            Func<CheckpointCheck, bool> readOlder = check =>
                older.Any(file => check.Reads.Contains("stat:" + Path.GetFileName(file)));
            Func<Action, CheckpointCheck> probed = call =>
                ProbedAuditCheck(
                    () =>
                    {
                        call();
                        return null;
                    },
                    null
                );

            // Nothing but a tail read sets the mark: not the first append (a complete check), not this computer's own
            // appends, not a last-logon read, a start, Verify or the Audit Log window.
            storage.AppendAudit("audit-tail", "FIRST HERE");
            Assert(due() == "" && entries() == 16, "The first append checks the whole history and sets no mark.");
            string firstFull = fullVerified();
            CheckpointCheck own = probed(() => storage.AppendAudit("audit-tail", "SECOND HERE"));
            Assert(
                own.Refusal == null && !readOlder(own) && AuditReadCount(own, "list:") == 1 && due() == "",
                "This computer's own next append uses the checkpoint and sets no mark." + AuditReadsText(own)
            );
            CheckpointCheck logon = probed(() => storage.ReadLastLogon("audit-tail"));
            Assert(
                logon.Refusal == null && !readOlder(logon) && due() == "",
                "A last-logon read with a matching checkpoint uses it and sets no mark." + AuditReadsText(logon)
            );
            CheckpointCheck start = StartupAuditCheck(storage, directory);
            Assert(
                start.Incremental && due() == "" && fullVerified() == firstFull,
                "A start with a matching checkpoint uses it and sets no mark." + AuditReadsText(start)
            );
            storage.VerifyAuditLogs("audit-tail");
            storage.ReadAuditLogs("audit-tail");
            storage.ReadOperators("audit-tail");
            Assert(due() == "" && entries() == 17, "Verify, the Audit Log window and the operator list set no mark.");
            firstFull = fullVerified();

            // Another computer adds an entry. This computer's next append reads the added entry only, and marks.
            WriteAuditElsewhere(directory, "FULL ACCESS SESSION START");
            CheckpointCheck tail = probed(() => storage.AppendAudit("audit-tail", "THIRD HERE"));
            DateTimeOffset since;
            string firstDue = due();
            Assert(
                tail.Refusal == null
                    && !readOlder(tail)
                    && AuditReadCount(tail, "list:") == 1
                    && DateTimeOffset.TryParse(firstDue, out since)
                    && entries() == 19
                    && fullVerified() == firstFull,
                "An append after another computer's entry reads no older file, marks the history as due and keeps the"
                    + " time of the last complete check."
                    + AuditReadsText(tail)
            );

            // The mark is kept by this computer's own appends and by a second tail read, with its first time.
            storage.AppendAudit("audit-tail", "FOURTH HERE");
            Assert(due() == firstDue && entries() == 20, "This computer's next append keeps the mark.");
            WriteAuditElsewhere(directory, "USER ADDED: user2@example.test");
            System.Threading.Thread.Sleep(20);
            storage.AppendAudit("audit-tail", "FIFTH HERE");
            Assert(
                due() == firstDue && entries() == 22 && fullVerified() == firstFull,
                "A second tail read keeps the time the history first became due."
            );

            // A start with the mark set checks every file, and that complete check removes the mark.
            start = StartupAuditCheck(storage, directory);
            Assert(
                start.Refusal == null
                    && !start.Incremental
                    && older.All(file => start.Reads.Contains("stat:" + Path.GetFileName(file)))
                    && due() == ""
                    && fullVerified() != firstFull
                    && entries() == 22,
                "A start with history due checks every audit file, and that removes the mark." + AuditReadsText(start)
            );
            start = StartupAuditCheck(storage, directory);
            Assert(start.Incremental, "The start after that uses the checkpoint again.");

            // A last-logon read with the mark set checks every file too, and removes the mark.
            WriteAuditElsewhere(directory, "SYNC STARTED: 3 users");
            storage.AppendAudit("audit-tail", "SIXTH HERE");
            Assert(due() != "" && entries() == 24, "A later tail read marks the history as due again.");
            logon = probed(() => storage.ReadLastLogon("audit-tail"));
            Assert(
                logon.Refusal == null
                    && older.All(file => logon.Reads.Contains("stat:" + Path.GetFileName(file)))
                    && due() == "",
                "A last-logon read with history due checks every audit file, and that removes the mark."
                    + AuditReadsText(logon)
            );

            // Verify removes the mark as well.
            WriteAuditElsewhere(directory, "SYNC STARTED: 4 users");
            storage.AppendAudit("audit-tail", "SEVENTH HERE");
            Assert(due() != "", "The history is due again before Verify.");
            storage.VerifyAuditLogs("audit-tail");
            Assert(due() == "" && entries() == 26, "Verify checks the whole history and removes the mark.");

            // Entries from another computer that no append has read yet: a start and a last-logon read do not read
            // on from the checkpoint. Each checks every file, as before tail reads existed.
            WriteAuditElsewhere(directory, "READ-ONLY SESSION START: viewer");
            start = StartupAuditCheck(storage, directory);
            Assert(
                start.Refusal == null
                    && !start.Incremental
                    && older.All(file => start.Reads.Contains("stat:" + Path.GetFileName(file)))
                    && due() == ""
                    && entries() == 27,
                "A start that finds another computer's entries checks every audit file." + AuditReadsText(start)
            );
            WriteAuditElsewhere(directory, "READ-ONLY SESSION START: viewer");
            logon = probed(() => storage.ReadLastLogon("audit-tail"));
            Assert(
                logon.Refusal == null
                    && older.All(file => logon.Reads.Contains("stat:" + Path.GetFileName(file)))
                    && due() == ""
                    && entries() == 28,
                "A last-logon read that finds another computer's entries checks every audit file."
                    + AuditReadsText(logon)
            );
        }
    }

    // An earlier entry of the newest file is changed and a valid entry is added after it. The append that follows
    // reads the added entry only, so it does not see the change; it marks the history as due, and the next start, the
    // next last-logon read and Verify all refuse the changed entry.
    private static void RunTailChangeCaughtAtStart(string parent)
    {
        string folder = Path.Combine(parent, "caught"),
            cache = Path.Combine(parent, "caught-cache", "mappings.json"),
            directory = TailAuditDirectory(parent, "caught");
        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        WriteTailHistory(directory, 3, 3);
        using (var storage = new PortableStorage("DOMAIN\\audit-tester", cache))
        {
            storage.Map("audit-caught", folder);
            storage.AppendAudit("audit-caught", "FIRST HERE");
            storage.AppendAudit("audit-caught", "SECOND HERE");
            string changed = AuditHistoryFiles(directory)
                .Single(file => File.ReadAllText(file, Encoding.UTF8).Contains("FIRST HERE"));
            File.WriteAllText(
                changed,
                File.ReadAllText(changed, Encoding.UTF8).Replace("FIRST HERE", "FIRST HERO"),
                new UTF8Encoding(false)
            );
            WriteAuditElsewhere(directory, "WRITTEN ELSEWHERE");
            Assert(
                RefusalMessage(() => storage.AppendAudit("audit-caught", "THIRD HERE")) == null
                    && SavedHistoryDue(storage, directory) != "",
                "An append after another computer's entry reads the added entry only, and marks the history as due."
            );
            string due = SavedHistoryDue(storage, directory),
                wanted =
                    "InvalidDataException: " + Path.GetFileName(changed) + " failed its audit-entry integrity check.";
            CheckpointCheck start = StartupAuditCheck(storage, directory);
            Assert(
                start.Refusal == wanted,
                "The start after that tail read refuses the changed earlier entry." + AuditReadsText(start)
            );
            Assert(
                RefusalMessage(() => storage.ReadLastLogon("audit-caught")) == wanted
                    && RefusalMessage(() => storage.VerifyAuditLogs("audit-caught")) == wanted
                    && SavedHistoryDue(storage, directory) == due,
                "A last-logon read and Verify refuse it too, and a refused check leaves the mark set."
            );
        }
    }

    // A share that cannot be read while the checkpoint is compared: the error goes to the caller, which tries again,
    // and the saved checkpoint is left as it is. It used to be deleted, and the whole history read in its place.
    private static void RunTailShareErrors(PortableStorage storage, string parent)
    {
        string directory = TailAuditDirectory(parent, "share errors");
        WriteTailHistory(directory, 4, 3);
        RememberAuditHistory(storage, directory);
        string path = AuditCheckpointPath(storage, directory);
        byte[] saved = File.ReadAllBytes(path);
        string[] files = AuditHistoryFiles(directory);
        string newest = "stat:" + Path.GetFileName(files[files.Length - 1]);
        Func<bool> kept = () => File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(saved);
        Func<bool, Action<string>, CheckpointCheck> check = (tail, onRead) =>
            ProbedAuditCheck(
                () => InvokePrivate(storage, "VerifyAuditChainIncrementalWithRetry", directory, tail),
                onRead
            );
        Action<string> statFails = probe =>
        {
            if (probe.StartsWith("stat:", StringComparison.Ordinal))
                throw new IOException("Simulated share error reading an audit file's length and time.");
        };
        foreach (bool tail in new[] { true, false })
        {
            CheckpointCheck failed = check(tail, statFails);
            Assert(
                failed.Refusal == "IOException: Simulated share error reading an audit file's length and time."
                    && failed.Reads.SequenceEqual(
                        new[] { "list:" + directory, newest, "list:" + directory, newest, "list:" + directory, newest }
                    )
                    && kept(),
                "A share that cannot give a file's length and time is tried three times, the whole history is not"
                    + " read in its place, and the checkpoint is kept."
                    + AuditReadsText(failed)
            );
            int stats = 0;
            CheckpointCheck once = check(
                tail,
                probe =>
                {
                    if (probe.StartsWith("stat:", StringComparison.Ordinal) && ++stats == 1)
                        throw new IOException("Simulated share error, once.");
                }
            );
            Assert(
                once.Refusal == null
                    && once.Incremental
                    && once.Reads.SequenceEqual(new[] { "list:" + directory, newest, "list:" + directory, newest })
                    && kept(),
                "After one share error the next try uses the checkpoint, which is still there." + AuditReadsText(once)
            );
        }
        CheckpointCheck listFails = check(
            true,
            probe =>
            {
                if (probe.StartsWith("list:", StringComparison.Ordinal))
                    throw new IOException("Simulated share error listing the audit files.");
            }
        );
        Assert(
            listFails.Refusal == "IOException: Simulated share error listing the audit files."
                && listFails.Reads.Count == 3
                && kept(),
            "A share that cannot list the audit files keeps the checkpoint too." + AuditReadsText(listFails)
        );
        CheckpointCheck denied = check(
            true,
            probe =>
            {
                if (probe.StartsWith("stat:", StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("Simulated refusal by the share.");
            }
        );
        Assert(
            denied.Refusal == "UnauthorizedAccessException: Simulated refusal by the share." && kept(),
            "A share that refuses access keeps the checkpoint." + AuditReadsText(denied)
        );

        // At a start the complete check follows, with its own tries. While the share still fails, nothing is deleted.
        CheckpointCheck start = ProbedAuditCheck(
            () => InvokePrivate(storage, "VerifyAuditChainForStartup", directory),
            statFails
        );
        Assert(
            start.Refusal == "IOException: Simulated share error reading an audit file's length and time." && kept(),
            "A start on a share that cannot be read fails, and keeps the checkpoint." + AuditReadsText(start)
        );
        int startStats = 0;
        start = ProbedAuditCheck(
            () => InvokePrivate(storage, "VerifyAuditChainForStartup", directory),
            probe =>
            {
                if (probe.StartsWith("stat:", StringComparison.Ordinal) && ++startStats == 1)
                    throw new IOException("Simulated share error, once.");
            }
        );
        Assert(
            start.Refusal == null
                && !start.Incremental
                && (long)AuditStateField(start.State, "Entries") == 12
                && File.Exists(path),
            "A start whose first read of the share fails makes the complete check." + AuditReadsText(start)
        );
        Assert(StartupAuditCheck(storage, directory).Incremental, "The start after that uses the checkpoint.");
    }

    // Only a saved checkpoint that cannot be decrypted or decoded is deleted.
    private static void RunTailUndecodableCheckpoint(PortableStorage storage, string parent)
    {
        string directory = TailAuditDirectory(parent, "undecodable");
        WriteTailHistory(directory, 3, 3);
        string path = AuditCheckpointPath(storage, directory);
        Func<bool, object> read = tail => InvokePrivate(storage, "ReadAuditCheckpoint", directory, false, tail);
        var damages = new Dictionary<string, Action>
        {
            { "bytes that are not protected data", () => File.WriteAllBytes(path, Encoding.UTF8.GetBytes("damaged")) },
            { "protected text that is not JSON", () => File.WriteAllBytes(path, ProtectAuditCheckpoint("not JSON")) },
            { "a JSON list", () => File.WriteAllBytes(path, ProtectAuditCheckpoint("[1,2]")) },
            {
                "no count of entries",
                () => ChangeAuditCheckpoint(storage, directory, saved => saved.Remove("entries"))
            },
            { "no version", () => ChangeAuditCheckpoint(storage, directory, saved => saved.Remove("version")) },
            { "no files", () => ChangeAuditCheckpoint(storage, directory, saved => saved["files"] = "none") },
            {
                "a file without a length",
                () =>
                    ChangeAuditCheckpoint(
                        storage,
                        directory,
                        saved => ((Dictionary<string, object>)((object[])saved["files"])[1]).Remove("length")
                    )
            },
        };
        foreach (KeyValuePair<string, Action> damage in damages)
        {
            RememberAuditHistory(storage, directory);
            Assert(read(true) != null && read(false) != null, "The undamaged checkpoint is used.");
            damage.Value();
            CheckpointCheck check = CheckWithCheckpoint(storage, directory, true);
            Assert(
                !File.Exists(path)
                    && check.Refusal == null
                    && !check.Incremental
                    && check.Reads.SequenceEqual(
                        new[] { "list:" + directory }.Concat(
                            AuditHistoryFiles(directory).Select(file => "stat:" + Path.GetFileName(file))
                        )
                    ),
                "A saved checkpoint with "
                    + damage.Key
                    + " is deleted before the share is read, and the whole history is checked."
                    + AuditReadsText(check)
            );
        }

        // Not damage: another version of the checkpoint, and a file with nothing in it, are left for the next save.
        RememberAuditHistory(storage, directory);
        ChangeAuditCheckpoint(storage, directory, saved => saved["version"] = 2);
        Assert(read(true) == null && File.Exists(path), "A checkpoint of another version is not used, and is kept.");
        File.WriteAllBytes(path, new byte[0]);
        Assert(read(true) == null && File.Exists(path), "An empty checkpoint file is not used, and is kept.");
    }

    // The checkpoint as version 1.9.14 saved it: the same values, without "historyDueSinceUtc".
    private const string AuditCheckpointOf1914 =
        "{\"version\":3,\"verifiedAtUtc\":\"@VERIFIED\",\"fullVerifiedAtUtc\":\"@VERIFIED\",\"entries\":@ENTRIES,"
        + "\"filesCount\":@FILES,\"legacyFiles\":0,\"headHash\":\"@HEAD\","
        + "\"anchorHash\":\"0000000000000000000000000000000000000000000000000000000000000000\",\"anchoredEntries\":0,"
        + "\"firstTimestamp\":\"@FIRST\",\"lastTimestamp\":\"@LAST\","
        + "\"lastLogonActor\":\"DOMAIN\\\\operator-one\",\"lastLogonTimestamp\":\"@FIRST\","
        + "\"lastLogonAccessMode\":\"Full Access\",\"lastLogonActionCount\":4,\"lastLogonSyncActions\":1,"
        + "\"lastLogonUserChanges\":1,\"lastLogonEvidenceActions\":1,\"lastLogonReportActions\":1,"
        + "\"lastLogonAdministrativeActions\":0,\"files\":[@FILELIST]}";

    private static void RunTailOlderCheckpoint(PortableStorage storage, string parent)
    {
        string directory = TailAuditDirectory(parent, "saved by 1.9.14");
        List<AuditLine> lines = WriteTailHistory(directory, 4, 3);
        string[] files = AuditHistoryFiles(directory);
        string fileList = String.Join(
            ",",
            files.Select(file =>
                "{\"name\":\""
                + Path.GetFileName(file)
                + "\",\"length\":"
                + new FileInfo(file).Length
                + ",\"modifiedUnixMs\":"
                + new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeMilliseconds()
                + "}"
            )
        );
        File.WriteAllBytes(
            AuditCheckpointPath(storage, directory),
            ProtectAuditCheckpoint(
                AuditCheckpointOf1914
                    .Replace("@VERIFIED", DateTime.UtcNow.AddDays(-2).ToString("o", CultureInfo.InvariantCulture))
                    .Replace("@ENTRIES", "12")
                    .Replace("@FILES", "4")
                    .Replace("@HEAD", lines[11].EntryHash)
                    .Replace("@FIRST", lines[0].Timestamp)
                    .Replace("@LAST", lines[11].Timestamp)
                    .Replace("@FILELIST", fileList)
            )
        );
        Assert(
            !AuditCheckpointOf1914.Contains("historyDue"),
            "The 1.9.14 checkpoint has no value for history that is due."
        );
        string newest = "stat:" + Path.GetFileName(files[3]);
        foreach (bool tail in new[] { true, false })
        {
            CheckpointCheck check = CheckWithCheckpoint(storage, directory, tail);
            Assert(
                check.Refusal == null
                    && check.Incremental
                    && check.HistoryDue == null
                    && (long)AuditStateField(check.State, "Entries") == 12
                    && (string)AuditStateField(check.State, "HeadHash") == lines[11].EntryHash.ToLowerInvariant()
                    && (int)AuditStateField(check.State, "LastLogonActionCount") == 4
                    && check.Reads.SequenceEqual(new[] { "list:" + directory, newest }),
                "A checkpoint saved by 1.9.14 is used as it is, with no history due." + AuditReadsText(check)
            );
        }
        Assert(StartupAuditCheck(storage, directory).Incremental, "A start uses a checkpoint saved by 1.9.14.");
        AppendAuditLines(
            directory,
            new[] { NextAuditLine(lines[11], lines[11].Instant.AddMinutes(1), "DOMAIN\\operator-two", "sync check") }
        );
        CheckpointCheck grown = CheckWithCheckpoint(storage, directory, true);
        Assert(
            grown.Incremental
                && grown.HistoryDue != null
                && (long)AuditStateField(grown.State, "Entries") == 13
                && grown.Reads.SequenceEqual(new[] { "list:" + directory, newest }),
            "A tail read goes on from a checkpoint saved by 1.9.14." + AuditReadsText(grown)
        );
    }

    // How old the last complete check may be: under 30 days for an append, under 7 for a last-logon read and a start.
    private static void RunTailAgeLimits(PortableStorage storage, string parent)
    {
        string directory = TailAuditDirectory(parent, "limits");
        List<AuditLine> lines = WriteTailHistory(directory, 4, 3);
        RememberAuditHistory(storage, directory);
        Func<double, bool, bool> usedAt = (days, tail) =>
        {
            AgeAuditCheckpoint(storage, directory, days);
            CheckpointCheck check = CheckWithCheckpoint(storage, directory, tail);
            Assert(check.Refusal == null, "The check at " + days + " days answers." + AuditReadsText(check));
            // Used: only the newest file's length and time were read. Not used: every file's.
            Assert(
                AuditReadCount(check, "stat:") == (check.Incremental ? 1 : 5),
                "The check at " + days + " days reads the files its answer says." + AuditReadsText(check)
            );
            return check.Incremental;
        };
        Func<double, bool> startAt = days =>
        {
            AgeAuditCheckpoint(storage, directory, days);
            return StartupAuditCheck(storage, directory).Incremental;
        };
        Assert(
            usedAt(6.9, false) && usedAt(6.9, true) && startAt(6.9),
            "A complete check under 7 days old serves a last-logon read, an append and a start."
        );
        Assert(
            !usedAt(7.1, false) && usedAt(7.1, true) && !startAt(7.1),
            "A complete check over 7 days old serves an append only: a last-logon read and a start check every file."
        );
        Assert(
            usedAt(29.9, true) && !usedAt(29.9, false),
            "A complete check under 30 days old still serves an append."
        );
        Assert(!usedAt(30.1, true), "A complete check over 30 days old makes an append check every file.");
        Assert(
            !usedAt(-0.01, true) && !usedAt(-0.01, false) && !startAt(-0.01),
            "A complete check dated in the future serves no one."
        );
        ChangeAuditCheckpoint(storage, directory, saved => saved["fullVerifiedAtUtc"] = "");
        Assert(
            !CheckWithCheckpoint(storage, directory, true).Incremental,
            "A checkpoint that names no complete check makes an append check every file."
        );

        // The same limits when another computer has added an entry: a tail read up to 30 days, then every file.
        RememberAuditHistory(storage, directory);
        AppendAuditLines(
            directory,
            new[] { NextAuditLine(lines[11], lines[11].Instant.AddMinutes(1), "DOMAIN\\operator-two", "sync check") }
        );
        AgeAuditCheckpoint(storage, directory, 29.9);
        CheckpointCheck tailRead = CheckWithCheckpoint(storage, directory, true);
        Assert(
            tailRead.Incremental && tailRead.HistoryDue != null && AuditReadCount(tailRead, "stat:") == 1,
            "With a complete check under 30 days old an append reads the added entry only." + AuditReadsText(tailRead)
        );
        AgeAuditCheckpoint(storage, directory, 30.1);
        tailRead = CheckWithCheckpoint(storage, directory, true);
        Assert(
            !tailRead.Incremental
                && tailRead.HistoryDue == null
                && (long)AuditStateField(tailRead.State, "Entries") == 13,
            "With a complete check over 30 days old an append checks every file." + AuditReadsText(tailRead)
        );

        // The exact limits, on the rule itself.
        object state = NewAuditState();
        DateTimeOffset now = new DateTimeOffset(2024, 5, 20, 12, 0, 0, TimeSpan.Zero);
        Func<TimeSpan, int, bool> recent = (age, days) =>
        {
            state
                .GetType()
                .GetField("FullVerifiedAtUtc")
                .SetValue(state, now.Subtract(age).ToString("o", CultureInfo.InvariantCulture));
            return (bool)InvokePrivate(null, "AuditFullVerificationRecent", state, now, days);
        };
        TimeSpan second = TimeSpan.FromSeconds(1);
        Assert(
            recent(TimeSpan.FromDays(7) - second, 7)
                && !recent(TimeSpan.FromDays(7), 7)
                && recent(TimeSpan.FromDays(30) - second, 30)
                && !recent(TimeSpan.FromDays(30), 30)
                && recent(TimeSpan.FromMinutes(-5), 30)
                && !recent(TimeSpan.FromMinutes(-5) - second, 30),
            "A complete check counts until it is exactly 7 or 30 days old, and not when dated over 5 minutes ahead."
        );
        Assert(
            (int)
                typeof(PortableStorage)
                    .GetField("AppendAuditFullVerificationDays", BindingFlags.NonPublic | BindingFlags.Static)
                    .GetRawConstantValue() == 30
                && (int)
                    typeof(PortableStorage)
                        .GetField("StartupAuditFullVerificationDays", BindingFlags.NonPublic | BindingFlags.Static)
                        .GetRawConstantValue() == 7,
            "The limits are 30 days for an append and 7 days for a start and a last-logon read."
        );
    }

    // ContinueAuditChain itself, inside a file: it goes on from any line end, stops at any line end, and refuses a
    // place that is not one.
    private static void RunAuditChainInsideFiles(PortableStorage storage, string parent)
    {
        string directory = TailAuditDirectory(parent, "inside files");
        List<AuditLine> lines = WriteTailHistory(directory, 3, 4);
        string[] files = AuditHistoryFiles(directory);
        string middle = Path.GetFileName(files[1]);
        byte[] bytes = File.ReadAllBytes(files[1]);
        long[] ends = Enumerable
            .Range(0, bytes.Length)
            .Where(index => bytes[index] == (byte)'\n')
            .Select(index => (long)index + 1)
            .ToArray();
        Assert(ends.Length == 4 && ends[3] == bytes.Length, "The middle file holds 4 entries, each ending its line.");
        Func<object, int, long, int, long, CheckpointCheck> read = (state, first, offset, end, lastLimit) =>
            ProbedAuditCheck(
                () =>
                {
                    InvokePrivate(storage, "ContinueAuditChain", state, files, first, offset, end, lastLimit);
                    return state;
                },
                null
            );
        List<string> whole = ExpectedAuditState(directory, lines, 0);
        for (int stop = 0; stop < ends.Length; stop++)
        {
            string history = "the history up to entry " + (stop + 1) + " of the middle file";
            object state = NewAuditState();
            CheckpointCheck part = read(state, 0, 0L, 2, ends[stop]);
            List<string> expected = ExpectedAuditState(directory, lines.Take(4 + stop + 1).ToList(), 0);
            for (int index = 0; index < expected.Count; index++)
                if (expected[index].StartsWith("stamp=" + middle + "|", StringComparison.Ordinal))
                    expected[index] =
                        "stamp="
                        + middle
                        + "|"
                        + ends[stop]
                        + expected[index].Substring(expected[index].LastIndexOf('|'));
            Assert(part.Refusal == null, "The check of " + history + " answers." + AuditReadsText(part));
            AssertSameAuditState(expected, ActualAuditState(state), history);
            CheckpointCheck rest = read(state, 1, ends[stop], 3, -1L);
            Assert(
                rest.Refusal == null
                    && part.Reads.Concat(rest.Reads)
                        .SequenceEqual(
                            new[] { files[0], files[1], files[1], files[2] }.Select(file =>
                                "stat:" + Path.GetFileName(file)
                            )
                        ),
                "Going on from " + history + " reads the middle file's length and time again." + AuditReadsText(rest)
            );
            AssertSameAuditState(whole, ActualAuditState(state), history + " and then the rest");
        }

        // Each refusal leaves nothing accepted beyond the place it started from.
        Func<long, long, string> refusal = (offset, lastLimit) =>
        {
            object state = NewAuditState();
            read(state, 0, 0L, 2, ends[1]);
            return read(state, 1, offset, 3, lastLimit).Refusal;
        };
        Assert(refusal(ends[1], -1L) == null, "Going on from the place the check stopped at is accepted.");
        Assert(
            refusal(ends[1] - 1, -1L)
                == "InvalidDataException: " + middle + " does not continue at the end of an audit entry."
                && refusal(ends[1] + 1, -1L)
                    == "InvalidDataException: " + middle + " does not continue at the end of an audit entry.",
            "A place that is not just after a line end is refused."
        );
        Assert(
            refusal(ends[0], -1L)
                == "InvalidDataException: " + middle + " contains an invalid sequence or UTC timestamp."
                && refusal(ends[2], -1L)
                    == "InvalidDataException: " + middle + " contains an invalid sequence or UTC timestamp.",
            "A line end that is not where the state stopped is refused by the entry's sequence."
        );
        Assert(
            refusal(bytes.Length + 1L, -1L)
                == "InvalidDataException: " + middle + " is shorter than the part of it that was checked before.",
            "A place past the end of the file is refused."
        );
        object stopped = NewAuditState();
        Assert(
            read(stopped, 0, 0L, 2, bytes.Length + 1L).Refusal
                == "InvalidDataException: " + middle + " is shorter than the part of it that was checked before."
                && read(NewAuditState(), 0, 0L, 2, ends[1] - 5).Refusal
                    == "InvalidDataException: " + middle + " contains invalid audit JSON.",
            "A limit past the end of the last file, or inside an entry, is refused."
        );
        Assert(
            (read(NewAuditState(), 1, ends[1], 3, -1L).Refusal ?? "").StartsWith(
                "ArgumentException: ",
                StringComparison.Ordinal
            ),
            "Going on inside a file the state does not cover is refused."
        );
        object untouched = NewAuditState();
        var refusedReads = new List<string>();
        Func<int, long, int, long, bool> outOfRange = (first, offset, end, lastLimit) =>
        {
            CheckpointCheck check = read(untouched, first, offset, end, lastLimit);
            refusedReads.AddRange(check.Reads);
            return (check.Refusal ?? "").StartsWith("ArgumentOutOfRangeException: ", StringComparison.Ordinal);
        };
        Assert(
            outOfRange(0, -1L, 3, -1L)
                && outOfRange(1, 5L, 1, -1L)
                && outOfRange(0, 0L, 3, 0L)
                && outOfRange(0, 0L, 3, -2L)
                && outOfRange(1, 0L, 1, 40L)
                && outOfRange(1, ends[1], 2, ends[1])
                && outOfRange(1, ends[1], 2, ends[0])
                && refusedReads.Count == 0,
            "A place before the start of a file, a place or a limit with no file, and a limit that leaves nothing to"
                + " read are refused before any read."
        );
        AssertSameAuditState(
            ExpectedAuditState(directory, new List<AuditLine>(), 0),
            ActualAuditState(untouched),
            "a state whose continuation was refused"
        );
    }

    // Another computer's launcher, with its own local cache and its own signing key, adds an entry to the same audit
    // folder and its own line to the anchor log. This computer's next append, in the same launcher run, reads the
    // added entry only (a tail read) and goes on from an anchor log whose newest line another key signed. What it
    // then remembers is what a complete check of the entries and of the anchor log gives.
    private static void RunTailAfterAnotherLauncher(string parent)
    {
        string folder = Path.Combine(parent, "two-launchers"),
            cache = Path.Combine(parent, "two-launchers-cache", "mappings.json"),
            otherCache = Path.Combine(parent, "two-launchers-other-cache", "mappings.json"),
            checkCache = Path.Combine(parent, "two-launchers-check-cache", "mappings.json"),
            directory = TailAuditDirectory(parent, "two-launchers"),
            anchorLog = Path.Combine(directory, "head-anchors.jsonl");
        foreach (string path in new[] { cache, otherCache, checkCache })
            Directory.CreateDirectory(Path.GetDirectoryName(path));
        WriteTailHistory(directory, 4, 3);
        string[] older = AuditHistoryFiles(directory);
        byte[] ownKey = PortableStorage.AuditSigningKeyOverrideForTests,
            otherKey;
        using (var key = new RSACryptoServiceProvider(2048))
        {
            key.PersistKeyInCsp = false;
            otherKey = key.ExportCspBlob(true);
        }
        Func<string, Dictionary<string, object>> anchorLine = line =>
            (Dictionary<string, object>)Json.DeserializeObject(line);
        using (var storage = new PortableStorage("DOMAIN\\audit-tester", cache))
        using (var other = new PortableStorage("DOMAIN\\operator-two", otherCache))
        {
            storage.Map("audit-tail", folder);
            other.Map("audit-tail", folder);
            storage.AppendAudit("audit-tail", "FIRST HERE");
            string[] own = File.ReadAllLines(anchorLog);
            string ownKeyId = (string)anchorLine(own[own.Length - 1])["publicKeyId"];
            Assert(
                SavedHistoryDue(storage, directory) == ""
                    && own.All(line => (string)anchorLine(line)["publicKeyId"] == ownKeyId)
                    && Convert.ToInt64(anchorLine(own[own.Length - 1])["entries"]) == 13,
                "This computer's first append checks the whole history and anchors all 13 entries with its own key."
            );
            PortableStorage.AuditSigningKeyOverrideForTests = otherKey;
            try
            {
                other.AppendAudit("audit-tail", "FULL ACCESS SESSION START: on another computer");
            }
            finally
            {
                PortableStorage.AuditSigningKeyOverrideForTests = ownKey;
            }
            string[] anchors = File.ReadAllLines(anchorLog);
            Dictionary<string, object> foreign = anchorLine(anchors[anchors.Length - 1]);
            Assert(
                anchors.Length > own.Length
                    && (string)foreign["actor"] == "DOMAIN\\operator-two"
                    && (string)foreign["publicKeyId"] != ownKeyId
                    && Convert.ToInt64(foreign["entries"]) == 14,
                "The other launcher added its entry and an anchor line signed with its own key."
            );

            CheckpointCheck tail = ProbedAuditCheck(
                () =>
                {
                    storage.AppendAudit("audit-tail", "SECOND HERE");
                    return null;
                },
                null
            );
            DateTimeOffset due;
            Assert(
                tail.Refusal == null
                    && !older.Any(file => tail.Reads.Contains("stat:" + Path.GetFileName(file)))
                    && DateTimeOffset.TryParse(SavedHistoryDue(storage, directory), out due),
                "This computer's next append reads only what was added, after an anchor line from another key, and marks the history as due."
                    + AuditReadsText(tail)
            );
            int foreignLines = anchors.Length;
            anchors = File.ReadAllLines(anchorLog);
            Dictionary<string, object> newest = anchorLine(anchors[anchors.Length - 1]);
            Assert(
                anchors.Length == foreignLines + 1
                    && (string)newest["publicKeyId"] == ownKeyId
                    && (string)newest["previousAnchorHash"] == (string)foreign["anchorHash"]
                    && Convert.ToInt64(newest["entries"]) == 15,
                "Its own anchor follows the other launcher's anchor line."
            );

            // A complete check of the entries and the anchor log, by a launcher that remembers nothing.
            Dictionary<string, object> remembered = SavedAuditCheckpoint(storage, directory),
                complete;
            using (var check = new PortableStorage("DOMAIN\\audit-tester", checkCache))
            {
                object full = InvokePrivate(check, "VerifyAuditAndAnchor", directory, false);
                Assert(
                    !(bool)AuditStateField(full, "Incremental") && (long)AuditStateField(full, "Entries") == 15,
                    "The complete check reads all 15 entries."
                );
                complete = SavedAuditCheckpoint(check, directory);
            }
            foreach (string key in complete.Keys)
            {
                if (key == "verifiedAtUtc" || key == "fullVerifiedAtUtc" || key == "historyDueSinceUtc")
                    continue;
                Assert(
                    Json.Serialize(remembered[key]) == Json.Serialize(complete[key]),
                    "After the tail read behind another launcher's anchor line, this computer remembers the same "
                        + key
                        + " as a complete check gives: "
                        + Json.Serialize(remembered[key])
                        + " / "
                        + Json.Serialize(complete[key])
                );
            }
            Assert(
                Convert.ToInt64(remembered["entries"]) == 15
                    && Convert.ToInt64(remembered["anchoredEntries"]) == 15
                    && (string)remembered["anchorHash"] == (string)newest["anchorHash"],
                "What is remembered covers every entry and the newest anchor. " + Json.Serialize(remembered)
            );
        }
    }

    // The newest audit file cannot be opened while an append has to read the entries another computer added to it. The
    // append fails with a file error after its tries, nothing is appended, and the saved checkpoint is left exactly as
    // it was. The append after that reads the added entry and goes on.
    private static void RunTailNewestFileHeld(string parent)
    {
        string folder = Path.Combine(parent, "newest-held"),
            cache = Path.Combine(parent, "newest-held-cache", "mappings.json"),
            directory = TailAuditDirectory(parent, "newest-held");
        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        WriteTailHistory(directory, 3, 3);
        using (var storage = new PortableStorage("DOMAIN\\audit-tester", cache))
        {
            storage.Map("audit-tail", folder);
            storage.AppendAudit("audit-tail", "FIRST HERE");
            WriteAuditElsewhere(directory, "FULL ACCESS SESSION START");
            string[] files = AuditHistoryFiles(directory);
            string newest = files[files.Length - 1],
                path = AuditCheckpointPath(storage, directory);
            byte[] saved = File.ReadAllBytes(path),
                log = File.ReadAllBytes(newest);
            CheckpointCheck held;
            using (new FileStream(newest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                held = ProbedAuditCheck(
                    () =>
                    {
                        storage.AppendAudit("audit-tail", "SECOND HERE");
                        return null;
                    },
                    null
                );
            Assert(
                held.Refusal != null
                    && held.Refusal.StartsWith("IOException: ", StringComparison.Ordinal)
                    && AuditReadCount(held, "list:") == 3
                    && held.Reads.All(read =>
                        read == "list:" + directory || read == "stat:" + Path.GetFileName(newest)
                    ),
                "An append that cannot open the newest audit file fails with a file error after three tries, and reads no older file."
                    + AuditReadsText(held)
            );
            Assert(
                File.ReadAllBytes(path).SequenceEqual(saved) && File.ReadAllBytes(newest).SequenceEqual(log),
                "The saved checkpoint and the audit file are exactly as they were."
            );
            CheckpointCheck after = ProbedAuditCheck(
                () =>
                {
                    storage.AppendAudit("audit-tail", "SECOND HERE");
                    return null;
                },
                null
            );
            DateTimeOffset due;
            Assert(
                after.Refusal == null
                    && !files.Take(files.Length - 1).Any(file => after.Reads.Contains("stat:" + Path.GetFileName(file)))
                    && DateTimeOffset.TryParse(SavedHistoryDue(storage, directory), out due)
                    && Convert.ToInt64(SavedAuditCheckpoint(storage, directory)["entries"]) == 12,
                "Once the file can be opened, the next append reads the added entry only and goes on from the kept checkpoint."
                    + AuditReadsText(after)
            );
        }
    }

    private static void RunAuditTailRead(string parent)
    {
        string folder = Path.Combine(parent, "audit-tail"),
            cache = Path.Combine(parent, "audit-tail-cache", "mappings.json");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        using (var storage = new PortableStorage("DOMAIN\\audit-tester", cache))
        {
            RunAuditChainInsideFiles(storage, folder);
            RunTailReadsAccepted(storage, folder);
            RunTailReadsRefused(storage, folder);
            RunTailShareErrors(storage, folder);
            RunTailUndecodableCheckpoint(storage, folder);
            RunTailOlderCheckpoint(storage, folder);
            RunTailAgeLimits(storage, folder);
        }
        RunTailMarkLifecycle(folder);
        RunTailChangeCaughtAtStart(folder);
        RunTailAfterAnotherLauncher(folder);
        RunTailNewestFileHeld(folder);
    }
}
