using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// The times of a Commit's steps at the end of its audit line (PortableCommitTimes.cs). They measure one Commit and change
// nothing about it: the system-folder operations are the ones made without them. All names are synthetic.
internal static partial class PortableStorageTests
{
    private static readonly Regex CommitTimesText = new Regex(
        @"^; COMMIT TIMES(?<later> \(resumed, last run only\))?: total (?<total>\d+\.\d) s"
            + @"(?: \((?<steps>[^()]+)\))?(?:; side by side: (?<beside>[^;]+))?(?:; (?<files>\d+) small files (?<time>\d+\.\d)(?<added> added up)?"
            + @"(?: \(write (?<write>\d+\.\d), (?<new>\d+) new (?<placed>\d+\.\d), (?<replaced>\d+) replaced (?<replace>\d+\.\d), read back (?<read>\d+\.\d), rest (?<rest>\d+\.\d)\))?)?"
            + @"(?:; after the last COMMIT line: audit (?<audit>\d+\.\d), marker (?<marker>\d+\.\d), lock (?<lock>\d+\.\d)(?:, catalog (?<catalog>\d+\.\d))?(?:, backup (?<backup>\d+\.\d))?(?:, (?<late>\d+) small files (?<latetime>\d+\.\d))?)?$",
        RegexOptions.CultureInvariant
    );

    private static double CommitSeconds(string text)
    {
        return Double.Parse(text, CultureInfo.InvariantCulture);
    }

    // The times at the end of a COMMIT line; the line without them is answered in plain.
    private static Match CommitTimesOf(string line, out string plain)
    {
        int at = line.IndexOf("; COMMIT TIMES", StringComparison.Ordinal);
        Assert(at > 0 && line.Length <= 500, "The COMMIT line has its times and fits: " + line);
        plain = line.Substring(0, at);
        Match times = CommitTimesText.Match(line.Substring(at));
        Assert(times.Success, "The times read as they should: " + line);
        return times;
    }

    private static string WithoutCommitTimes(string line, bool resumed)
    {
        string plain;
        Match times = CommitTimesOf(line, out plain);
        Assert(times.Groups["later"].Success == resumed, "The line says whether the job was resumed: " + line);
        return plain;
    }

    private static Dictionary<string, double> CommitTimesSteps(Match times)
    {
        return times
            .Groups["steps"]
            .Value.Split(new[] { ", " }, StringSplitOptions.None)
            .ToDictionary(
                item => item.Substring(0, item.LastIndexOf(' ')),
                item => CommitSeconds(item.Substring(item.LastIndexOf(' ') + 1))
            );
    }

    // The steps, "rest" included, are the whole Commit; each number is rounded by itself.
    private static void AssertCommitTimesAddUp(Match times, string line)
    {
        Dictionary<string, double> steps = CommitTimesSteps(times);
        Assert(
            Math.Abs(steps.Values.Sum() - CommitSeconds(times.Groups["total"].Value))
                <= 0.05 * (steps.Count + 1) + 1e-6,
            "The steps add up to the total: " + line
        );
    }

    private static void RunCommitTimes(string parent)
    {
        RunCommitTimesTexts();
        RunCommitTimesJob(parent);
        RunCommitTimesRunner(parent);
        RunCommitTimesLineAgain(parent);
        RunCommitTimesForeground(parent);
    }

