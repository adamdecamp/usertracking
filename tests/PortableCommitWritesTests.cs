using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

// What a Commit no longer writes to the system folder and no longer reads there twice. All names are synthetic.
internal static partial class PortableStorageTests
{
    private static void RunCommitWrites(string parent)
    {
        RunCommitWritesCounted(parent);
        RunCommitWritesPendingFlag(parent);
        RunCommitWritesReplacedRecords(parent);
    }

    // The small files of a Commit without and with a Document, and how often it reads what it replaces. With the files
    // written one after another they come in one order; side by side, the same files are there before the records file.
    private static void RunCommitWritesCounted(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "commit-writes");
        try
        {
            string flag = Path.Combine(fixture.Shared, "System", "Storage Transactions", "pending.flag"),
                catalog = Path.Combine(fixture.Shared, "System", "information-system-user-tracker.json");
            SendUserWithDocuments(fixture, "user-1", "MODIFY USER: first", "One");
            AssertAnswered(fixture.Send("POST", "workspace-publish", fixture.Records()), "The first Commit");
            foreach (bool off in new[] { true, false })
            foreach (bool document in new[] { false, true })
            {
                PortableStorage.CommitSideBySideDisabledForTests = off;
                string what =
                    (document ? "A Commit with a Document" : "A Commit of records only")
                    + (off ? "" : ", side by side,");
                fixture.User("user-1")["first"] = (document ? "Second" : "First") + (off ? "" : " beside");
                SendUserWithDocuments(
                    fixture,
                    "user-1",
                    "MODIFY USER: next",
                    document ? new[] { off ? "Two" : "Four" } : new string[0]
                );
                byte[] records = fixture.Records();
                var before = new HashSet<string>(
                    Directory.GetFiles(fixture.Shared, "*", SearchOption.AllDirectories),
                    StringComparer.OrdinalIgnoreCase
                );
                // As a release before this one leaves it after a stop.
                File.WriteAllText(flag, "1");
                string answer = null;
                var texts = new List<string>();
                ShareTouchProbe.TextReadForTests = path =>
                {
                    lock (texts)
                        texts.Add(path);
                };
                string[] touches;
                try
                {
                    touches = UploadTouches(fixture, () => answer = fixture.Send("POST", "workspace-publish", records));
                }
                finally
                {
                    ShareTouchProbe.TextReadForTests = null;
                }
                string[] writes = touches
                    .Where(item => item.StartsWith("write ", StringComparison.Ordinal))
                    .Select(item => item.Substring(6))
                    .ToArray();
                AssertAnswered(answer, what);
                string written = String.Join(
                    "\n",
                    writes.Select(item => Regex.Replace(Path.GetFileName(item), "[0-9a-f]{20,}|\\d{4}-[0-9TZ-]+", "#"))
                );
                Func<string, string> ordered = list =>
                {
                    string[] names = list.Split('\n');
                    int catalogAt = Array.IndexOf(names, "information-system-user-tracker.json");
                    return off
                        ? list
                        : String.Join("\n", names.Take(catalogAt).OrderBy(item => item).Concat(names.Skip(catalogAt)));
                };
                Assert(
                    ordered(written)
                        == ordered(
                            (
                                document
                                    ? "published-#.json\npublished-evidence.json\npublished-evidence.json.sha256\n"
                                    : ""
                            )
                                + "org-#-#.json\ntransaction-#.json\ninformation-system-user-tracker.json\n"
                                + "information-system-user-tracker.json.sha256\ncatalog-#.json\ncatalog-heads.json\n"
                                + "catalog-heads.json.sha256\nuser-tracker-#.json.gz\nuser-tracker-#.json.gz.sha256\n"
                                + "user-tracker-#.csv"
                        ),
                    what + " writes only what is needed:\n" + written
                );
                Assert(!File.Exists(flag), what + " removes the flag that an earlier release left.");
                Func<string, int> hashed = path =>
                    touches.Count(item => String.Equals(item, "hash " + path, StringComparison.OrdinalIgnoreCase));
                int switched = Array.FindIndex(
                        touches,
                        item => String.Equals(item, "write " + catalog, StringComparison.OrdinalIgnoreCase)
                    ),
                    // The start of the save: it comes before the new section, whichever thread is first after it.
                    save = Array.FindLastIndex(
                        touches,
                        switched,
                        item =>
                            item.StartsWith(
                                "recover-transactions " + fixture.Shared,
                                StringComparison.OrdinalIgnoreCase
                            )
                    );
                Assert(
                    hashed(writes.Single(item => item.Contains("org-"))) == 0
                        && hashed(catalog) == 0
                        && save >= 0
                        && Array.FindIndex(touches, item => item.Contains("org-")) > save
                        && touches
                            .Skip(save)
                            .Take(switched - save)
                            .Count(item => String.Equals(item, "read " + catalog, StringComparison.OrdinalIgnoreCase))
                            == 1,
                    what
                        + " reads the records it replaces once, and the new section once:\n"
                        + String.Join("\n", touches)
                );
                // The checksum: by the check before the first write, at the start of the save and for the local copy at the
                // end. The heads: only before older copies of the records are deleted.
                Func<string, int> textRead = path =>
                    texts.Count(item => String.Equals(item, path, StringComparison.OrdinalIgnoreCase));
                int checksums = textRead(catalog + ".sha256"),
                    heads = textRead(writes.Single(item => item.EndsWith("catalog-heads.json")));
                Assert(
                    checksums == 3 && heads == 1,
                    what
                        + " reads the checksum of the records "
                        + checksums
                        + " times and the list of catalog copies "
                        + heads
                        + ":\n"
                        + String.Join("\n", texts)
                );
                Assert(
                    writes.All(path =>
                        touches.Any(item => String.Equals(item, "read " + path, StringComparison.OrdinalIgnoreCase))
                    ),
                    what + " reads every file back that it wrote."
                );
                Match times = CommitTimesText.Match((string)((object[])Decode(ResponseBody(answer))["commitTimes"])[0]);
                int fresh = writes.Count(item => !before.Contains(item));
                Assert(
                    times.Success
                        && Int32.Parse(times.Groups["new"].Value) == fresh
                        && Int32.Parse(times.Groups["replaced"].Value) == writes.Length - fresh
                        && fresh >= 5
                        && fresh < writes.Length,
                    what + " tells new files from replaced ones, " + fresh + " new. " + times.Value
                );
            }
        }
        finally
        {
            PortableStorage.CommitSideBySideDisabledForTests = false;
            fixture.Context.StopE2E();
        }
    }

    // A stopped save leaves its journal in the system folder and no flag. The local copy keeps its flag with the journal.
    private static void RunCommitWritesPendingFlag(string parent)
    {
        const string id = "cw-flag";
        string shared;
        using (PortableStorage storage = RepairStorage(parent, id, out shared))
        {
            string flag = Path.Combine(shared, "System", "Storage Transactions", "pending.flag"),
                before = File.ReadAllText(GateCatalog(shared));
            StopRecordsWrite(
                "records-journal",
                true,
                () => { },
                () => storage.SaveManifest(id, MultiOrganizationDatabase("stopped@example.mil"))
            );
            Assert(
                RecordsJournals(shared) == 1 && !File.Exists(flag) && File.ReadAllText(GateCatalog(shared)) == before,
                "A save that stops after its journal leaves the journal alone."
            );
            File.WriteAllText(flag, "1");
            storage.SaveManifest(id, MultiOrganizationDatabase("later@example.mil"));
            Assert(
                RecordsJournals(shared) == 0
                    && !File.Exists(flag)
                    && storage.VerifyLatest(id, "system-1").Contains("later@example.mil"),
                "The next save finishes the journal and removes the flag of an earlier release."
            );
            // Such a release can also stop between its flag and its journal.
            File.WriteAllText(flag, "1");
            storage.SaveManifest(id, MultiOrganizationDatabase("later@example.mil"));
            Assert(!File.Exists(flag), "A flag without a journal goes as well.");

            string local = storage.LocalWorkspacePath(id),
                localFlag = Path.Combine(local, "System", "Storage Transactions", "pending.flag"),
                source = Path.Combine(local, "synthetic-source.txt");
            Directory.CreateDirectory(local);
            File.WriteAllText(source, "synthetic");
            BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(PortableStorage)
                .GetMethod("BeginTransaction", hidden)
                .Invoke(storage, new object[] { local, "organize", source, source + ".moved", "", "" });
            Assert(File.Exists(localFlag), "A file operation in the local copy has its flag.");
            typeof(PortableStorage).GetMethod("RecoverTransactions", hidden).Invoke(storage, new object[] { local });
            Assert(!File.Exists(localFlag), "It goes with the journal.");
        }
    }

    // The records file changes between the read for the journal and the write, as after a sleep in which another computer
    // saved: the copy that is kept as the earlier records is of the file as it is then. Without a change it is the file
    // that was read. A file that does not fit its checksum is never kept, whether it was damaged before that read or after.
    private static void RunCommitWritesReplacedRecords(string parent)
    {
        foreach (string change in new[] { "none", "longer", "same size", "damaged", "damaged before" })
        {
            bool damaged = change.StartsWith("damaged", StringComparison.Ordinal);
            string id = "cw-" + change.Replace(" ", "-"),
                at = change == "damaged before" ? "records-before-hash" : "records-journal",
                shared;
            using (PortableStorage storage = RepairStorage(parent, id, out shared))
            {
                string catalog = GateCatalog(shared),
                    text = File.ReadAllText(catalog),
                    other = change == "none" ? text
                    : change == "same size"
                        ? Regex.Replace(text, "(\"updated\":\"\\d{3})\\d", match => match.Groups[1].Value + "1")
                    : text + "\n",
                    kept = Sha256(System.Text.Encoding.UTF8.GetBytes(damaged ? text : other));
                Assert(change == "none" || other != text, id + ": the records file is another one.");
                PortableStorage.StageReachedForTests = stage =>
                {
                    if (stage != at || change == "none")
                        return;
                    File.WriteAllText(catalog, other);
                    if (!damaged)
                        File.WriteAllText(catalog + ".sha256", kept + "  " + Path.GetFileName(catalog) + "\r\n");
                };
                try
                {
                    storage.SaveManifest(id, MultiOrganizationDatabase("new@example.mil"));
                }
                finally
                {
                    PortableStorage.StageReachedForTests = null;
                }
                var status = (Dictionary<string, object>)Json.DeserializeObject(storage.ReadCatalogRecoveryStatus(id));
                Assert(
                    (string)((Dictionary<string, object>)status["previous"])["sha256"] == kept,
                    id + ": the earlier records are the ones that were replaced. " + Json.Serialize(status)
                );
                Assert(storage.VerifyLatest(id, "system-1").Contains("new@example.mil"), id + ": the save is whole.");
            }
        }
    }
}
