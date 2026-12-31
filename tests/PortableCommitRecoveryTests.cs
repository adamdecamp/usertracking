using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

// What a stop or a file that cannot be read for a moment leaves of the list of added files (PortableReceiptList.cs) and
// of the recovery record of the records file (DropUnneededRecordsJournal). All names are synthetic.
internal static partial class PortableStorageTests
{
    private const string ReceiptWarning = "was damaged or out of date for ",
        ReceiptLeftOut = "1 file(s) that changed or cannot be checked on this computer were left out of the list",
        ReceiptKept = "1 file(s) that cannot be checked on this computer kept their entries in the list";

    private static void RunCommitRecovery(string parent)
    {
        RunReceiptListStopped(parent);
        RunReceiptListHeldOnce(parent);
        RunReceiptListHeld(parent);
        RunReceiptSectionDamaged(parent);
        RunReceiptListTorn(parent);
        RunReceiptFileHeld(parent);
        RunReceiptReplaced(parent);
        RunReceiptPathRefused(parent);
        RunReceiptPathTooLong(parent);
        RunReceiptFolderIsFile(parent);
        RunReceiptListOldFormat(parent);
        RunRecordsJournalKept(parent);
        RunRecordsJournalUnneeded(parent);
        RunRecordsJournalsTwo(parent);
        RunRecordsHashUnread(parent);
        RunCommitRecoveryJob(parent);
    }