    // Made-up times: the wording, what is left out first, and the longest values.
    private static void RunCommitTimesTexts()
    {
        BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        Type type = typeof(PortableStorage).GetNestedType("CommitTimes", BindingFlags.NonPublic);
        string[] names = (string[])type.GetField("Steps", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        double[] beside = null;
        Func<bool, bool, double[], double[], long[], string[]> texts = (background, later, steps, file, ending) =>
        {
            object times = Activator.CreateInstance(
                type,
                hidden,
                null,
                new object[] { "C:\\share", background, 0L },
                null
            );
            Func<double, long> ticks = seconds => (long)(seconds * Stopwatch.Frequency);
            var kept = (Dictionary<string, long>)type.GetField("ticks", hidden).GetValue(times);
            for (int index = 0; index < names.Length; index++)
                kept[names[index]] = ticks(steps[index]);
            type.GetField("step", hidden).SetValue(times, "ended");
            type.GetField("LaterRun", hidden).SetValue(times, later);
            type.GetField("files", hidden).SetValue(times, (int)file[0]);
            type.GetField("newFiles", hidden).SetValue(times, (int)file[5]);
            type.GetField("fileTicks", hidden).SetValue(times, ticks(file.Skip(1).Sum() - file[5]));
            var stages = (Dictionary<string, long>)type.GetField("fileStages", hidden).GetValue(times);
            stages["write"] = ticks(file[1]);
            stages["replace"] = ticks(file[2]);
            stages["readBack"] = ticks(file[3]);
            stages["new"] = ticks(file[6]);
            if (beside != null)
                type.GetField("beside", hidden)
                    .SetValue(
                        times,
                        new List<KeyValuePair<string, long>>
                        {
                            new KeyValuePair<string, long>("receipts", ticks(beside[0])),
                            new KeyValuePair<string, long>("sections", ticks(beside[1])),
                        }
                    );
            return (string[])
                type.GetMethod("Texts", hidden)
                    .Invoke(
                        times,
                        new object[]
                        {
                            // The sixth is a number of files, not a time.
                            ending == null
                                ? null
                                : ending.Select((item, index) => index == 5 ? item : ticks(item)).ToArray(),
                        }
                    );
        };
        double[] usual =  { 19.2, 0.4, 0, 4.1, 2.2, 18.2, 0, 22.5, 54.6, 18.2, 54.6, 54.6, 54.6, 14.2, 0.5 },
            files =  { 14, 51.8, 108, 14, 0.3, 8, 81 };
        string[] job = texts(true, false, usual, files, new long[] { 14, 5, 19, 0, 0, 0, 0 });
        const string small =
            "; 14 small files 255.1 (write 51.8, 8 new 81.0, 6 replaced 108.0, read back 14.0, rest 0.3)";
        Assert(
            job[0]
                == "; COMMIT TIMES: total 317.9 s (hand-off 19.2, preparation 0.4, start-up checks 0.0, lock 4.1, records"
                    + " check 2.2, marker 18.2, moves 0.0, documents 22.5, receipts 54.6, sections 18.2, records 54.6,"
                    + " catalog 54.6, backup 54.6, audit 14.2, finish 0.5)"
                    + small
                    + "; after the last COMMIT line: audit 14.0, marker 5.0, lock 19.0",
            "The fullest text names every step, the small files and the end of the Commit before. " + job[0]
        );
        string made = texts(true, false, usual, files, new long[] { 14, 5, 19, 36, 0, 0, 0 })[0];
        Assert(
            made == job[0] + ", backup 36.0",
            "A backup that was made again after the line has its own word, and is not told as the lock. " + made
        );
        // The late copies of the Commit before: they stay when the parts of the small files have no room.
        string[] late = texts(true, false, usual, files, new long[] { 14, 5, 19, 54, 55, 6, 108 });
        const string lateEnding =
            "; after the last COMMIT line: audit 14.0, marker 5.0, lock 19.0, catalog 55.0, backup 54.0, 6 small files 108.0";
        Assert(
            late[0] == job[0].Substring(0, job[0].IndexOf("; after", StringComparison.Ordinal)) + lateEnding
                && late.First(item => item.Length <= 278).EndsWith(lateEnding)
                && late.First(item => item.Length <= 278).Contains("; 14 small files 255.1; after ")
                && CommitTimesSteps(CommitTimesText.Match(late.First(item => item.Length <= 278))).Count >= 4,
            "The late copies are told after the line. " + late.First(item => item.Length <= 278)
        );
        Assert(late.All(item => CommitTimesText.IsMatch(item)), "Every one of these texts reads the same way.");
        // The end of the line of a job with two Documents: the room is 500 less its 222 characters.
        string fits = job.First(item => item.Length <= 278);
        Assert(
            fits
                == "; COMMIT TIMES: total 317.9 s (hand-off 19.2, lock 4.1, marker 18.2, documents"
                    + " 22.5, receipts 54.6, sections 18.2, records 54.6, catalog 54.6, backup 54.6, audit 14.2, rest 3.1)"
                    + small,
            "Without the room the end of the Commit before goes first, then the shortest steps are added up. " + fits
        );
        string[] page = texts(false, false, usual, files, null);
        Assert(
            page[0].Contains("(start 19.2, ") && !page.Any(item => item.Contains("after the last")),
            "A foreground Commit has no hand-off. " + page[0]
        );
        Assert(
            job.Concat(page).All(item => CommitTimesText.IsMatch(item))
                && page.Last() == "; COMMIT TIMES: total 317.9 s",
            "Every text reads the same way, down to the total alone."
        );
        // Two other threads wrote files too. The steps and the total stay those of the Commit's own thread.
        beside = new[] { 54.6, 18.2 };
        string[] shared = texts(true, false, usual, files, new long[] { 14, 5, 19, 0, 0, 0, 0 });
        Assert(
            shared[0] == job[0].Replace("finish 0.5)", "finish 0.5); side by side: receipts 54.6, sections 18.2"),
            "The line says what was written beside the steps. " + shared[0]
        );
        Assert(
            shared.All(item => CommitTimesText.IsMatch(item))
                && shared
                    .Take(shared.Length - 1)
                    .All(item => item.Contains("; side by side: receipts 54.6, sections 18.2"))
                && shared.Last() == "; COMMIT TIMES: total 317.9 s"
                && shared.First(item => item.Length <= 278).Contains(" small files 255.1 ("),
            "It says so in every text but the shortest. " + shared.First(item => item.Length <= 278)
        );
        shared = texts(true, false, usual, new[] { 14, 151.8, 108, 14, 0.3, 8, 81 }, null);
        Assert(
            shared[0].Contains("; 14 small files 355.1 added up (write 151.8"),
            "Files that took longer than the Commit, as they were written at the same time, are said to be added up. "
                + shared[0]
        );
        // A computer that slept for weeks inside every step, and a Commit of very many files.
        foreach (double[] helpers in new[] { null, new[] { 9999999.9, 9999999.9 } })
        {
            beside = helpers;
            double[] weeks = Enumerable.Repeat(9999999.9, names.Length).ToArray();
            string[] longest = texts(
                true,
                true,
                weeks,
                new[] { 999999, 9999999.9, 9999999.9, 9999999.9, 9999999.9, 499999, 9999999.9 },
                new long[] { 9999999, 9999999, 9999999, 9999999, 9999999, 999999, 9999999 }
            );
            foreach (int room in new[] { 278, 200, 100, 60 })
            {
                string text = longest.FirstOrDefault(item => item.Length <= room);
                Assert(
                    text != null
                        && CommitTimesText.IsMatch(text)
                        && text.StartsWith("; COMMIT TIMES (resumed, last run only): total "),
                    "The longest times still fit in " + room + " characters. " + text
                );
            }
            Assert(
                longest.First(item => item.Length <= 278).Contains(" small files "),
                "With usual room they keep the small files."
            );
            Assert(
                longest.All(item => item.Length <= 500),
                "No text is longer than an audit entry, which the page also refuses."
            );
        }
    }

    private static string CommitTimesUserRequest(CommitJobFixture fixture, string last)
    {
        var request = (Dictionary<string, object>)Json.DeserializeObject(Encoding.UTF8.GetString(fixture.Request));
        ((Dictionary<string, object>)((object[])((Dictionary<string, object>)request["database"])["users"])[0])[
            "last"
        ] = last;
        return Json.Serialize(request);
    }

    // A background Commit with waits in known steps, the next one, which tells the end of the first, and one whose line
    // has warnings and no room.
    private static void RunCommitTimesJob(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-times-job", out storage);
        using (storage)
        {
            PortableStorage.AfterPublicationEvidenceCopyForTests = relative => Thread.Sleep(400);
            PortableStorage.BeforeCommitJobPublishForTests = id => Thread.Sleep(300);
            PortableStorage.AfterCommitJobAuditForTests = id => Thread.Sleep(500);
            string[] touches;
            string line;
            try
            {
                long asked = Stopwatch.GetTimestamp();
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                Thread.Sleep(200);
                PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock);
                options.RequestStart = asked;
                options.KeepLease = true;
                ShareTouchProbe.Start();
                try
                {
                    Assert(
                        storage.RunCommitJobOnce(fixture.SystemId, options).Outcome
                            == PortableStorage.CommitJobRunOutcome.Completed,
                        "The timed job completes."
                    );
                }
                finally
                {
                    touches = ShareTouchProbe.Stop(fixture.Shared);
                }
                line = CommitJobAuditLines(storage, fixture.SystemId, job.JobId).Single();
                string plain;
                Match times = CommitTimesOf(line, out plain);
                Dictionary<string, double> steps = CommitTimesSteps(times);
                Assert(
                    plain == "COMMIT LOCAL WORKSPACE: " + CommitAuditEvidenceText + "; job " + job.JobId
                        && !times.Groups["later"].Success
                        && !times.Groups["audit"].Success,
                    "The line keeps all its words, and the first Commit tells of no earlier one. " + line
                );
                AssertCommitTimesAddUp(times, line);
                Assert(
                    steps["hand-off"] >= 0.5
                        && steps["documents"] >= 0.8
                        && CommitSeconds(times.Groups["total"].Value) < 60,
                    "Each wait is in its own step. " + line
                );
                int written = touches.Count(item => item.StartsWith("write ", StringComparison.Ordinal)),
                    late = touches.Count(item =>
                        item.StartsWith("write ", StringComparison.Ordinal)
                        && (
                            item.Contains("catalog-heads.json")
                            || item.Contains("\\backup\\")
                            || item.EndsWith("catalog-" + CommitJobManifestHash(fixture) + ".json")
                        )
                    );
                Assert(
                    Int32.Parse(times.Groups["files"].Value) == written - late && written >= 14 && late == 6,
                    "The line counts the small files written before it, " + (written - late) + ". " + line
                );
                PortableStorage.AfterPublicationEvidenceCopyForTests = null;
                PortableStorage.BeforeCommitJobPublishForTests = null;
                PortableStorage.AfterCommitJobAuditForTests = null;

                // Commit Session: the runner gives the lock back after the job, and that belongs to the end as well.
                storage.AddCommitLockEnding(fixture.SystemId, job, Stopwatch.GetTimestamp() - 7 * Stopwatch.Frequency);
                Assert(
                    storage.HandCommitJobLeaseBack(fixture.SystemId, job.JobId, CommitJobPageSession),
                    "The page has Full Access again."
                );
                fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, "Second"));
                PortableStorage.CommitJob next = StartCommitJob(storage, fixture);
                Assert(
                    storage.RunCommitJobOnce(fixture.SystemId, options).Outcome
                        == PortableStorage.CommitJobRunOutcome.Completed,
                    "The next job completes."
                );
                line = CommitJobAuditLines(storage, fixture.SystemId, next.JobId).Single();
                times = CommitTimesOf(line, out plain);
                Assert(
                    CommitSeconds(times.Groups["audit"].Value) >= 0.5
                        && CommitSeconds(times.Groups["lock"].Value) >= 7
                        && CommitSeconds(times.Groups["marker"].Value) < 7,
                    "The next COMMIT line tells what the first job did after its own. " + line
                );
                Assert(
                    times.Groups["late"].Value == "6",
                    "It also tells the small files that the first job wrote after its line. " + line
                );
                AssertCommitTimesAddUp(times, line);
                AssertCommitAuditChain(storage, fixture.SystemId, "after both Commits");
            }
            finally
            {
                PortableStorage.AfterPublicationEvidenceCopyForTests = null;
                PortableStorage.BeforeCommitJobPublishForTests = null;
                PortableStorage.AfterCommitJobAuditForTests = null;
            }

