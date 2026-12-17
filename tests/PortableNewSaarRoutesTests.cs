using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

// The New SAARs routes (N-2): list, file, open, handle and put back, the handled-area purge rules, Read-Only
// refusals and zero system-folder operations. All names, emails and files are synthetic.
internal static partial class PortableStorageTests
{
    private static byte[] TaggedPdf(string tag)
    {
        return Encoding.ASCII.GetBytes("%PDF-1.4\n% " + tag + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
    }

    private static Dictionary<string, object> RouteSaarRequest(string id, string status, params string[] hashes)
    {
        var request = new Dictionary<string, object>
        {
            { "id", id },
            { "created", "2026-12-01T15:00:00.000Z" },
            { "createdBy", "Synthetic Operator" },
            {
                "person",
                new Dictionary<string, object>
                {
                    { "last", "Hale" },
                    { "first", "Robin" },
                    { "middle", "" },
                    { "organization", "GOV" },
                    { "email", id + "@example.mil" },
                    { "designation", "CIV" },
                }
            },
            { "accountType", "General" },
            { "privilegedTypes", new object[0] },
            { "justification", "Synthetic request." },
            { "stage", "supervisor" },
            { "stageSince", "2026-12-01T15:00:00.000Z" },
            {
                "copies",
                hashes
                    .Select(
                        (hash, index) =>
                            (object)
                                new Dictionary<string, object>
                                {
                                    { "filename", (index + 1).ToString("00", CultureInfo.InvariantCulture) + ".pdf" },
                                    { "sha256", hash },
                                    { "received", "2026-12-02T15:00:00.000Z" },
                                    { "receivedBy", "Synthetic Operator" },
                                    { "signedStages", new object[] { "requester" } },
                                }
                    )
                    .ToArray()
            },
            { "drafts", new object[0] },
            { "status", status },
        };
        if (status != "open")
        {
            request["ended"] = "2026-12-03T15:00:00.000Z";
            request["endedBy"] = "Synthetic Operator";
        }
        if (status == "closed")
            request["closedArtifact"] = "Hale_Robin_(GOV)_GEN_SAAR_03DEC2026.pdf.zip";
        return request;
    }

    private static Dictionary<string, object> DatabaseWithRequests(string email, params object[] requests)
    {
        var database = (Dictionary<string, object>)Json.DeserializeObject(Database(email));
        ((Dictionary<string, object>)((object[])database["systems"])[0])["saarRequests"] = requests;
        return database;
    }

    private static void CommitDatabase(PortableStorage storage, string systemId, Dictionary<string, object> database)
    {
        storage.PublishWorkspace(
            systemId,
            Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "synthetic" } })
            )
        );
    }

    private static byte[] NewSaarBody(params object[] pairs)
    {
        var body = new Dictionary<string, object>();
        for (int index = 0; index < pairs.Length; index += 2)
            body[(string)pairs[index]] = pairs[index + 1];
        return Encoding.UTF8.GetBytes(Json.Serialize(body));
    }

    private static Dictionary<string, object> NewSaarList(PortableStorage storage, string systemId, string organization)
    {
        return (Dictionary<string, object>)Json.DeserializeObject(storage.ListNewSaars(systemId, organization));
    }

    private static Dictionary<string, object>[] NewSaarEntries(Dictionary<string, object> list, string key)
    {
        return ((object[])list[key]).Cast<Dictionary<string, object>>().ToArray();
    }

    private static bool Refused<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }

    internal static void RunNewSaarRoutes(string parent)
    {
        RunNewSaarRouteFiles(parent);
        RunNewSaarPurgeRules(parent);
        RunNewSaarRoutesOverHttp(parent);
    }

    // List, read, handle and put back against the local folder: traversal, links, size, SHA-256 and organization
    // checks, a path too long per file, and no operation on the system folder.
    private static void RunNewSaarRouteFiles(string parent)
    {
        string shared = Path.Combine(parent, "new-saar-routes-share"),
            cache = Path.Combine(parent, "new-saar-routes", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\new-saar-routes", cache))
        {
            Assert(storage.MapForFullSession("nsr", shared, "nsr-session"), "The routes test needs its own lease.");
            storage.CreateOrganization("nsr", "GOV");
            storage.CreateOrganization("nsr", "ABC");
            string workspace = (string)InvokePrivate(storage, "LocalWorkspaceRoot", "nsr");
            ShareTouchProbe.Start();
            Dictionary<string, object> empty = NewSaarList(storage, "nsr", null);
            string folder = storage.LocalNewSaarsDirectory("nsr", "GOV");
            Assert(
                NewSaarEntries(empty, "files").Length == 0 && NewSaarEntries(empty, "handled").Length == 0,
                "With no New SAARs folder the listing is empty."
            );
            byte[] copy = TaggedPdf("copy two"),
                large = new byte[26 * 1024 * 1024];
            string copyName = "Hale_Robin_(GOV)_SAAR_copy_02.pdf",
                copySha = Sha256(copy);
            File.WriteAllBytes(Path.Combine(folder, copyName), copy);
            File.WriteAllText(Path.Combine(folder, "note from the requester.txt"), "synthetic");
            File.WriteAllBytes(Path.Combine(folder, "Large scan.pdf"), large);
            File.WriteAllText(Path.Combine(folder, ".isut-0123.tmp"), "temporary");
            string hidden = Path.Combine(folder, "desktop.ini");
            File.WriteAllText(hidden, "[synthetic]");
            File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
            Directory.CreateDirectory(Path.Combine(folder, "Nested"));
            File.WriteAllBytes(Path.Combine(folder, "Nested", "Deeper.pdf"), copy);

            Dictionary<string, object> listed = NewSaarList(storage, "nsr", "GOV");
            Dictionary<string, object>[] files = NewSaarEntries(listed, "files");
            Dictionary<string, object> copyEntry = files.FirstOrDefault(item => (string)item["name"] == copyName),
                largeEntry = files.FirstOrDefault(item => (string)item["name"] == "Large scan.pdf");
            Assert(
                files.Length == 3
                    && copyEntry != null
                    && (string)copyEntry["sha256"] == copySha
                    && Convert.ToInt64(copyEntry["size"]) == copy.Length
                    && (string)copyEntry["organization"] == "GOV"
                    && Equals(copyEntry["tooLarge"], false)
                    && largeEntry != null
                    && Equals(largeEntry["tooLarge"], true)
                    && (string)largeEntry["sha256"] == Sha256(large)
                    && Equals(listed["truncated"], false),
                "The listing gives top-level files with size and SHA-256, and skips temporary, hidden and nested files: "
                    + Json.Serialize(listed)
            );
            Assert(
                NewSaarEntries(NewSaarList(storage, "nsr", null), "files").Length == 3,
                "Listing every organization reads the folders that exist."
            );

            // new-saar-file: the bytes, the SHA-256 check and the size limit.
            Assert(
                storage.ReadNewSaarFile("nsr", "GOV", copyName, copySha).SequenceEqual(copy)
                    && storage.ReadNewSaarFile("nsr", "GOV", copyName, null).SequenceEqual(copy),
                "new-saar-file returns the listed file."
            );
            Assert(
                Refused<InvalidDataException>(() =>
                    storage.ReadNewSaarFile("nsr", "GOV", copyName, new string('0', 64))
                ),
                "A file that no longer matches the listed SHA-256 is refused."
            );
            Assert(
                Refused<InvalidDataException>(() => storage.ReadNewSaarFile("nsr", "GOV", "Large scan.pdf", null)),
                "A file over the 25 MB SAAR limit is refused."
            );
            foreach (
                string name in new[]
                {
                    "..\\" + copyName,
                    "../" + copyName,
                    "..",
                    ".",
                    "Nested\\Deeper.pdf",
                    "C:\\" + copyName,
                    copyName + ":stream",
                    "",
                    copyName + ".note.json",
                }
            )
                Assert(
                    Refused<InvalidDataException>(() => storage.ReadNewSaarFile("nsr", "GOV", name, null)),
                    "A name with a folder part or that is not a plain file name is refused: " + name
                );
            Assert(
                Refused<InvalidDataException>(() => storage.ReadNewSaarFile("nsr", "GOV\\..\\ABC", copyName, null))
                    && Refused<FileNotFoundException>(() => storage.ReadNewSaarFile("nsr", "ABC", copyName, null)),
                "Another organization's path is refused and its folder never serves this organization's file."
            );
            Assert(
                Refused<InvalidDataException>(() =>
                    storage.ReadNewSaarFile("nsr", "GOV", new string('L', 250) + ".pdf", null)
                ),
                "A path too long for this build is refused with its own message."
            );
            var longEntry =
                (Dictionary<string, object>)
                    InvokePrivate(
                        null,
                        "NewSaarFileEntry",
                        workspace,
                        "GOV",
                        Path.Combine(folder, new string('L', 260) + ".pdf")
                    );
            Assert(
                (string)longEntry["error"] == "path-too-long" && !longEntry.ContainsKey("sha256"),
                "A path too long is listed with its own error, per file: " + Json.Serialize(longEntry)
            );

            // Links: a reparse point that could leave the workspace is listed with an error and refused everywhere.
            string linked = Path.Combine(folder, "Linked.pdf");
            File.WriteAllBytes(linked, copy);
            PortableStorage.ReparseTagOverrideForTests = path =>
                String.Equals(path, linked, StringComparison.OrdinalIgnoreCase) ? (uint?)0xA000000C : null;
            try
            {
                Dictionary<string, object> linkEntry = NewSaarEntries(NewSaarList(storage, "nsr", "GOV"), "files")
                    .First(item => (string)item["name"] == "Linked.pdf");
                Assert(
                    (string)linkEntry["error"] == "link" && !linkEntry.ContainsKey("sha256"),
                    "A link is listed with an error and never hashed."
                );
                Assert(
                    Refused<UnauthorizedAccessException>(() =>
                        storage.ReadNewSaarFile("nsr", "GOV", "Linked.pdf", null)
                    )
                        && Refused<UnauthorizedAccessException>(() =>
                            storage.HandleNewSaar(
                                "nsr",
                                NewSaarBody(
                                    "organization",
                                    "GOV",
                                    "file",
                                    "Linked.pdf",
                                    "sha256",
                                    copySha,
                                    "action",
                                    "clear",
                                    "reason",
                                    "operator"
                                )
                            )
                        ),
                    "A link is never read or moved."
                );
            }
            finally
            {
                PortableStorage.ReparseTagOverrideForTests = null;
            }
            File.Delete(linked);

            // Handle: refused on a changed file or an invalid action; never deletes; the move is checked.
            Func<object[], byte[]> handle = extra =>
                NewSaarBody(
                    new object[] { "organization", "GOV", "file", copyName, "sha256", copySha }
                        .Concat(extra)
                        .ToArray()
                );
            Assert(
                Refused<InvalidDataException>(() =>
                    storage.HandleNewSaar(
                        "nsr",
                        NewSaarBody(
                            "organization",
                            "GOV",
                            "file",
                            copyName,
                            "sha256",
                            Sha256(TaggedPdf("other")),
                            "action",
                            "clear",
                            "reason",
                            "duplicate"
                        )
                    )
                ) && File.Exists(Path.Combine(folder, copyName)),
                "A SHA-256 that no longer matches the file is refused and the file stays."
            );
            foreach (
                object[] invalid in new[]
                {
                    new object[] { "action", "bogus" },
                    new object[] { "action", "add-to-request" },
                    new object[] { "action", "clear" },
                    new object[] { "action", "clear", "reason", "tidy" },
                    new object[] { "action", "file-on-user", "userId", "user 1" },
                    new object[] { "action", "add-to-request", "requestId", "req-1", "userId", "user-1" },
                    new object[] { "action", "clear", "reason", "operator", "evidence", "x.pdf" },
                }
            )
                Assert(
                    Refused<InvalidDataException>(() => storage.HandleNewSaar("nsr", handle(invalid))),
                    "An invalid action is refused: " + Json.Serialize(invalid)
                );
            Assert(
                Refused<FileNotFoundException>(() =>
                    storage.HandleNewSaar(
                        "nsr",
                        NewSaarBody(
                            "organization",
                            "ABC",
                            "file",
                            copyName,
                            "sha256",
                            copySha,
                            "action",
                            "clear",
                            "reason",
                            "operator"
                        )
                    )
                ),
                "Handling a file under another organization is refused."
            );
            var handled =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.HandleNewSaar(
                            "nsr",
                            handle(new object[] { "action", "add-to-request", "requestId", "req-1" })
                        )
                    );
            string id = (string)handled["id"],
                handledDirectory = storage.LocalNewSaarsHandledDirectory("nsr", "GOV");
            Assert(
                id == copySha.Substring(0, 8) + "_" + copyName
                    && !File.Exists(Path.Combine(folder, copyName))
                    && File.ReadAllBytes(Path.Combine(handledDirectory, id)).SequenceEqual(copy)
                    && File.Exists(Path.Combine(handledDirectory, id + ".note.json"))
                    && !File.ReadAllText(Path.Combine(handledDirectory, id + ".note.json")).Contains("req-1"),
                "Handling moves the file, unchanged, into the handled area with a protected note."
            );
            Dictionary<string, object> afterHandle = NewSaarList(storage, "nsr", "GOV");
            Dictionary<string, object> putBack = NewSaarEntries(afterHandle, "handled").Single();
            Assert(
                (string)putBack["id"] == id
                    && (string)putBack["action"] == "add-to-request"
                    && (string)putBack["requestId"] == "req-1"
                    && (string)putBack["sha256"] == copySha
                    && NewSaarEntries(afterHandle, "files").All(item => (string)item["name"] != copyName),
                "A handled file whose action is not in the record is offered for Put back: "
                    + Json.Serialize(afterHandle)
            );

            // Put back: refused under another organization or with a changed SHA-256; then moved back unchanged.
            Assert(
                Refused<FileNotFoundException>(() =>
                    storage.RestoreNewSaar("nsr", NewSaarBody("organization", "ABC", "id", id, "sha256", copySha))
                )
                    && Refused<InvalidDataException>(() =>
                        storage.RestoreNewSaar(
                            "nsr",
                            NewSaarBody("organization", "GOV", "id", id, "sha256", new string('1', 64))
                        )
                    )
                    && Refused<InvalidDataException>(() =>
                        storage.RestoreNewSaar(
                            "nsr",
                            NewSaarBody("organization", "GOV", "id", "..\\" + id, "sha256", copySha)
                        )
                    ),
                "Put back refuses another organization, a changed file and a path."
            );
            var restored =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.RestoreNewSaar("nsr", NewSaarBody("organization", "GOV", "id", id, "sha256", copySha))
                    );
            Assert(
                Equals(restored["restored"], true)
                    && File.ReadAllBytes(Path.Combine(folder, copyName)).SequenceEqual(copy)
                    && !File.Exists(Path.Combine(handledDirectory, id))
                    && !File.Exists(Path.Combine(handledDirectory, id + ".note.json")),
                "Put back returns the file unchanged and removes its note."
            );
            string[] touches = ShareTouchProbe.Stop(shared);
            Assert(
                touches.Length == 0,
                "The New SAARs routes make no system-folder operation: " + String.Join("; ", touches)
            );
            Assert(
                !Directory
                    .EnumerateFileSystemEntries(shared, "*", SearchOption.AllDirectories)
                    .Any(path => path.IndexOf("New SAARs", StringComparison.OrdinalIgnoreCase) >= 0),
                "Nothing named New SAARs exists on the system folder."
            );
            string audit = String.Join(
                "\n",
                Directory
                    .EnumerateFiles(shared, "*", SearchOption.AllDirectories)
                    .Where(path => path.IndexOf("Audit", StringComparison.OrdinalIgnoreCase) >= 0)
                    .Select(path => File.ReadAllText(path))
            );
            Assert(
                audit.IndexOf("Hale_Robin", StringComparison.OrdinalIgnoreCase) < 0
                    && audit.IndexOf("NEW SAAR", StringComparison.OrdinalIgnoreCase) < 0,
                "The New SAARs actions write no shared audit line."
            );
        }
    }

    // The purge rules, each on its own file, and Put back after a discarded session.
    private static void RunNewSaarPurgeRules(string parent)
    {
        string shared = Path.Combine(parent, "new-saar-purge-share"),
            cache = Path.Combine(parent, "new-saar-purge", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\new-saar-purge", cache))
        {
            Assert(storage.MapForFullSession("nsp", shared, "nsp-session"), "The purge test needs its own lease.");
            storage.CreateOrganization("nsp", "GOV");
            byte[] referenced = TaggedPdf("referenced"),
                closed = TaggedPdf("closed"),
                started = TaggedPdf("started"),
                cleared = TaggedPdf("cleared"),
                discarded = TaggedPdf("discarded");
            CommitDatabase(
                storage,
                "nsp",
                DatabaseWithRequests(
                    "purge@example.mil",
                    RouteSaarRequest("req-open", "open", Sha256(referenced)),
                    RouteSaarRequest("req-closed", "closed")
                )
            );
            string folder = storage.LocalNewSaarsDirectory("nsp", "GOV");
            Action<string, byte[], object[]> handle = (name, bytes, extra) =>
            {
                File.WriteAllBytes(Path.Combine(folder, name), bytes);
                storage.HandleNewSaar(
                    "nsp",
                    NewSaarBody(
                        new object[] { "organization", "GOV", "file", name, "sha256", Sha256(bytes) }
                            .Concat(extra)
                            .ToArray()
                    )
                );
            };
            handle("Referenced.pdf", referenced, new object[] { "action", "clear", "reason", "duplicate" });
            handle("Closed.pdf", closed, new object[] { "action", "add-to-request", "requestId", "req-closed" });
            handle("Started.pdf", started, new object[] { "action", "start-request", "requestId", "req-new" });
            handle("Cleared.pdf", cleared, new object[] { "action", "clear", "reason", "operator" });
            handle("Discarded.pdf", discarded, new object[] { "action", "add-to-request", "requestId", "req-open" });
            // The local record holds the started request with its copy. The copy added to req-open is not in it, as
            // after a discarded session.
            storage.SaveSystemState(
                "nsp",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object>
                        {
                            {
                                "database",
                                DatabaseWithRequests(
                                    "purge@example.mil",
                                    RouteSaarRequest("req-open", "open", Sha256(referenced)),
                                    RouteSaarRequest("req-closed", "closed"),
                                    RouteSaarRequest("req-new", "open", Sha256(started))
                                )
                            },
                            { "csv", "synthetic" },
                        }
                    )
                )
            );
            string handledDirectory = storage.LocalNewSaarsHandledDirectory("nsp", "GOV");
            Func<string, bool> kept = name =>
                Directory.GetFiles(handledDirectory).Any(path => Path.GetFileName(path).EndsWith("_" + name));
            Dictionary<string, object> first = NewSaarList(storage, "nsp", "GOV");
            string[] offered = NewSaarEntries(first, "handled").Select(item => (string)item["name"]).ToArray();
            Assert(
                !kept("Referenced.pdf")
                    && !kept("Closed.pdf")
                    && kept("Started.pdf")
                    && kept("Cleared.pdf")
                    && kept("Discarded.pdf")
                    && Convert.ToInt32(first["purged"]) == 2,
                "Purged: a file the committed record references and one whose request is closed there. Kept: an"
                    + " uncommitted start, a clear and a copy the record lost. Listing: "
                    + Json.Serialize(first)
            );
            Assert(
                offered.OrderBy(name => name).SequenceEqual(new[] { "Cleared.pdf", "Discarded.pdf" }),
                "Put back is offered for the clear and for the copy a discarded session lost, not for the start the"
                    + " record holds: "
                    + String.Join(", ", offered)
            );
            string startedId = Sha256(started).Substring(0, 8) + "_Started.pdf";
            Assert(
                Refused<InvalidDataException>(() =>
                    storage.RestoreNewSaar(
                        "nsp",
                        NewSaarBody("organization", "GOV", "id", startedId, "sha256", Sha256(started))
                    )
                ),
                "A file whose action is in the local record cannot be put back."
            );

            // A Commit that does not include the started request (it ended in the same session) completes after both
            // actions: the start (now absent there) and the clear are purged; the lost copy is still offered.
            CommitDatabase(
                storage,
                "nsp",
                DatabaseWithRequests(
                    "purge-after@example.mil",
                    RouteSaarRequest("req-open", "open", Sha256(referenced)),
                    RouteSaarRequest("req-closed", "closed")
                )
            );
            Dictionary<string, object> second = NewSaarList(storage, "nsp", "GOV");
            Assert(
                !kept("Started.pdf")
                    && !kept("Cleared.pdf")
                    && kept("Discarded.pdf")
                    && NewSaarEntries(second, "handled")
                        .Select(item => (string)item["name"])
                        .SequenceEqual(new[] { "Discarded.pdf" }),
                "After a Commit, an absent request's file and a clear are purged; the lost copy is still offered: "
                    + Json.Serialize(second)
            );
            string discardedId = Sha256(discarded).Substring(0, 8) + "_Discarded.pdf";
            storage.RestoreNewSaar(
                "nsp",
                NewSaarBody("organization", "GOV", "id", discardedId, "sha256", Sha256(discarded))
            );
            Assert(
                File.ReadAllBytes(Path.Combine(folder, "Discarded.pdf")).SequenceEqual(discarded),
                "The copy a discarded session lost is put back unchanged."
            );

            // The rules one by one on synthetic notes: the committed user holding the filed name, a cancelled
            // request, an absent request before any Commit, and a clear before any Commit.
            var committed = DatabaseWithRequests("rules@example.mil", RouteSaarRequest("req-cancelled", "cancelled"));
            ((Dictionary<string, object>)((object[])committed["users"])[0])["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", "Hale_Robin_(GOV)_GEN_SAAR_05DEC2026.pdf.zip" },
                    { "sha256", new string('e', 64) },
                },
            };
            Func<Dictionary<string, object>, DateTime?, bool> purgeable = (note, committedAt) =>
                (bool)
                    typeof(PortableStorage)
                        .GetMethod("NewSaarPurgeable", BindingFlags.NonPublic | BindingFlags.Static)
                        .Invoke(
                            null,
                            new object[]
                            {
                                note,
                                committed,
                                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                                committedAt,
                            }
                        );
            Func<object[], Dictionary<string, object>> note2 = pairs =>
            {
                var value = new Dictionary<string, object>
                {
                    { "sha256", new string('a', 64) },
                    { "handledUtc", "2026-12-10T12:00:00.0000000Z" },
                };
                for (int index = 0; index < pairs.Length; index += 2)
                    value[(string)pairs[index]] = pairs[index + 1];
                return value;
            };
            DateTime before = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc),
                after = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
            Assert(
                purgeable(
                    note2(
                        new object[]
                        {
                            "action",
                            "file-on-user",
                            "userId",
                            "user-1",
                            "evidence",
                            "Hale_Robin_(GOV)_GEN_SAAR_05DEC2026.pdf.zip",
                        }
                    ),
                    null
                )
                    && !purgeable(note2(new object[] { "action", "file-on-user", "userId", "user-1" }), null)
                    && purgeable(note2(new object[] { "action", "add-to-request", "requestId", "req-cancelled" }), null)
                    && !purgeable(note2(new object[] { "action", "start-request", "requestId", "req-absent" }), null)
                    && !purgeable(note2(new object[] { "action", "start-request", "requestId", "req-absent" }), before)
                    && purgeable(note2(new object[] { "action", "start-request", "requestId", "req-absent" }), after)
                    && !purgeable(note2(new object[] { "action", "clear", "reason", "operator" }), before)
                    && purgeable(note2(new object[] { "action", "clear", "reason", "operator" }), after),
                "Each purge rule holds on its own, and nothing is purged before a Commit unless committed data needs it."
            );
        }
    }

    // Over the launcher: Full Access only, every route refused in Read-Only, body limits, and no system-folder
    // operation for open, list, file, handle or put back.
    private static void RunNewSaarRoutesOverHttp(string parent)
    {
        foreach (string action in new[] { "new-saar-list", "new-saar-file" })
            Assert(
                !LauncherPolicy.ReadOnlyStorageActionAllowed(action, "GET")
                    && !LauncherPolicy.ReadOnlyStorageActionAllowed(action, "HEAD")
                    && LauncherPolicy.StorageActionRequiresLease(action, "GET")
                    && LauncherPolicy.StorageActionRequiresSerialization(action)
                    && !LauncherPolicy.LeaseCheckReadsFence(action, "GET"),
                action + " is Full Access only, serialized, refused in Read-Only, and reads no fence."
            );
        foreach (string action in new[] { "new-saar-open", "new-saar-handle", "new-saar-restore" })
            Assert(
                !LauncherPolicy.ReadOnlyStorageActionAllowed(action, "POST")
                    && LauncherPolicy.StorageActionRequiresLease(action, "POST")
                    && LauncherPolicy.StorageActionRequiresSerialization(action)
                    && !LauncherPolicy.LeaseCheckReadsFence(action, "POST")
                    && LauncherPolicy.RequestBodyLimit("/api/storage/e2e-system/" + action, "POST") == 4096,
                action + " is Full Access only, serialized, refused in Read-Only, and takes a small body."
            );
        string root = Path.Combine(parent, "new-saar-routes-e2e"),
            mapped = Path.Combine(root, "mapped");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            var storage = (PortableStorage)
                typeof(TrackerContext)
                    .GetField("storage", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(context);
            var opened = new List<string>();
            storage.NewSaarsFolderOpener = path => opened.Add(path);
            Func<string, byte[], string> post = (action, body) =>
                RawLauncherRequest(context, "POST", "/api/storage/e2e-system/" + action, body, true, true);
            Func<string, string> get = target =>
                RawLauncherRequest(context, "GET", "/api/storage/e2e-system/" + target, null, true, true);
            Func<string, string> bodyOf = response => response.Substring(response.IndexOf("\r\n\r\n") + 4);
            Assert(
                post("organizations?name=GOV", null).StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "The organization is created locally first."
            );
            byte[] bytes = TaggedPdf("over http");
            string name = "Moss_Avery_(GOV)_SAAR_copy_01.pdf",
                sha = Sha256(bytes),
                query = "organization=GOV&file=" + Uri.EscapeDataString(name);
            ShareTouchProbe.Start();
            string open = post("new-saar-open", NewSaarBody("organization", "GOV"));
            string folder = opened.SingleOrDefault() ?? "";
            File.WriteAllBytes(Path.Combine(folder, name), bytes);
            string list = get("new-saar-list?organization=GOV"),
                file = get("new-saar-file?" + query + "&sha256=" + sha),
                allList = get("new-saar-list"),
                handled = post(
                    "new-saar-handle",
                    NewSaarBody(
                        "organization",
                        "GOV",
                        "file",
                        name,
                        "sha256",
                        sha,
                        "action",
                        "clear",
                        "reason",
                        "operator"
                    )
                ),
                afterHandle = get("new-saar-list?organization=GOV"),
                restore = post(
                    "new-saar-restore",
                    NewSaarBody("organization", "GOV", "id", sha.Substring(0, 8) + "_" + name, "sha256", sha)
                );
            string[] touches = ShareTouchProbe.Stop(mapped);
            Assert(
                open.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && folder.EndsWith("GOV New SAARs", StringComparison.OrdinalIgnoreCase)
                    && list.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && list.Contains(sha)
                    && allList.Contains(sha)
                    && file.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && bodyOf(file) == Encoding.ASCII.GetString(bytes)
                    && handled.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && afterHandle.Contains("\"action\":\"clear\"")
                    && restore.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && File.Exists(Path.Combine(folder, name)),
                "Open, list, file, handle and put back answer over the launcher. Responses: "
                    + String.Join(" / ", new[] { open, list, handled, restore })
            );
            Assert(
                touches.Length == 0,
                "The New SAARs routes make no system-folder operation, not even a fence read: "
                    + String.Join("; ", touches)
            );
            Assert(
                RawLauncherRequest(context, "POST", "/api/storage/e2e-system/new-saar-handle", null, true, true, 4097)
                    .StartsWith("HTTP/1.1 413", StringComparison.Ordinal),
                "A New SAARs request over its body limit is refused."
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "GET",
                        "/api/storage/e2e-system/new-saar-list",
                        null,
                        true,
                        true,
                        null,
                        null
                    )
                    .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
                "Without the Full Access lease the listing is refused."
            );
            FieldInfo mode = typeof(TrackerContext).GetField(
                "sessionAccessMode",
                BindingFlags.NonPublic | BindingFlags.Instance
            );
            mode.SetValue(context, "read-only");
            try
            {
                var answers = new Dictionary<string, string>
                {
                    { "new-saar-list", get("new-saar-list?organization=GOV") },
                    { "new-saar-file", get("new-saar-file?" + query) },
                    { "new-saar-open", post("new-saar-open", NewSaarBody("organization", "GOV")) },
                    {
                        "new-saar-handle",
                        post(
                            "new-saar-handle",
                            NewSaarBody(
                                "organization",
                                "GOV",
                                "file",
                                name,
                                "sha256",
                                sha,
                                "action",
                                "clear",
                                "reason",
                                "operator"
                            )
                        )
                    },
                    {
                        "new-saar-restore",
                        post(
                            "new-saar-restore",
                            NewSaarBody("organization", "GOV", "id", sha.Substring(0, 8) + "_" + name, "sha256", sha)
                        )
                    },
                };
                foreach (KeyValuePair<string, string> answer in answers)
                    Assert(
                        answer.Value.StartsWith("HTTP/1.1 403", StringComparison.Ordinal)
                            && answer.Value.Contains("Read-Only Access"),
                        answer.Key + " must be refused in Read-Only: " + answer.Value
                    );
                Assert(
                    File.Exists(Path.Combine(folder, name)) && opened.Count == 1,
                    "Read-Only refusals move and open nothing."
                );
            }
            finally
            {
                mode.SetValue(context, "full");
            }
        }
        finally
        {
            context.StopE2E();
        }
    }
}