    // A background Commit pauses on both faults, and its next run finishes it.
    private static void RunCommitRecoveryJob(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "rj-job", out storage);
        using (storage)
        {
            string list = Path.Combine(fixture.Shared, "System", "Publication Receipts", "published-evidence.json"),
                catalog = GateCatalog(fixture.Shared);
            byte[] empty = Encoding.UTF8.GetBytes(
                "{\"version\":1,\"storageFormat\":\"organization-sharded-v1\",\"shards\":[]}"
            );
            Directory.CreateDirectory(Path.GetDirectoryName(list));
            File.WriteAllBytes(list, empty);
            File.WriteAllText(list + ".sha256", Sha256(empty) + "  published-evidence.json");
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            PortableStorage.CommitJobRunResult run = null;
            WhileHeld(list + ".sha256", false, () => run = RunCommitJobWith(storage, fixture.SystemId, 0));
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && run.Message.Contains("cannot be checked right now")
                    && File.ReadAllBytes(list).SequenceEqual(empty),
                "The job pauses while the list cannot be read. " + run.Message
            );
            FileStream held = null;
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage != "manifest-write-before-checksum")
                    return;
                PortableStorage.StageReachedForTests = null;
                held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.None);
                PortableStorage.FailAfterStageForTests = stage;
            };
            try
            {
                run = RunCommitJobWith(storage, fixture.SystemId, 1);
            }
            finally
            {
                PortableStorage.StageReachedForTests = null;
                PortableStorage.FailAfterStageForTests = null;
                if (held != null)
                    held.Dispose();
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Paused && RecordsJournals(fixture.Shared) == 1,
                "The job pauses with the recovery record kept. " + run.Outcome + " " + run.Message
            );
            run = RunCommitJobWith(storage, fixture.SystemId, 5);
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && RecordsJournals(fixture.Shared) == 0
                    && CommitJobAuditLines(storage, fixture.SystemId, job.JobId).Length == 1
                    && File.ReadAllText(catalog + ".sha256").StartsWith(Sha256(File.ReadAllBytes(catalog))),
                "The next run finishes the Commit. " + run.Message
            );
        }
    }

    private static string ReceiptFile(UploadFixture fixture, string name)
    {
        return Path.Combine(fixture.Shared, "System", "Publication Receipts", name);
    }

    private static string ReceiptList(UploadFixture fixture)
    {
        return ReceiptFile(fixture, "published-evidence.json");
    }

    // A committed system with a Document for each tag.
    private static UploadFixture NewReceiptFixture(string parent, string name, params string[] tags)
    {
        UploadFixture fixture = NewUploadFixture(parent, name);
        ReceiptCommit(fixture, tags);
        AssertReceipts(fixture, name + ": the first Commits", tags);
        return fixture;
    }

    private static string ReceiptCommit(UploadFixture fixture, params string[] tags)
    {
        SendUserWithDocuments(fixture, "user-1", "MODIFY USER: " + String.Join(" ", tags), tags);
        string answer = fixture.Send("POST", "workspace-publish", fixture.Records());
        AssertAnswered(answer, "The Commit of " + String.Join(", ", tags));
        return answer;
    }

    // The entries of the list, by path. The list and each section must have the hashes that are kept for them.
    private static Dictionary<string, Dictionary<string, object>> Receipts(UploadFixture fixture)
    {
        byte[] list = File.ReadAllBytes(ReceiptList(fixture));
        Assert(
            File.ReadAllText(ReceiptList(fixture) + ".sha256").StartsWith(Sha256(list), StringComparison.Ordinal),
            "The list has its own checksum."
        );
        var result = new Dictionary<string, Dictionary<string, object>>();
        foreach (Dictionary<string, object> section in (object[])Decode(Encoding.UTF8.GetString(list))["shards"])
        {
            byte[] bytes = File.ReadAllBytes(ReceiptFile(fixture, "Organization Shards\\" + section["file"]));
            Assert(Sha256(bytes) == (string)section["sha256"], "Each section has the hash the list gives.");
            foreach (Dictionary<string, object> item in (object[])Decode(Encoding.UTF8.GetString(bytes))["items"])
                result.Add((string)item["path"], item);
        }
        return result;
    }

    private static string[] ReceiptUnknown(UploadFixture fixture)
    {
        return (
            (object[])Decode(fixture.Storage.ScanWithJournal(UploadSystem, "receipt-rules", true, null, true))["items"]
        )
            .Cast<Dictionary<string, object>>()
            .Where(item => (bool)item["externalSharedAddition"])
            .Select(item => (string)item["path"])
            .ToArray();
    }

    private static void AssertReceipts(UploadFixture fixture, string name, params string[] tags)
    {
        Dictionary<string, Dictionary<string, object>> receipts = Receipts(fixture);
        string[] expected = tags.Select(tag => UploadFolder + UploadName(tag)).OrderBy(path => path).ToArray();
        Assert(
            receipts.Keys.OrderBy(path => path).SequenceEqual(expected)
                && receipts.All(item =>
                    (string)item.Value["sha256"]
                    == Sha256(File.ReadAllBytes(Path.Combine(fixture.Shared, item.Key.Replace('/', '\\'))))
                ),
            name + ": the list names each Document with its hash: " + String.Join("; ", receipts.Keys)
        );
        string[] unknown = ReceiptUnknown(fixture);
        Assert(unknown.Length == 0, name + ": a Full Rescan knows every file: " + String.Join("; ", unknown));
    }

    private static void RunReceiptListStopped(string parent)
    {
        UploadFixture fixture = NewReceiptFixture(parent, "rl-stop", "A", "B");
        try
        {
            // What a stop between the list and its checksum file leaves.
            byte[] earlier = File.ReadAllBytes(ReceiptList(fixture) + ".sha256");
            ReceiptCommit(fixture, "C");
            File.WriteAllBytes(ReceiptList(fixture) + ".sha256", earlier);
            Assert(ReceiptUnknown(fixture).Length == 0, "After that stop a Full Rescan knows every file.");
            string answer = ReceiptCommit(fixture, "D");
            AssertReceipts(fixture, "The Commit after that stop", "A", "B", "C", "D");
            Assert(!answer.Contains(ReceiptWarning), "Every section was whole, so nothing was made again: " + answer);

            // The same without the checksum file.
            File.Delete(ReceiptList(fixture) + ".sha256");
            Assert(ReceiptUnknown(fixture).Length == 0, "Without the checksum a Full Rescan knows every file.");
            ReceiptCommit(fixture, "E");
            AssertReceipts(fixture, "The Commit without the checksum", "A", "B", "C", "D", "E");

            // The stop itself, and the same Commit sent again.
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: stop", "F");
            PortableStorage.FailAfterStageForTests = "receipt-list-before-checksum";
            answer = fixture.Send("POST", "workspace-publish", fixture.Records());
            Assert(
                !answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && PortableStorage.FailAfterStageForTests == null,
                "The Commit stops between the list and its checksum: " + answer
            );
            AssertAnswered(fixture.Send("POST", "workspace-publish", fixture.Records()), "The Commit sent again");
            AssertReceipts(fixture, "The Commit sent again", "A", "B", "C", "D", "E", "F");
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
            fixture.Context.StopE2E();
        }
    }

    // Runs work with a file that nobody can open: until the first wait between two tries, or to the end.
    private static void WhileHeld(string path, bool once, Action work)
    {
        Func<int, int> delay = PortableStorage.NetworkRetryDelayForTests;
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        PortableStorage.NetworkRetryDelayForTests = milliseconds =>
        {
            if (once)
                held.Dispose();
            return 0;
        };
        try
        {
            work();
        }
        finally
        {
            held.Dispose();
            PortableStorage.NetworkRetryDelayForTests = delay;
        }
    }

    private static void RunReceiptListHeldOnce(string parent)
    {
        UploadFixture fixture = NewReceiptFixture(parent, "rl-once", "A", "B");
        try
        {
            var tags = new List<string> { "A", "B" };
            foreach (string end in new[] { ".sha256", "" })
            {
                string[] unknown = null;
                WhileHeld(ReceiptList(fixture) + end, true, () => unknown = ReceiptUnknown(fixture));
                Assert(unknown.Length == 0, "One failed open changes nothing in a Full Rescan (" + end + ").");
                string tag = "C" + tags.Count,
                    answer = null;
                WhileHeld(ReceiptList(fixture) + end, true, () => answer = ReceiptCommit(fixture, tag));
                tags.Add(tag);
                AssertReceipts(fixture, "One failed open (" + end + ")", tags.ToArray());
                Assert(!answer.Contains(ReceiptWarning), "One failed open needs no repair: " + answer);
            }
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    private static void RunReceiptListHeld(string parent)
    {
        UploadFixture fixture = NewReceiptFixture(parent, "rl-held", "A", "B");
        try
        {
            string folder = ReceiptFile(fixture, "Organization Shards"),
                section = Directory.GetFiles(folder).Single();
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: held", "C");
            foreach (string path in new[] { ReceiptList(fixture) + ".sha256", ReceiptList(fixture), section })
            {
                byte[][] before = new[] { ReceiptList(fixture), ReceiptList(fixture) + ".sha256", section }
                    .Select(File.ReadAllBytes)
                    .ToArray();
                string answer = null,
                    refused = null;
                WhileHeld(
                    path,
                    false,
                    () =>
                    {
                        answer = fixture.Send("POST", "workspace-publish", fixture.Records());
                        try
                        {
                            ReceiptUnknown(fixture);
                        }
                        catch (IOException error)
                        {
                            refused = error.Message;
                        }
                    }
                );
                const string sentence = "cannot be checked right now, so it was left as it is. Try again.";
                Assert(
                    !answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                        && answer.Contains(sentence)
                        && refused != null
                        && refused.Contains(sentence),
                    "A list that stays closed stops the Commit and the Full Rescan: " + answer + " | " + refused
                );
                Assert(
                    new[] { ReceiptList(fixture), ReceiptList(fixture) + ".sha256", section }
                        .Select(File.ReadAllBytes)
                        .Select((bytes, index) => bytes.SequenceEqual(before[index]))
                        .All(same => same),
                    "Nothing of the list was written."
                );
            }
            AssertAnswered(fixture.Send("POST", "workspace-publish", fixture.Records()), "The Commit afterwards");
            AssertReceipts(fixture, "The Commit afterwards", "A", "B", "C");
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    // A section that can be read but was changed, with the list right and with a list whose checksum is an old one.
    private static void RunReceiptSectionDamaged(string parent)
    {
        foreach (bool oldChecksum in new[] { false, true })
        {
            UploadFixture fixture = NewReceiptFixture(parent, "rl-section-" + oldChecksum, "A", "B", "Dropped");
            try
            {
                // No record names this Document any more: only the section knows it.
                Dictionary<string, object> user = fixture.User("user-1");
                user["artifacts"] = ((object[])user["artifacts"])
                    .Where(item => (string)((Dictionary<string, object>)item)["filename"] != UploadName("Dropped"))
                    .ToArray();
                string section = Directory.GetFiles(ReceiptFile(fixture, "Organization Shards")).Single(),
                    hash = (string)Receipts(fixture)[UploadFolder + UploadName("A")]["sha256"];
                File.WriteAllText(section, File.ReadAllText(section).Replace(hash, new string('0', 64)));
                if (oldChecksum)
                    File.WriteAllText(
                        ReceiptList(fixture) + ".sha256",
                        new string('0', 64) + "  published-evidence.json"
                    );
                string[] unknown = ReceiptUnknown(fixture);
                Assert(
                    unknown.SequenceEqual(new[] { UploadFolder + UploadName("A") }),
                    "A Full Rescan asks only about the file whose entry is wrong: " + String.Join("; ", unknown)
                );
                string answer = ReceiptCommit(fixture, "C");
                AssertReceipts(fixture, "The repair of a changed section", "A", "B", "C", "Dropped");
                Dictionary<string, Dictionary<string, object>> receipts = Receipts(fixture);
                Assert(
                    answer.Contains(ReceiptWarning + "GOV. It was made again from 4 checked file(s). The repair")
                        && receipts[UploadFolder + UploadName("A")].ContainsKey("recovered")
                        && !receipts[UploadFolder + UploadName("Dropped")].ContainsKey("recovered"),
                    "The warning names the organization, and only the wrong entry is a new one: " + answer
                );
            }
            finally
            {
                fixture.Context.StopE2E();
            }
        }
    }

    private static void RunReceiptListTorn(string parent)
    {
        foreach (string damage in new[] { "torn", "gone", "both" })
        {
            UploadFixture fixture = NewReceiptFixture(parent, "rl-" + damage, "A", "B");
            try
            {
                // Another organization with a section, whose files no record names: one is as it was, one was changed.
                string folder = Path.Combine(fixture.Shared, "Organizations", "LM", "LM Synthetic");
                Directory.CreateDirectory(folder);
                var items = new List<object>();
                foreach (string name in new[] { "Same.pdf", "Changed.pdf" })
                {
                    string file = Path.Combine(folder, name);
                    File.WriteAllBytes(file, TaggedPdf(name));
                    items.Add(
                        new Dictionary<string, object>
                        {
                            { "operationKey", name },
                            { "path", "Organizations/LM/LM Synthetic/" + name },
                            { "size", new FileInfo(file).Length },
                            {
                                "lastModifiedUnixMs",
                                new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeMilliseconds()
                            },
                            { "sha256", Sha256(name == "Same.pdf" ? File.ReadAllBytes(file) : new byte[1]) },
                        }
                    );
                }
                string section = Directory.GetFiles(ReceiptFile(fixture, "Organization Shards")).Single(),
                    list = ReceiptList(fixture);
                File.WriteAllText(
                    ReceiptFile(
                        fixture,
                        "Organization Shards\\published-"
                            + Sha256(Encoding.UTF8.GetBytes("LM")).Substring(0, 20)
                            + ".json"
                    ),
                    Json.Serialize(
                        new Dictionary<string, object>
                        {
                            { "version", 1 },
                            { "organization", "LM" },
                            { "items", items },
                        }
                    )
                );
                if (damage == "gone")
                    File.Delete(list);
                else
                    File.WriteAllText(list, File.ReadAllText(list).Substring(0, 60));
                if (damage == "both")
                    File.WriteAllText(section, "{\"version\":1,\"organ");
                string[] unknown = ReceiptUnknown(fixture);
                Assert(
                    unknown.Contains("Organizations/LM/LM Synthetic/Changed.pdf")
                        && unknown.Length == (damage == "both" ? 3 : 1),
                    damage + ": a Full Rescan asks only about files no entry proves: " + String.Join("; ", unknown)
                );
                string answer = ReceiptCommit(fixture, "C");
                Dictionary<string, Dictionary<string, object>> receipts = Receipts(fixture);
                Assert(
                    receipts.Count == 4
                        && new[] { "A", "B", "C" }.All(tag => receipts.ContainsKey(UploadFolder + UploadName(tag)))
                        && receipts.ContainsKey("Organizations/LM/LM Synthetic/Same.pdf"),
                    damage
                        + ": every entry that its file proves is in the list again: "
                        + String.Join("; ", receipts.Keys)
                );
                Assert(
                    answer.Contains(ReceiptWarning + "GOV, LM. It was made again from 4 checked file(s).")
                        && answer.Contains(ReceiptLeftOut),
                    damage + ": the warning names the organizations: " + answer
                );
                Assert(
                    ReceiptUnknown(fixture).SequenceEqual(new[] { "Organizations/LM/LM Synthetic/Changed.pdf" }),
                    damage + ": a Full Rescan then asks only about the changed file."
                );
            }
            finally
            {
                fixture.Context.StopE2E();
            }
        }
    }

    // While the list is made again a Document that cannot be read stops the Commit; only one that is gone is left out.
    private static void RunReceiptFileHeld(string parent)
    {
        UploadFixture fixture = NewReceiptFixture(parent, "rl-file", "A", "B");
        try
        {
            string section = Directory.GetFiles(ReceiptFile(fixture, "Organization Shards")).Single();
            Func<string, string> stored = tag =>
                Path.Combine(fixture.Shared, UploadFolder.Replace('/', '\\'), UploadName(tag));
            File.WriteAllText(section, "damaged");
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: file held", "C");
            string answer = null;
            WhileHeld(stored("A"), false, () => answer = fixture.Send("POST", "workspace-publish", fixture.Records()));
            Assert(
                !answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && answer.Contains("File \"" + UploadName("A") + "\": The file's entry in the list")
                    && answer.Contains("cannot be checked right now")
                    && File.ReadAllText(section) == "damaged",
                "A Document that cannot be read is not left out: " + answer
            );
            File.Move(stored("B"), Path.Combine(fixture.Root, "aside.zip"));
            answer = fixture.Send("POST", "workspace-publish", fixture.Records());
            AssertAnswered(answer, "The Commit afterwards");
            AssertReceipts(fixture, "The Commit afterwards", "A", "C");
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    private static string ReceiptSection(UploadFixture fixture)
    {
        return Directory.GetFiles(ReceiptFile(fixture, "Organization Shards")).Single();
    }

    // A Document that was replaced outside R.A.P.T.O.R. gets no entry when the list is made again, so a Full Rescan
    // still asks about it.
    private static void RunReceiptReplaced(string parent)
    {
        foreach (string damage in new[] { "stopped", "torn", "pdf-hash", "no-hash" })
        {
            UploadFixture fixture = NewReceiptFixture(parent, "rl-new-" + damage, "A", "B");
            try
            {
                string list = ReceiptList(fixture),
                    asked = UploadFolder + UploadName("A");
                byte[][] earlier = { File.ReadAllBytes(list), File.ReadAllBytes(list + ".sha256") };
                File.WriteAllBytes(
                    Path.Combine(fixture.Shared, asked.Replace('/', '\\')),
                    EvidenceZip(UploadName("A").Replace(".zip", ""), TaggedPdf("replaced outside"))
                );
                Assert(ReceiptUnknown(fixture).SequenceEqual(new[] { asked }), "A Full Rescan asks about A.");
                var tags = new List<string> { "B" };
                if (damage == "stopped")
                {
                    // The section is newer than the list, as after a stop between the two.
                    ReceiptCommit(fixture, "C");
                    tags.Add("C");
                    File.WriteAllBytes(list, earlier[0]);
                    File.WriteAllBytes(list + ".sha256", earlier[1]);
                }
                else if (damage == "torn")
                    File.WriteAllText(list, File.ReadAllText(list).Substring(0, 60));
                else
                {
                    foreach (Dictionary<string, object> artifact in (object[])fixture.User("user-1")["artifacts"])
                        if (damage == "no-hash")
                            artifact.Remove("sha256");
                        else if ((string)artifact["filename"] == UploadName("B"))
                            artifact["sha256"] = Sha256(fixture.Pdfs[UploadName("B")]);
                    // Only the entry of A is left, so nothing but the record speaks for B.
                    Dictionary<string, object> section = Decode(File.ReadAllText(ReceiptSection(fixture)));
                    section["items"] = ((object[])section["items"])
                        .Where(item => (string)((Dictionary<string, object>)item)["path"] == asked)
                        .ToArray();
                    File.WriteAllText(ReceiptSection(fixture), Json.Serialize(section));
                }
                string answer = ReceiptCommit(fixture, "D");
                tags.Add("D");
                Dictionary<string, Dictionary<string, object>> receipts = Receipts(fixture);
                Assert(
                    receipts
                        .Keys.OrderBy(path => path)
                        .SequenceEqual(tags.Select(tag => UploadFolder + UploadName(tag)).OrderBy(path => path)),
                    damage + ": the replaced Document gets no entry: " + String.Join("; ", receipts.Keys)
                );
                Assert(
                    ReceiptUnknown(fixture).SequenceEqual(new[] { asked }),
                    damage + ": a Full Rescan still asks about the replaced Document only."
                );
                Assert(
                    answer.Contains("made again from " + tags.Count + " checked file(s).")
                        && answer.Contains(ReceiptLeftOut),
                    damage + ": the warning says so: " + answer
                );
            }
            finally
            {
                fixture.Context.StopE2E();
            }
        }
    }

    // A path that this computer refuses to open says nothing about the file: its entry stays, and the Commit goes on.
    private static void RunReceiptPathRefused(string parent)
    {
        UploadFixture fixture = NewReceiptFixture(parent, "rl-link", "A", "B");
        Func<string, uint?> tags = PortableStorage.ReparseTagOverrideForTests;
        try
        {
            string entry = Json.Serialize(Receipts(fixture)[UploadFolder + UploadName("A")]),
                answer;
            File.AppendAllText(ReceiptSection(fixture), " ");
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: link", "C");
            // Only while the list is made again: other steps of a Commit refuse such a path themselves.
            PortableStorage.StageReachedForTests = stage =>
            {
                if (stage == "publication-evidence-copy")
                    PortableStorage.ReparseTagOverrideForTests = path =>
                        path.EndsWith(UploadName("A"), StringComparison.OrdinalIgnoreCase) ? 0xA0000003 : (uint?)null;
                else if (stage == "receipt-list-before-checksum")
                    PortableStorage.ReparseTagOverrideForTests = tags;
            };
            answer = fixture.Send("POST", "workspace-publish", fixture.Records());
            PortableStorage.StageReachedForTests = null;
            PortableStorage.ReparseTagOverrideForTests = tags;
            AssertAnswered(answer, "The Commit with a path that is refused");
            AssertReceipts(fixture, "A path that is refused", "A", "B", "C");
            Assert(
                Json.Serialize(Receipts(fixture)[UploadFolder + UploadName("A")]) == entry
                    && answer.Contains("from 2 checked file(s).")
                    && answer.Contains(ReceiptKept)
                    && !answer.Contains(ReceiptLeftOut),
                "The entry is as it was, and the warning says so: " + answer
            );
        }
        finally
        {
            PortableStorage.ReparseTagOverrideForTests = tags;
            PortableStorage.StageReachedForTests = null;
            fixture.Context.StopE2E();
        }
    }

    // The same system folder reached by a longer path, where the path of one Document is too long for Windows.
    private static void RunReceiptPathTooLong(string parent)
    {
        string longTag = "A" + new string('a', 40),
            relative = UploadFolder + UploadName(longTag);
        UploadFixture fixture = NewReceiptFixture(parent, "rl-long", longTag, "B");
        try
        {
            string entry = Json.Serialize(Receipts(fixture)[relative]);
            foreach (bool known in new[] { true, false })
            {
                string deep = Path.Combine(parent, "rl-deep-" + known);
                deep = Path.Combine(deep, new string('d', 139 - deep.Length));
                Assert(deep.Length + 1 + relative.Length > 259, "The path is too long there.");
                foreach (
                    string file in new[]
                    {
                        ReceiptList(fixture),
                        ReceiptList(fixture) + ".sha256",
                        ReceiptSection(fixture),
                        Path.Combine(fixture.Shared, UploadFolder.Replace('/', '\\'), UploadName("B")),
                    }
                )
                {
                    string copy = Path.Combine(deep, file.Substring(fixture.Shared.Length + 1));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy));
                    File.Copy(file, copy);
                }
                string receipts = Path.Combine(deep, "System", "Publication Receipts"),
                    section = Directory.GetFiles(Path.Combine(receipts, "Organization Shards")).Single(),
                    other = Path.Combine(deep, UploadFolder.Replace('/', '\\'), UploadName("B"));
                if (known)
                    File.AppendAllText(section, " ");
                else
                    File.WriteAllText(section, "damaged");
                const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                Type evidence = typeof(PortableStorage).GetNestedType("PublicationEvidence", BindingFlags.NonPublic);
                object item = Activator.CreateInstance(evidence, true);
                var values = new Dictionary<string, object>
                {
                    { "Relative", UploadFolder + UploadName("B") },
                    { "Destination", other },
                    { "Sha256", Sha256(File.ReadAllBytes(other)) },
                    { "SourceSha256", Sha256(File.ReadAllBytes(other)) },
                    { "PdfSha256", "" },
                };
                foreach (KeyValuePair<string, object> value in values)
                    evidence.GetField(value.Key, any).SetValue(item, value.Value);
                var staged = (System.Collections.IList)
                    Activator.CreateInstance(typeof(List<>).MakeGenericType(evidence));
                staged.Add(item);
                var warnings =
                    (List<string>)
                        typeof(PortableStorage)
                            .GetMethod("RecordPublishedEvidence", any)
                            .Invoke(
                                fixture.Storage,
                                new object[] { deep, staged, fixture.Database, (Action)(() => { }) }
                            );
                string warning = String.Join("|", warnings);
                string[] kept = ((object[])Decode(File.ReadAllText(section))["items"])
                    .Cast<Dictionary<string, object>>()
                    .Where(value => (string)value["path"] == relative)
                    .Select(value => Json.Serialize(value))
                    .ToArray();
                Assert(
                    kept.SequenceEqual(known ? new[] { entry } : new string[0])
                        && warnings.All(text => text.Length <= 300)
                        && warning.Contains("from 1 checked file(s).")
                        && warning.Contains(known ? ReceiptKept : ReceiptLeftOut)
                        && !warning.Contains(known ? ReceiptLeftOut : ReceiptKept),
                    "The entry of a path that is too long here stays when it is known: " + warning
                );
            }
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    // A record names a file below something that is a file itself: nothing can be there, so no Commit waits for it.
    private static void RunReceiptFolderIsFile(string parent)
    {
        UploadFixture fixture = NewReceiptFixture(parent, "rl-below", "A", "B");
        try
        {
            Dictionary<string, object> user = fixture.User("user-1");
            user["artifacts"] = ((object[])user["artifacts"])
                .Concat(
                    new[] { "/x.pdf", "/y/x.pdf" }.Select(end =>
                        (object)
                            new Dictionary<string, object>
                            {
                                { "kind", "DoD Cyber Cert" },
                                { "filename", "x.pdf" },
                                { "path", UploadFolder + UploadName("A") + end },
                                { "sha256", new string('1', 64) },
                            }
                    )
                )
                .ToArray();
            File.WriteAllText(ReceiptSection(fixture), "damaged");
            string answer = ReceiptCommit(fixture, "C");
            AssertReceipts(fixture, "A folder that is a file", "A", "B", "C");
            Assert(
                answer.Contains("from 3 checked file(s).") && !answer.Contains(ReceiptLeftOut),
                "Nothing is there to leave out: " + answer
            );
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    // A list in the old format, which holds the entries itself: converted when its checksum is right, checked when not.
    private static void RunReceiptListOldFormat(string parent)
    {
        foreach (bool proven in new[] { true, false })
        {
            UploadFixture fixture = NewReceiptFixture(parent, "rl-old-" + proven, "A", "B");
            try
            {
                byte[] list = Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object>
                        {
                            { "version", 1 },
                            { "items", Receipts(fixture).Values.ToArray() },
                        }
                    )
                );
                Directory.Delete(ReceiptFile(fixture, "Organization Shards"), true);
                File.WriteAllBytes(ReceiptList(fixture), list);
                File.WriteAllText(
                    ReceiptList(fixture) + ".sha256",
                    (proven ? Sha256(list) : new string('0', 64)) + "  published-evidence.json"
                );
                Assert(ReceiptUnknown(fixture).Length == 0, "A Full Rescan reads the old format.");
                string answer = ReceiptCommit(fixture, "C");
                AssertReceipts(fixture, "The old format", "A", "B", "C");
                Assert(answer.Contains(ReceiptWarning) != proven, "Only an unproven list is made again: " + answer);
            }
            finally
            {
                fixture.Context.StopE2E();
            }
        }
    }

    private static int RecordsJournals(string shared)
    {
        return Directory.GetFiles(Path.Combine(shared, "System", "Storage Transactions"), "transaction-*").Length;
    }

    // Runs a save or a restore that is stopped at stage, after change was made there, and expects a file error.
    private static void StopRecordsWrite(string stage, bool fail, Action change, Action write)
    {
        bool stopped = false;
        PortableStorage.StageReachedForTests = reached =>
        {
            if (reached != stage)
                return;
            PortableStorage.StageReachedForTests = null;
            change();
            if (fail)
                PortableStorage.FailAfterStageForTests = stage;
        };
        try
        {
            write();
        }
        catch (IOException)
        {
            stopped = true;
        }
        finally
        {
            PortableStorage.StageReachedForTests = null;
            PortableStorage.FailAfterStageForTests = null;
        }
        Assert(stopped, "The write of the records is stopped at " + stage + ".");
    }

    // The new records file is in place and cannot be read, or is torn, when the save or the restore fails.
    private static void RunRecordsJournalKept(string parent)
    {
        const string stage = "manifest-write-before-checksum",
            third = "ordered3@example.mil";
        foreach (bool restore in new[] { false, true })
        foreach (bool torn in new[] { false, true })
        {
            string id = "rj-" + (restore ? "restore-" : "save-") + (torn ? "torn" : "held"),
                shared;
            using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, id, "other", "mappings.json")))
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                // Another computer that used the system before the stop.
                other.Map(id, shared);
                string catalog = GateCatalog(shared),
                    oldest = RepairBackups(storage, id).Last();
                FileStream held = null;
                try
                {
                    StopRecordsWrite(
                        stage,
                        true,
                        () =>
                        {
                            if (torn)
                                File.WriteAllText(catalog, File.ReadAllText(catalog).Substring(0, 80));
                            else
                                held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.None);
                        },
                        () =>
                        {
                            if (restore)
                                storage.Restore(id, "system-1", oldest);
                            else
                                storage.SaveManifest(id, MultiOrganizationDatabase(third));
                        }
                    );
                }
                finally
                {
                    if (held != null)
                        held.Dispose();
                }
                Assert(RecordsJournals(shared) == 1, id + ": the recovery record is kept.");
                if (torn)
                {
                    Assert(
                        RepairError(() => storage.SaveManifest(id, MultiOrganizationDatabase(third))) != null,
                        id + ": a torn records file is not written over."
                    );
                    storage.Restore(id, "system-1", oldest);
                }
                else
                {
                    // Full Access as the page opens it on that computer. Without it nothing is written.
                    string checksum = File.ReadAllText(catalog + ".sha256");
                    Assert(
                        RepairError(() => other.VerifyLatest(id, "system-1", "quick")) != null
                            && RecordsJournals(shared) == 1
                            && File.ReadAllText(catalog + ".sha256") == checksum,
                        id + ": a check without Full Access changes nothing."
                    );
                    Assert(other.AcquireLease(id, "session-other-0001"), id + ": the other computer gets Full Access.");
                    Assert(
                        other.VerifyLatest(id, "system-1", "quick").Contains(restore ? RepairFirst : third)
                            && RecordsJournals(shared) == 0,
                        id + ": the next opener finishes the write."
                    );
                    other.ReleaseLease(id, "session-other-0001");
                }
                Assert(
                    storage.VerifyLatest(id, "system-1").Contains(restore || torn ? RepairFirst : third)
                        && RecordsJournals(shared) == 0,
                    id + ": the records are whole again, and the recovery record is gone."
                );
                storage.SaveManifest(id, MultiOrganizationDatabase("later@example.mil"));
                Assert(storage.VerifyLatest(id, "system-1").Contains("later@example.mil"), id + ": later saves work.");
            }
        }
    }

    // Nothing was written: the recovery record goes, or it would stop every later save.
    private static void RunRecordsJournalUnneeded(string parent)
    {
        string shared;
        using (PortableStorage storage = RepairStorage(parent, "rj-unwritten", out shared))
        {
            string catalog = GateCatalog(shared),
                before = RepairFiles(shared);
            FileStream held = null;
            try
            {
                StopRecordsWrite(
                    "restore-before-write",
                    false,
                    () => held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read),
                    () => storage.Restore("rj-unwritten", "system-1", RepairBackups(storage, "rj-unwritten").Last())
                );
            }
            finally
            {
                held.Dispose();
            }
            Assert(
                RecordsJournals(shared) == 0
                    && File.ReadAllText(catalog + ".sha256").StartsWith(Sha256(File.ReadAllBytes(catalog)))
                    && storage.VerifyLatest("rj-unwritten", "system-1").Contains(RepairSecond),
                "The records of before are in place and nothing is left to recover. " + before
            );
        }
        shared = Path.Combine(parent, "rj-first-share");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\rj", Path.Combine(parent, "rj-first", "mappings.json")))
        {
            storage.Map("rj-first", shared);
            StopRecordsWrite(
                "manifest-write-before-checksum",
                true,
                () => File.Delete(GateCatalog(shared)),
                () => storage.SaveManifest("rj-first", MultiOrganizationDatabase())
            );
            Assert(RecordsJournals(shared) == 0, "A first save that left no records file leaves no recovery record.");
            storage.SaveManifest("rj-first", MultiOrganizationDatabase());
            Assert(
                storage.VerifyLatest("rj-first", "system-1").Contains(RepairFirst),
                "The first save works when it is sent again."
            );
        }
    }

    // A recovery record that is kept although its write changed nothing, or whose records file is torn, is followed by a
    // restore that stops as well. The restored records are whole, so later saves work.
    private static void RunRecordsJournalsTwo(string parent)
    {
        foreach (string first in new[] { "held", "torn", "torn-last" })
        {
            bool torn = first != "held";
            string id = "rj-two-" + first,
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                string catalog = GateCatalog(shared),
                    oldest = RepairBackups(storage, id).Last();
                FileStream held = null;
                try
                {
                    StopRecordsWrite(
                        torn ? "manifest-write-before-checksum" : "restore-before-write",
                        torn,
                        () =>
                        {
                            if (torn)
                                File.WriteAllText(catalog, File.ReadAllText(catalog).Substring(0, 80));
                            else
                                held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.None);
                        },
                        () => storage.Restore(id, "system-1", oldest)
                    );
                }
                finally
                {
                    if (held != null)
                        held.Dispose();
                }
                Assert(RecordsJournals(shared) == 1, id + ": the first recovery record is kept.");
                // The recovery records are read by name.
                string journal = Directory
                    .GetFiles(Path.Combine(shared, "System", "Storage Transactions"), "transaction-*")
                    .Single();
                File.Move(
                    journal,
                    Path.Combine(
                        Path.GetDirectoryName(journal),
                        first == "torn" ? "transaction-0.json" : "transaction-z.json"
                    )
                );
                StopRecordsWrite(
                    "manifest-write-before-checksum",
                    true,
                    () => { },
                    () => storage.Restore(id, "system-1", oldest)
                );
                Assert(
                    RecordsJournals(shared) == (torn ? 2 : 1),
                    id + ": the second restore leaves " + RecordsJournals(shared) + " recovery records."
                );
                storage.SaveManifest(id, MultiOrganizationDatabase("later@example.mil"));
                Assert(
                    storage.VerifyLatest(id, "system-1").Contains("later@example.mil") && RecordsJournals(shared) == 0,
                    id + ": later saves work."
                );
            }
        }
    }

    // The records file is locked just before its hash is taken for the recovery record: the write does not begin.
    private static void RunRecordsHashUnread(string parent)
    {
        foreach (bool restore in new[] { false, true })
        {
            string id = "rj-hash-" + (restore ? "restore" : "save"),
                shared,
                refused = null;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                string catalog = GateCatalog(shared),
                    oldest = RepairBackups(storage, id).Last(),
                    before = Sha256(File.ReadAllBytes(catalog));
                FileStream held = null;
                try
                {
                    StopRecordsWrite(
                        "records-before-hash",
                        false,
                        () => held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.None),
                        () =>
                        {
                            try
                            {
                                if (restore)
                                    storage.Restore(id, "system-1", oldest);
                                else
                                    storage.SaveManifest(id, MultiOrganizationDatabase("held@example.mil"));
                            }
                            catch (IOException error)
                            {
                                refused = error.Message;
                                throw;
                            }
                        }
                    );
                }
                finally
                {
                    if (held != null)
                        held.Dispose();
                }
                Assert(
                    refused.Contains("cannot be read right now, so the records were not changed. Try again.")
                        && RecordsJournals(shared) == 0
                        && Sha256(File.ReadAllBytes(catalog)) == before,
                    id + ": no write begins over a records file whose hash cannot be read: " + refused
                );
                storage.SaveManifest(id, MultiOrganizationDatabase("later@example.mil"));
                Assert(storage.VerifyLatest(id, "system-1").Contains("later@example.mil"), id + ": later saves work.");
            }
        }
    }
}