            // A line that is full stays as it is.
            MethodInfo with = typeof(PortableStorage).GetMethod(
                "WithCommitTimes",
                BindingFlags.NonPublic | BindingFlags.Instance
            );
            FieldInfo recorder = typeof(PortableStorage).GetField(
                "commitTimes",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            Assert(recorder.GetValue(null) == null, "No Commit is timed after it ended.");
            Type type = typeof(PortableStorage).GetNestedType("CommitTimes", BindingFlags.NonPublic);
            var full = new PortableStorage.CommitJob
            {
                JobId = "abc",
                SystemId = fixture.SystemId,
                S3Result = new PortableStorage.CommitJobS3Result(),
            };
            foreach (int length in new[] { 480, 460, 300, 900 })
            {
                recorder.SetValue(
                    null,
                    Activator.CreateInstance(
                        type,
                        BindingFlags.NonPublic | BindingFlags.Instance,
                        null,
                        new object[] { fixture.Shared, true, 0L },
                        null
                    )
                );
                try
                {
                    string words = "COMMIT LOCAL WORKSPACE: x; job abc; " + new string('w', length - 36),
                        told = (string)with.Invoke(storage, new object[] { words, full });
                    Assert(
                        length == 300
                            ? told.StartsWith(words + "; COMMIT TIMES", StringComparison.Ordinal) && told.Length <= 500
                            : told == words,
                        "Times are added only where they fit. " + told
                    );
                    Assert(
                        PortableStorage.IsCommitJobAuditLineFor(told, "abc"),
                        "The line still names its job. " + told
                    );
                }
                finally
                {
                    recorder.SetValue(null, null);
                }
            }
        }
    }

    // The runner starts every job and gives its lock back: the start of the request, the lock given back and a second run
    // must reach the line through it.
    private static void RunCommitTimesRunner(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-times-runner", out storage);
        CommitJobStartupEntry entry = TestStartupEntry("commit-times");
        using (storage)
        {
            var runner = new CommitJobRunner(storage)
            {
                Options = () =>
                {
                    PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock);
                    options.SlotWait = TimeSpan.Zero;
                    return options;
                },
                Startup = entry,
                // Asked once for each job that completed, while its lock is given back.
                SessionWantsLease = () =>
                {
                    Thread.Sleep(1200);
                    return true;
                },
            };
            Func<string, long, string> start = (last, asked) =>
            {
                if (last != null)
                    fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, last));
                PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
                Assert(
                    runner.Start(
                        fixture.SystemId,
                        job.JobId,
                        job.MappedPath,
                        false,
                        CommitJobPageSession,
                        commitRequestStart: asked
                    ),
                    "The runner starts the job."
                );
                return job.JobId;
            };
            Func<string, string> ended = job =>
            {
                WaitUntil(() => !runner.Active, 90, "the timed job completes");
                Assert(
                    Convert.ToString(RunnerStatus(runner, fixture.SystemId)["outcome"]) == "completed",
                    "The timed job completed."
                );
                return CommitJobAuditLines(storage, fixture.SystemId, job).SingleOrDefault();
            };
            try
            {
                string plain,
                    line = ended(start(null, Stopwatch.GetTimestamp() - 30 * Stopwatch.Frequency));
                Match times = CommitTimesOf(line, out plain);
                Assert(
                    CommitTimesSteps(times)["hand-off"] >= 30 && !times.Groups["later"].Success,
                    "The hand-off begins with the request in the launcher. " + line
                );

                // Nothing to publish: no line, and nothing added to the times after the first job's line.
                Assert(ended(start(null, 0)) == null, "A job without changes writes no line.");
                line = ended(start("Second", 0));
                times = CommitTimesOf(line, out plain);
                double given = CommitSeconds(times.Groups["lock"].Value);
                Assert(
                    given >= 1.2 && given < 2.4,
                    "The lock given back is told once, for the job that wrote the line before. " + line
                );

                // A run that pauses before it publishes: the next one is not the whole Commit.
                SemaphoreSlim slot = storage.StorageQueue(fixture.SystemId);
                slot.Wait();
                string paused;
                try
                {
                    paused = start("Third", Stopwatch.GetTimestamp() - 30 * Stopwatch.Frequency);
                    WaitUntil(
                        () => Convert.ToString(RunnerStatus(runner, fixture.SystemId)["error"]).Contains("busy"),
                        30,
                        "the job waits for its turn"
                    );
                }
                finally
                {
                    slot.Release();
                }
                runner.RetryNow();
                line = ended(paused);
                times = CommitTimesOf(line, out plain);
                Assert(
                    times.Groups["later"].Success && CommitSeconds(times.Groups["total"].Value) < 30,
                    "The line of a second run says so, and does not count from the request. " + line
                );
            }
            finally
            {
                entry.Delete();
            }
        }
    }

    // The audit log does not answer when the job writes its line: the line written later keeps the times of the run that
    // published. Then the backup, which is made after the line, is told as the backup, not as the lock.
    private static void RunCommitTimesLineAgain(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-times-again", out storage);
        string log = Path.Combine(fixture.Shared, "System", "Audit Logs"),
            aside = Path.Combine(parent, "commit-times-again-log");
        using (storage)
        {
            Func<string, int, PortableStorage.CommitJobRunResult> run = (last, minutes) =>
            {
                if (last != null)
                {
                    fixture.Request = Encoding.UTF8.GetBytes(CommitTimesUserRequest(fixture, last));
                    StartCommitJob(storage, fixture);
                }
                PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock.AddMinutes(minutes));
                options.KeepLease = true;
                options.LaterRun = minutes > 0;
                PortableStorage.CommitJobRunResult result = storage.RunCommitJobOnce(fixture.SystemId, options);
                if (result.Outcome == PortableStorage.CommitJobRunOutcome.Completed)
                    Assert(
                        storage.HandCommitJobLeaseBack(fixture.SystemId, result.Job.JobId, CommitJobPageSession),
                        "The page has Full Access again."
                    );
                return result;
            };
            Func<PortableStorage.CommitJobRunResult, Match> told = result =>
            {
                Assert(
                    result.Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                    "The job completes. " + result.Message
                );
                string plain;
                return CommitTimesOf(
                    CommitJobAuditLines(storage, fixture.SystemId, result.Job.JobId).Single(),
                    out plain
                );
            };
            try
            {
                Assert(
                    run("Zero", 0).Outcome == PortableStorage.CommitJobRunOutcome.Completed,
                    "The first job completes."
                );
                PortableStorage.BeforeCommitJobPublishForTests = id => Thread.Sleep(700);
                PortableStorage.BeforeCommitJobAuditForTests = id =>
                {
                    Directory.Move(log, aside);
                    File.WriteAllText(log, "not a folder");
                };
                PortableStorage.CommitJobRunResult failed = run("First", 0);
                PortableStorage.BeforeCommitJobPublishForTests = null;
                PortableStorage.BeforeCommitJobAuditForTests = null;
                File.Delete(log);
                Directory.Move(aside, log);
                Assert(
                    failed.Outcome == PortableStorage.CommitJobRunOutcome.Paused && failed.Job.ManifestCommitted,
                    "The job published and could not write its line. " + failed.Message
                );
                Match times = told(run(null, 5));
                Assert(
                    CommitTimesSteps(times)["hand-off"] >= 0.7
                        && Int32.Parse(times.Groups["files"].Value) > 0
                        && times.Groups["audit"].Success
                        && !times.Groups["later"].Success,
                    "The line keeps the times of the run that published and of the Commit before. " + times.Value
                );

                PortableStorage.StageReachedForTests = stage =>
                {
                    if (stage == "commit-backup")
                        Thread.Sleep(1500);
                };
                told(run("Second", 0));
                PortableStorage.StageReachedForTests = null;
                times = told(run("Third", 0));
                Assert(
                    times.Groups["backup"].Success
                        && CommitSeconds(times.Groups["backup"].Value) >= 1
                        && CommitSeconds(times.Groups["lock"].Value) < 1,
                    "The backup made after the line is not told as the lock. " + times.Value
                );
                AssertCommitAuditChain(storage, fixture.SystemId, "after the line was written again");
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
                PortableStorage.BeforeCommitJobPublishForTests = null;
                PortableStorage.BeforeCommitJobAuditForTests = null;
                PortableStorage.StageReachedForTests = null;
            }
        }
    }

    // A foreground Commit answers the texts, the same request sent again gets the same answer, and the system folder sees
    // the operations of a Commit that is not timed. Files written side by side come in any order.
    private static void RunCommitTimesForeground(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "commit-times-page");
        try
        {
            Func<string[], string> kinds = touches =>
                String.Join(
                    "\n",
                    touches
                        .Select(item =>
                            Regex
                                .Replace(item, @"[0-9a-f]{24,}|\d{4}-\d\d-\d\dT[0-9-]+Z", "#", RegexOptions.IgnoreCase)
                                .Replace("_Six_", "_Two_")
                        )
                        .OrderBy(item => item, StringComparer.Ordinal)
                );
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: first", "One");
            string answer = null;
            byte[] records = fixture.Records();
            string[] timed = UploadTouches(fixture, () => answer = fixture.Send("POST", "workspace-publish", records));
            AssertAnswered(answer, "The timed Commit");
            string[] texts = ((object[])Decode(ResponseBody(answer))["commitTimes"]).Cast<string>().ToArray();
            Match times = CommitTimesText.Match(texts[0]);
            Assert(times.Success && CommitTimesSteps(times).Count == 15, "The answer has the times. " + texts[0]);
            AssertCommitTimesAddUp(times, texts[0]);
            Assert(
                Int32.Parse(times.Groups["files"].Value)
                    == timed.Count(item => item.StartsWith("write ", StringComparison.Ordinal)),
                "They count the small files. " + texts[0]
            );
            Assert(
                !Decode(ResponseBody(fixture.Send("POST", "workspace-publish", records))).ContainsKey("commitTimes"),
                "A Commit that found nothing to do tells no times."
            );
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: second", "Two");
            records = fixture.Records();
            string[] plain = UploadTouches(
                fixture,
                () => answer = fixture.Storage.PublishWorkspace(UploadSystem, records)
            );
            Assert(!Decode(answer).ContainsKey("commitTimes"), "Without the route nothing is timed.");
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: third", "Six");
            records = fixture.Records();
            timed = UploadTouches(
                fixture,
                () => answer = fixture.Storage.PublishForSession(UploadSystem, records, "e2e-session")
            );
            Assert(
                kinds(timed) == kinds(plain),
                "Timing adds no operation in the system folder.\n" + kinds(timed) + "\n---\n" + kinds(plain)
            );
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }
}
