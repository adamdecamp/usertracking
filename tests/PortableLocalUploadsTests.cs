using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

// A Document added to a user goes into the local copy without a look at the system folder, as a save of records does:
// the requests Add User and Update User make, sent to the real router. The system folder is watched, renamed away, or
// taken over by another computer in between. Commit then puts each Document in its place, or is refused and writes
// nothing. All names are synthetic.
internal static partial class PortableStorageTests
{
    private const string UploadSystem = "e2e-system";
    private const string UploadFolder = "Organizations/GOV/GOV DoD Cyber Cert/";

    private static void RunLocalUploads(string parent)
    {
        RunLocalUploadsWatched(parent);
        RunLocalUploadsWithoutShare(parent);
        RunLocalUploadsAfterTakeOver(parent);
    }

    // The launcher as the page uses it: a committed system, and the users of its records with their Documents.
    private sealed class UploadFixture
    {
        public string Root;
        public TrackerContext Context;
        public PortableStorage Storage;
        public string Shared;
        public Dictionary<string, object> Database;
        public readonly Dictionary<string, byte[]> Pdfs = new Dictionary<string, byte[]>();

        public string Send(string method, string action, byte[] body)
        {
            return RawLauncherRequest(
                Context,
                method,
                "/api/storage/" + UploadSystem + "/" + action,
                body,
                true,
                true,
                null,
                // The page names each request, so the launcher keeps its receipt.
                "e2e-session\r\nX-Tracker-Operation-Id: " + Guid.NewGuid().ToString("D")
            );
        }

        public byte[] Records()
        {
            string csv = PublicationCsvText(
                ((object[])Database["users"])
                    .Cast<Dictionary<string, object>>()
                    .SelectMany(user => (object[])user["artifacts"])
                    .Cast<Dictionary<string, object>>()
                    .Select(artifact => PublicationCsvRow("GOV", (string)artifact["filename"]))
            );
            return Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "database", Database }, { "csv", csv } })
            );
        }

        public Dictionary<string, object> User(string id)
        {
            return ((object[])Database["users"])
                .Cast<Dictionary<string, object>>()
                .SingleOrDefault(user => (string)user["id"] == id);
        }
    }

    private static UploadFixture NewUploadFixture(string parent, string name)
    {
        var fixture = new UploadFixture { Root = Path.Combine(parent, name) };
        Directory.CreateDirectory(fixture.Root);
        fixture.Shared = Path.Combine(fixture.Root, "mapped");
        fixture.Database = (Dictionary<string, object>)Json.DeserializeObject(Database("first@example.mil"));
        OpenUploadLauncher(fixture);
        AssertAnswered(fixture.Send("POST", "workspace-publish", fixture.Records()), "The first Commit");
        AssertAnswered(
            fixture.Send("POST", "audit", Encoding.UTF8.GetBytes("FULL ACCESS SESSION START: synthetic session")),
            "The session line"
        );
        return fixture;
    }

    private static void OpenUploadLauncher(UploadFixture fixture)
    {
        fixture.Context = new TrackerContext(fixture.Root);
        fixture.Storage = (PortableStorage)
            typeof(TrackerContext)
                .GetField("storage", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(fixture.Context);
    }

    private static void AssertAnswered(string answer, string name)
    {
        Assert(answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), name + " is answered: " + answer);
    }

    private static string UploadName(string tag)
    {
        return "Sample_" + tag + "_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip";
    }

    // What Add User (a user id the records do not have) and Update User send: the lease renewal, each Document (the
    // first as its PDF, the others as the ZIP the operator chose), the records, the audit line that waits, the removal
    // of the last Sync review and the change indicator's question. Every one must be answered.
    private static void SendUserWithDocuments(UploadFixture fixture, string userId, string line, params string[] tags)
    {
        AssertAnswered(fixture.Send("POST", "lease-renew?session=e2e-session", null), line + ": the lease renewal");
        var artifacts = new List<object>();
        foreach (string tag in tags)
        {
            string name = UploadName(tag),
                query = "?organization=GOV&kind=" + Uri.EscapeDataString("DoD Cyber Cert") + "&filename=" + name;
            byte[] pdf = TaggedPdf("local upload " + fixture.Root + tag),
                zip = EvidenceZip(name.Substring(0, name.Length - 4), pdf);
            bool raw = artifacts.Count == 0;
            string answer = fixture.Send("POST", (raw ? "evidence-pdf" : "evidence") + query, raw ? pdf : zip);
            AssertAnswered(answer, line + ": storing " + name);
            Dictionary<string, object> stored = Decode(ResponseBody(answer));
            Assert(
                (string)stored["filename"] == name && (!raw || (string)stored["path"] == UploadFolder + name),
                "The Document keeps the name and place asked for: " + answer
            );
            fixture.Pdfs[name] = pdf;
            artifacts.Add(
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", name },
                    { "path", UploadFolder + name },
                    { "sha256", raw ? stored["sha256"] : Sha256(zip) },
                }
            );
        }
        Dictionary<string, object> user = fixture.User(userId);
        if (user == null)
        {
            user =
                (Dictionary<string, object>)
                    (
                        (object[])
                            ((Dictionary<string, object>)Json.DeserializeObject(Database("x@example.mil")))["users"]
                    )[0];
            user["id"] = userId;
            user["last"] = "Sample";
            user["first"] = userId;
            user["email"] = userId + "@example.mil";
            fixture.Database["users"] = ((object[])fixture.Database["users"]).Concat(new object[] { user }).ToArray();
        }
        user["artifacts"] = ((object[])user["artifacts"]).Concat(artifacts).ToArray();
        AssertAnswered(fixture.Send("POST", "state-commit", fixture.Records()), line + ": the save of the records");
        AssertAnswered(
            fixture.Send("POST", "audit-batch", Encoding.UTF8.GetBytes(KeepBody(PageTime(DateTime.UtcNow), line))),
            line + ": the audit line"
        );
        AssertAnswered(fixture.Send("DELETE", "last-results?kind=sync", null), line + ": the last Sync review");
        AssertAnswered(
            fixture.Send(
                "POST",
                "workspace-status",
                Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}")
            ),
            line + ": the change indicator"
        );
    }

    // Every operation in the system folder that the probes record while work runs.
    private static string[] UploadTouches(UploadFixture fixture, Action work)
    {
        var audit = new List<string>();
        PortableStorage.AuditShareProbeForTests = audit.Add;
        ShareTouchProbe.Start();
        string[] touches;
        try
        {
            work();
        }
        finally
        {
            touches = ShareTouchProbe.Stop(fixture.Shared);
            PortableStorage.AuditShareProbeForTests = null;
        }
        return touches.Concat(audit).ToArray();
    }

    // AssertWithoutShare closes the lease file, which the snapshot then reads another way.
    private static string WithoutLeaseFile(string snapshot)
    {
        return String.Join("\n", snapshot.Split('\n').Where(line => !line.Contains("tracker-exclusive-session.lock")));
    }

    private static string StoredPdfSha256(string path)
    {
        return (string)
            typeof(PortableStorage)
                .GetMethod("EvidencePdfSha256", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { path });
    }

    // The Documents below Organizations in the system folder, by the PDF in each: "path sha256", in order.
    private static string[] StoredDocuments(string shared)
    {
        string organizations = Path.Combine(shared, "Organizations");
        return !Directory.Exists(organizations)
            ? new string[0]
            : Directory
                .GetFiles(organizations, "*", SearchOption.AllDirectories)
                .Select(path => path.Substring(shared.Length + 1).Replace('\\', '/') + " " + StoredPdfSha256(path))
                .OrderBy(item => item, StringComparer.Ordinal)
                .ToArray();
    }

    private static void AssertStored(UploadFixture fixture, string name, params string[] tags)
    {
        string[] expected = tags.Select(tag =>
                UploadFolder + UploadName(tag) + " " + Sha256(fixture.Pdfs[UploadName(tag)])
            )
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        string[] stored = StoredDocuments(fixture.Shared);
        Assert(stored.SequenceEqual(expected), name + ": " + String.Join("; ", stored));
    }

    // Adding a user with Documents and updating one touch nothing in the system folder, and neither does a file that is
    // refused. The next Commit stores every Document in its folder.
    private static void RunLocalUploadsWatched(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "local-uploads");
        try
        {
            string before = SystemFolderSnapshot(fixture.Shared);
            string[] touches = UploadTouches(
                fixture,
                () =>
                {
                    SendUserWithDocuments(fixture, "user-2", "ADD USER: watched", "One", "Two");
                    SendUserWithDocuments(fixture, "user-1", "MODIFY USER: watched", "Three");
                }
            );
            Assert(
                touches.Length == 0 && SystemFolderSnapshot(fixture.Shared) == before,
                "Adding and updating a user with Documents touches nothing in the system folder: "
                    + String.Join("; ", touches)
            );

            string refused = null;
            touches = UploadTouches(
                fixture,
                () =>
                    refused = fixture.Send(
                        "POST",
                        "evidence-pdf?organization=GOV&kind=DoD%20Cyber%20Cert&filename=" + UploadName("Bad"),
                        Encoding.UTF8.GetBytes("not a PDF")
                    )
            );
            Assert(
                refused.StartsWith("HTTP/1.1 400", StringComparison.Ordinal)
                    && touches.Length == 0
                    && SystemFolderSnapshot(fixture.Shared) == before,
                "A file that is no PDF is refused, and its error report waits in the local copy: "
                    + refused
                    + String.Join("; ", touches)
            );
            AssertAnswered(fixture.Send("POST", "workspace-publish", fixture.Records()), "The Commit");
            AssertStored(fixture, "The Commit stores each Document in its folder", "One", "Two", "Three");
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    // The same while the system folder cannot be reached: every request is answered, and the Commit after it stores
    // the Documents.
    private static void RunLocalUploadsWithoutShare(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "local-uploads-away");
        try
        {
            string before = SystemFolderSnapshot(fixture.Shared);
            var folder = new MoveFixture
            {
                Storage = fixture.Storage,
                SystemId = UploadSystem,
                Shared = fixture.Shared,
            };
            // The work itself, on this thread: no error, not even one that is handled.
            AssertWithoutShare(
                folder,
                "Storing a Document",
                () =>
                {
                    byte[] pdf = TaggedPdf("local upload " + fixture.Root + "Six");
                    string name = UploadName("Six");
                    fixture.Storage.StoreEvidencePdf(UploadSystem, "GOV", "DoD Cyber Cert", name, pdf);
                    fixture.Storage.StoreEvidence(
                        UploadSystem,
                        "GOV",
                        "DoD Cyber Cert",
                        UploadName("Five"),
                        EvidenceZip(
                            UploadName("Five").Replace(".zip", ""),
                            TaggedPdf("local upload " + fixture.Root + "Five")
                        )
                    );
                }
            );
            AssertWithoutShare(
                folder,
                "Adding and updating a user with Documents",
                () =>
                {
                    SendUserWithDocuments(fixture, "user-3", "ADD USER: away", "Four", "Five");
                    SendUserWithDocuments(fixture, "user-1", "MODIFY USER: away", "Six");
                }
            );
            Assert(
                WithoutLeaseFile(SystemFolderSnapshot(fixture.Shared)) == WithoutLeaseFile(before),
                "Nothing of it is in the system folder before the Commit."
            );

            foreach (object lease in HeldLeases(fixture.Storage).Values)
            {
                FieldInfo stream = lease.GetType().GetField("Stream");
                stream.SetValue(
                    lease,
                    new FileStream(
                        ((FileStream)stream.GetValue(lease)).Name,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.Read
                    )
                );
            }
            AssertAnswered(fixture.Send("POST", "workspace-publish", fixture.Records()), "The Commit");
            AssertStored(
                fixture,
                "The Commit stores each Document in its folder and no other file",
                "Four",
                "Five",
                "Six"
            );
            string records = fixture.Storage.ReadManifest(UploadSystem);
            Assert(
                new[] { "user-3@example.mil", UploadName("Four"), UploadName("Six") }.All(records.Contains)
                    && LoggedEntries(fixture.Shared, "ADD USER: ").Length == 1
                    && LoggedEntries(fixture.Shared, "MODIFY USER: ").Length == 1,
                "The shared records name the users and their Documents, and the audit log has both lines."
            );
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }

    // Another computer takes Full Access. A Document added after that stays in the local copy, as a save of records
    // does; Commit is refused and nothing of it reaches the system folder. The other computer commits. Once this
    // computer has Full Access again its Documents go out: also the one whose name the other computer used meanwhile
    // for a different file, which stays as it is.
    private static void RunLocalUploadsAfterTakeOver(string parent)
    {
        UploadFixture fixture = NewUploadFixture(parent, "local-uploads-taken");
        try
        {
            string fence = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json");
            SendUserWithDocuments(fixture, "user-2", "ADD USER: before", "Before");
            File.WriteAllText(
                fence,
                "{\"version\":1,\"generation\":999,\"sessionId\":\"other-session\",\"actor\":\"RAPTOR\\\\Other\",\"computer\":\"SYNTHETIC\",\"createdAtUtc\":\"2026-12-16T00:00:00.0000000Z\"}"
            );
            string before = SystemFolderSnapshot(fixture.Shared);
            string[] touches = UploadTouches(
                fixture,
                () => SendUserWithDocuments(fixture, "user-3", "ADD USER: after", "After", "Both")
            );
            Assert(
                touches.Length == 0,
                "After another computer took Full Access a Document is still stored here, without a look at the system folder: "
                    + String.Join("; ", touches)
            );
            string refused = fixture.Send("POST", "workspace-publish", fixture.Records());
            Assert(
                refused.StartsWith("HTTP/1.1 403", StringComparison.Ordinal)
                    && refused.Contains("Full Access lease")
                    && SystemFolderSnapshot(fixture.Shared) == before
                    && StoredDocuments(fixture.Shared).Length == 0,
                "Commit is refused and leaves the system folder as it was: " + refused
            );
            Assert(
                new[] { "Before", "After", "Both" }.All(tag =>
                    File.Exists(LocalEvidenceFile(fixture.Storage, UploadSystem, UploadFolder + UploadName(tag)))
                ),
                "The Documents wait in the local copy."
            );
            fixture.Context.StopE2E();

            byte[] theirs = TaggedPdf("the other computer's file");
            using (
                var other = new PortableStorage(
                    "DOMAIN\\operator-two",
                    Path.Combine(parent, "local-uploads-other", "mappings.json")
                )
            )
            {
                Assert(
                    other.MapForFullSession("other", fixture.Shared, "other-computer-session"),
                    "The other computer has Full Access."
                );
                other.VerifyLatest("other", "system-1", "startup");
                string sha256 = (string)
                    Decode(other.StoreEvidencePdf("other", "GOV", "DoD Cyber Cert", UploadName("Both"), theirs))[
                        "sha256"
                    ];
                var records = (Dictionary<string, object>)Json.DeserializeObject(Database("first@example.mil"));
                ((Dictionary<string, object>)((object[])records["users"])[0])["artifacts"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "kind", "DoD Cyber Cert" },
                        { "filename", UploadName("Both") },
                        { "path", UploadFolder + UploadName("Both") },
                        { "sha256", sha256 },
                    },
                };
                other.PublishWorkspace(
                    "other",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "database", records },
                                { "csv", PublicationCsv("GOV", UploadName("Both")) },
                            }
                        )
                    )
                );
            }

            OpenUploadLauncher(fixture);
            string opened = fixture.Send("GET", "verify?logical=system-1&audit=startup", null);
            AssertAnswered(opened, "Full Access on this computer again");
            fixture.Database = (Dictionary<string, object>)Decode(ResponseBody(opened))["manifest"];
            Assert(
                fixture.User("user-2") != null
                    && fixture.User("user-3") != null
                    && ((object[])fixture.User("user-1")["artifacts"]).Length == 1,
                "The saved changes of this computer are brought forward onto the other computer's records."
            );
            AssertAnswered(fixture.Send("POST", "workspace-publish", fixture.Records()), "The Commit after it");
            string[] stored = StoredDocuments(fixture.Shared);
            string[] both = stored.Where(item => item.Contains("Sample_Both_")).ToArray();
            Assert(
                stored.Length == 4
                    && new[] { "Before", "After" }.All(tag =>
                        stored.Contains(UploadFolder + UploadName(tag) + " " + Sha256(fixture.Pdfs[UploadName(tag)]))
                    )
                    && both.Contains(UploadFolder + UploadName("Both") + " " + Sha256(theirs))
                    && both.Any(item =>
                        item.Contains("_CONFLICT_") && item.EndsWith(Sha256(fixture.Pdfs[UploadName("Both")]))
                    ),
                "Each Document is in its folder, and the file of the other computer is not replaced: "
                    + String.Join("; ", stored)
            );
        }
        finally
        {
            fixture.Context.StopE2E();
        }
    }
}
