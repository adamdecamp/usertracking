using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

internal static partial class PortableStorageTests
{
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 100 * 1024 * 1024 };

    // The launcher's workspace watcher rewrites the review flag on its own when a test places a file
    // in the organization folder, so a direct write can briefly collide with it. Retry those collisions.
    private static void WriteReviewFlag(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllText(path, "changed");
                return;
            }
            catch (IOException)
            {
                if (attempt >= 40)
                    throw;
                Thread.Sleep(50);
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    [ThreadStatic]
    private static int longestRetryPause;

    private static bool StrictJsonText(string text)
    {
        // JavaScriptSerializer accepts raw control characters inside strings; a browser's JSON.parse does not.
        return text.All(item => item >= '\u0020' && item != '\u2028' && item != '\u2029');
    }

    private static string JsonStringRoundTrip(string value)
    {
        string text = "{\"value\":\"" + TrackerContext.Json(value) + "\"}";
        Assert(StrictJsonText(text), "Launcher JSON text should not carry raw control characters.");
        return Convert.ToString(
            Json.Deserialize<Dictionary<string, object>>(text)["value"],
            CultureInfo.InvariantCulture
        );
    }

    private static void LauncherJsonEscaperTests()
    {
        var special = new List<string>();
        for (int code = 0; code < 0x20; code++)
            special.Add(((char)code).ToString());
        special.Add("\"");
        special.Add("\\");
        special.Add("\u2028");
        special.Add("\u2029");
        foreach (string character in special)
        {
            string value = "Synthetic" + character + "Name";
            string escaped = TrackerContext.Json(value);
            Assert(
                escaped.All(item => item >= '\u0020' && item != '\u2028' && item != '\u2029'),
                "The launcher JSON escaper left U+" + ((int)character[0]).ToString("X4") + " unescaped."
            );
            Assert(
                JsonStringRoundTrip(value) == value,
                "The launcher JSON escaper did not round-trip U+" + ((int)character[0]).ToString("X4") + "."
            );
        }
        string allSpecial = String.Concat(special) + "Synthetic\tFolder\r\nName";
        Assert(JsonStringRoundTrip(allSpecial) == allSpecial, "Mixed special characters did not round-trip.");
        Assert(
            TrackerContext.Json("a\tb\u0000c\u001f\"\\\u2028") == "a\\tb\\u0000c\\u001f\\\"\\\\\\u2028",
            "The launcher JSON escaper should use the short escapes and lowercase \\u00XX for the rest."
        );
        string[] ordinary =
        {
            "",
            "Synthetic Folder",
            "2026-12-15T12:34:56.789Z",
            "Evidence/Org A/report-1.pdf",
            "C:\\Synthetic\\Path\\file.pdf",
            "Quote \"name\" & <tag> 'single' \u00e9 \u00f1 \u6f22\u5b57 \uD83D\uDE00",
        };
        foreach (string value in ordinary)
        {
            string previous = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
            Assert(
                TrackerContext.Json(value) == previous,
                "Ordinary launcher JSON text should keep its previous bytes: " + value
            );
            Assert(JsonStringRoundTrip(value) == value, "Ordinary launcher JSON text should round-trip: " + value);
        }
        Assert(TrackerContext.Json(null) == "", "A missing launcher JSON value should be written as empty.");

        string control = LauncherPolicy.ControlJson(
            true,
            "operator-exit",
            false,
            true,
            false,
            2,
            true,
            "state\tcommit\u0000x"
        );
        Assert(
            StrictJsonText(control),
            "The /api/control reply should escape control characters so a strict JSON parser accepts it."
        );
        var parsed = Json.Deserialize<Dictionary<string, object>>(control);
        Assert(
            String.Join(",", parsed.Keys)
                == "shutdownRequested,reason,backupClean,shutdownFinalizationActive,shutdownFinalizationComplete,activeStorageRequests,longOperationActive,activeOperation",
            "The /api/control reply should keep its field names and order."
        );
        Assert(
            (bool)parsed["shutdownRequested"]
                && (string)parsed["reason"] == "operator-exit"
                && !(bool)parsed["backupClean"]
                && (bool)parsed["shutdownFinalizationActive"]
                && !(bool)parsed["shutdownFinalizationComplete"]
                && Convert.ToInt32(parsed["activeStorageRequests"], CultureInfo.InvariantCulture) == 2
                && (bool)parsed["longOperationActive"]
                && (string)parsed["activeOperation"] == "state\tcommit\u0000x",
            "The /api/control reply should stay valid JSON when activeOperation carries control characters."
        );
        var idle = Json.Deserialize<Dictionary<string, object>>(
            LauncherPolicy.ControlJson(false, null, true, false, false, 0, false, null)
        );
        Assert(
            (string)idle["reason"] == "" && (string)idle["activeOperation"] == "" && (bool)idle["backupClean"],
            "An idle /api/control reply should write empty strings for a missing reason and operation."
        );
    }

    private static string LocalEvidenceFile(PortableStorage storage, string systemId, string relative)
    {
        object[] arguments = { systemId, relative, null };
        string localRoot = storage.LocalWorkspacePath(systemId);
        try
        {
            string result = Convert.ToString(
                typeof(PortableStorage)
                    .GetMethod("ResolveEvidencePath", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(storage, arguments)
            );
            return String.Equals(Convert.ToString(arguments[2]), localRoot, StringComparison.OrdinalIgnoreCase)
                ? result
                : Path.Combine(localRoot, relative);
        }
        catch (TargetInvocationException error)
        {
            if (error.InnerException is FileNotFoundException)
                return Path.Combine(localRoot, relative);
            throw;
        }
    }

    private static string RawLauncherRequest(
        TrackerContext context,
        string method,
        string path,
        byte[] body,
        bool includeToken,
        bool validOrigin,
        long? declaredLength = null,
        string leaseSession = "e2e-session"
    )
    {
        using (var client = new TcpClient("127.0.0.1", context.E2EPort))
        using (NetworkStream stream = client.GetStream())
        {
            byte[] requestBody = body ?? new byte[0];
            long length = declaredLength ?? requestBody.LongLength;
            string headers =
                method
                + " "
                + path
                + " HTTP/1.1\r\nHost: localhost:"
                + context.E2EPort.ToString(CultureInfo.InvariantCulture)
                + "\r\nConnection: close\r\n"
                + (
                    (method == "POST" || method == "DELETE")
                        ? "Origin: "
                            + (
                                validOrigin
                                    ? "http://localhost:" + context.E2EPort.ToString(CultureInfo.InvariantCulture)
                                    : "https://invalid.example"
                            )
                            + "\r\n"
                        : ""
                )
                + (includeToken ? "X-RAPTOR-Session-Token: " + context.E2ESessionToken + "\r\n" : "")
                + (leaseSession == null ? "" : "X-RAPTOR-Lease-Session: " + leaseSession + "\r\n")
                + "Content-Length: "
                + length.ToString(CultureInfo.InvariantCulture)
                + "\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (requestBody.Length > 0)
                stream.Write(requestBody, 0, requestBody.Length);
            stream.Flush();
            using (var response = new MemoryStream())
            {
                byte[] buffer = new byte[4096];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    response.Write(buffer, 0, read);
                return Encoding.UTF8.GetString(response.ToArray());
            }
        }
    }

    private static string RawLauncherHeaders(TrackerContext context, string headerBlock)
    {
        using (var client = new TcpClient("127.0.0.1", context.E2EPort))
        using (NetworkStream stream = client.GetStream())
        {
            client.ReceiveTimeout = 10000;
            client.SendTimeout = 10000;
            byte[] request = Encoding.ASCII.GetBytes(headerBlock);
            stream.Write(request, 0, request.Length);
            stream.Flush();
            using (var response = new MemoryStream())
            {
                byte[] buffer = new byte[4096];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    response.Write(buffer, 0, read);
                return Encoding.UTF8.GetString(response.ToArray());
            }
        }
    }

    private static string LeaseRequestWithOperation(TrackerContext context, string action, string operationId)
    {
        string authority = "localhost:" + context.E2EPort.ToString(CultureInfo.InvariantCulture);
        return RawLauncherHeaders(
            context,
            "POST /api/storage/e2e-system/"
                + action
                + "?session=e2e-session HTTP/1.1\r\nHost: "
                + authority
                + "\r\nOrigin: http://"
                + authority
                + "\r\nX-RAPTOR-Session-Token: "
                + context.E2ESessionToken
                + "\r\nX-RAPTOR-Lease-Session: e2e-session\r\nX-Tracker-Operation-Id: "
                + operationId
                + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
        );
    }

    // A field renewal timed out because its operation receipt waited on the per-system root lock that a long storage
    // operation held on a slow network share. Renewal must answer from the lease alone; acquisition and release keep
    // their operation receipts.
    private static void RunLeaseRequestsWhileRootLockHeld(TrackerContext context)
    {
        var storage = (PortableStorage)
            typeof(TrackerContext)
                .GetField("storage", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(context);
        object rootGate = typeof(PortableStorage)
            .GetMethod("RootLock", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(storage, new object[] { "e2e-system" });
        var rootHeld = new ManualResetEvent(false);
        var releaseRoot = new ManualResetEvent(false);
        var rootThread = new Thread(
            new ThreadStart(
                delegate
                {
                    lock (rootGate)
                    {
                        rootHeld.Set();
                        releaseRoot.WaitOne(30000);
                    }
                }
            )
        );
        string renewId = "6d2f8a10-4c3b-4e7d-9a55-000000000001",
            acquireId = "6d2f8a10-4c3b-4e7d-9a55-000000000002",
            releaseId = "6d2f8a10-4c3b-4e7d-9a55-000000000003",
            renewResponse = null;
        bool leaseAnswered = false;
        var leaseDone = new ManualResetEvent(false);
        var leaseThread = new Thread(
            new ThreadStart(
                delegate
                {
                    try
                    {
                        renewResponse = LeaseRequestWithOperation(context, "lease-renew", renewId);
                    }
                    catch (Exception error)
                    {
                        renewResponse = error.ToString();
                    }
                    finally
                    {
                        leaseDone.Set();
                    }
                }
            )
        );
        rootThread.Start();
        try
        {
            Assert(rootHeld.WaitOne(5000), "The lease test must hold the per-system root lock.");
            leaseThread.Start();
            leaseAnswered = leaseDone.WaitOne(3000);
        }
        finally
        {
            releaseRoot.Set();
            rootThread.Join(10000);
            leaseThread.Join(15000);
        }
        Assert(
            leaseAnswered
                && renewResponse != null
                && renewResponse.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                && renewResponse.Contains("\"renewed\":true"),
            "Lease renewal must answer while a long storage operation holds the per-system root lock. Response: "
                + renewResponse
        );
        Assert(
            storage.ReadOperationReceipt("e2e-system", renewId).Contains("\"completed\":false"),
            "Lease renewal must not write an operation receipt."
        );
        string acquireResponse = LeaseRequestWithOperation(context, "lease-acquire", acquireId);
        Assert(
            acquireResponse.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                && acquireResponse.Contains("\"acquired\":true")
                && storage.ReadOperationReceipt("e2e-system", acquireId).Contains("\"completed\":true"),
            "Lease acquisition must keep its operation receipt. Response: " + acquireResponse
        );
        string releaseResponse = LeaseRequestWithOperation(context, "lease-release", releaseId);
        Assert(
            releaseResponse.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                && releaseResponse.Contains("\"released\":true")
                && storage.ReadOperationReceipt("e2e-system", releaseId).Contains("\"completed\":true"),
            "Lease release must keep its operation receipt. Response: " + releaseResponse
        );
        Assert(
            LeaseRequestWithOperation(context, "lease-acquire", "6d2f8a10-4c3b-4e7d-9a55-000000000004")
                .Contains("\"acquired\":true"),
            "The E2E session should reacquire its lease after the root-lock lease test."
        );
        RunLeaseTimesOverHttp(context, rootGate);
    }

    // The background Full Access check finds a synthetic takeover within one short interval, reports a failed read or a
    // missing fence as unknown rather than lost, and never turns an earlier loss back into unknown.
    private static void RunFullAccessWatch(
        PortableStorage storage,
        string fencePath,
        string goodFence,
        string staleFence,
        Func<string> renew
    )
    {
        Func<string, string, bool> waitFor = (expected, reason) =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 5000)
            {
                string answer = renew();
                if (answer.Contains("\"state\":\"" + expected + "\"") && answer.Contains("\"reason\":" + reason))
                    return true;
                Thread.Sleep(10);
            }
            return false;
        };
        File.WriteAllText(fencePath, goodFence);
        Assert(storage.OwnsLease("e2e-system", "e2e-session"), "Restoring the fence should pass a fresh check.");
        Assert(renew().Contains("\"state\":\"current\""), "A good fresh check clears the reported loss.");
        storage.FullAccessWatchInterval = TimeSpan.FromMilliseconds(50);
        try
        {
            File.WriteAllText(fencePath, staleFence);
            var detection = System.Diagnostics.Stopwatch.StartNew();
            Assert(waitFor("lost", "\"taken-over\""), "The background check must report a takeover as lost.");
            // One 50 ms interval plus scheduling slack on a busy test machine.
            Assert(
                detection.ElapsedMilliseconds < 2000,
                "The background check should report a takeover within about one interval, took "
                    + detection.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)
                    + " ms."
            );

            File.WriteAllText(fencePath, goodFence);
            Assert(waitFor("current", "null"), "The background check reports current once the fence names the lease.");
            File.Move(fencePath, fencePath + ".away");
            try
            {
                Assert(
                    waitFor("unknown", "\"fence-missing\""),
                    "A missing fence is unknown, not lost: File.Exists is also false after a transient share error."
                );
                Assert(
                    !storage.OwnsLease("e2e-system", "e2e-session"),
                    "A missing fence still fails the fresh check before a shared write."
                );
                Assert(
                    renew().Contains("\"state\":\"unknown\""),
                    "The refused fresh check does not report a missing fence as lost."
                );
            }
            finally
            {
                File.Move(fencePath + ".away", fencePath);
            }
            using (new FileStream(fencePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert(
                    waitFor("unknown", "\"unreadable\""),
                    "A fence that cannot be read (here, locked by another process) is unknown, not lost."
                );

            File.WriteAllText(fencePath, staleFence);
            Assert(waitFor("lost", "\"taken-over\""), "The background check reports the second takeover.");
            using (new FileStream(fencePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Thread.Sleep(300);
                string answer = renew();
                Assert(
                    answer.Contains("\"state\":\"lost\"") && answer.Contains("\"lostAtUtc\":\"2"),
                    "A failed read after a loss keeps the loss reported. Response: " + answer
                );
            }
        }
        finally
        {
            storage.FullAccessWatchInterval = PortableStorage.DefaultFullAccessWatchInterval;
            File.WriteAllText(fencePath, goodFence);
        }
        Assert(
            storage.OwnsLease("e2e-system", "e2e-session"),
            "The fence is restored after the background check test."
        );
    }

    // Local first: a Full Rescan reads the system folder but keeps no Sync Index and no retention marker, on the share
    // or locally. Three Full Rescans under a new rule set, snapshotted before the first, leave every System file byte for byte
    // as it was. Only the Sync journal and Storage Transactions folders are excluded; they belong to a later PR.
    private static void RunFullRescanScratchLocal(PortableStorage storage, string root, string performanceCacheRoot)
    {
        string system = Path.Combine(root, "System");
        string[] outOfScope =
        {
            Path.Combine(system, "Sync Journals") + Path.DirectorySeparatorChar,
            Path.Combine(system, "Storage Transactions") + Path.DirectorySeparatorChar,
        };
        Func<Dictionary<string, string>> systemState = () =>
            Directory
                .EnumerateFiles(system, "*", SearchOption.AllDirectories)
                .Where(path => !outOfScope.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                .ToDictionary(
                    path => path,
                    path =>
                        File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture)
                        + ":"
                        + Sha256(File.ReadAllBytes(path)),
                    StringComparer.OrdinalIgnoreCase
                );
        Func<string[]> localScratch = () =>
            !Directory.Exists(performanceCacheRoot)
                ? new string[0]
                : Directory
                    .EnumerateDirectories(performanceCacheRoot, "*", SearchOption.AllDirectories)
                    .Where(directory =>
                        Path.GetFileName(directory).StartsWith("Full Rescan", StringComparison.OrdinalIgnoreCase)
                    )
                    .ToArray();
        Dictionary<string, string> before = systemState();
        string[] scratchBefore = localScratch();
        storage.RunSyncPipeline("mapping-key", "full-rescan-local", true, null, false);
        storage.RunSyncPipeline("mapping-key", "full-rescan-local", true, null, false);
        storage.RunSyncPipeline("mapping-key", "full-rescan-local", true, "GOV", false);
        Dictionary<string, string> after = systemState();
        string[] changed = after
            .Where(pair => !before.ContainsKey(pair.Key) || before[pair.Key] != pair.Value)
            .Select(pair => pair.Key)
            .Concat(before.Keys.Where(key => !after.ContainsKey(key)))
            .ToArray();
        Assert(
            changed.Length == 0,
            "A Full Rescan that finds nothing changed must write nothing in the system folder's System folder: "
                + String.Join("; ", changed)
        );
        Assert(
            !Directory.Exists(Path.Combine(system, "Sync Index"))
                && !File.Exists(Path.Combine(system, "retention-preflight-date.txt"))
                && !Directory.EnumerateFiles(system, ".retention-sweep-*", SearchOption.TopDirectoryOnly).Any(),
            "A Full Rescan keeps no Sync Index or retention marker in the system folder."
        );
        string[] scratchAfter = localScratch();
        Assert(
            scratchBefore.Length == 0 && scratchAfter.Length == 0,
            "A Full Rescan keeps no Sync Index or retention marker in the local performance cache either: "
                + String.Join("; ", scratchAfter)
        );
    }

    // Local first, PR 6: in Full Access, reports and error reports wait in the local copy and Session Commit copies
    // them to the system folder; every step runs again after an interruption without a second copy. The backup
    // snapshot and CSV are written by the Commit itself, so nothing is left for the 30-second timer. Read-Only error
    // reports still go straight to the system folder.
    private static void RunCommitQueueFiles(string parent)
    {
        string shared = Path.Combine(parent, "commit-files-share"),
            cache = Path.Combine(parent, "commit-files", "mappings.json"),
            today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            backup = Path.Combine(shared, "System", "backup"),
            sharedReports = Path.Combine(shared, "System", "Reports"),
            sharedDaily = Path.Combine(shared, "System", "Error Reports", "error-report-" + today + ".txt"),
            reportHash = Sha256(PdfBytes());
        Directory.CreateDirectory(shared);
        Func<string, string, byte[]> envelope = (email, csv) =>
            Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "database", Json.DeserializeObject(Database(email)) },
                        { "csv", csv },
                    }
                )
            );
        Func<string, int> sharedCopies = marker =>
            File.Exists(sharedDaily) ? ErrorReportCopies(File.ReadAllText(sharedDaily, Encoding.UTF8), marker) : 0;
        Func<string> newMarker = () => "ERR-COMMIT-" + Guid.NewGuid().ToString("N");
        using (var storage = new PortableStorage("DOMAIN\\commit-files", cache))
        {
            Assert(
                storage.MapForFullSession("commit-files", shared, "commit-files-session"),
                "The Commit queue tests require an isolated editor lease."
            );
            FieldInfo pendingField = typeof(PortableStorage).GetField(
                "pendingBackups",
                BindingFlags.NonPublic | BindingFlags.Instance
            );
            MethodInfo pendingFiles = typeof(PortableStorage).GetMethod(
                "PendingCommitFileCount",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            Func<int> queuedBackups = () => ((System.Collections.ICollection)pendingField.GetValue(storage)).Count;
            Func<string, string, Dictionary<string, object>> commit = (email, csv) =>
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.PublishWorkspace("commit-files", envelope(email, csv)));
            Func<Dictionary<string, object>, string> warnings = result =>
                String.Join(" | ", ((object[])result["completionErrors"]).Select(item => Convert.ToString(item)));
            string workspace = storage.LocalWorkspacePath("commit-files"),
                localReports = Path.Combine(workspace, "System", "Reports"),
                localErrors = Path.Combine(workspace, "System", "Error Reports"),
                csvPath = Path.Combine(backup, "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv");
            Func<int> waiting = () => (int)pendingFiles.Invoke(null, new object[] { workspace });

            // A records change: the Commit writes its own snapshot and CSV and queues nothing for the timer.
            Dictionary<string, object> first = commit("first@example.mil", "csv,first");
            Assert(
                Directory.EnumerateFiles(backup, "user-tracker-*.json.gz").Count() == 1
                    && File.ReadAllText(csvPath, Encoding.UTF8) == "csv,first"
                    && queuedBackups() == 0
                    && Convert.ToBoolean(first["snapshotCreated"], CultureInfo.InvariantCulture)
                    && !Convert.ToBoolean(first["backupPending"], CultureInfo.InvariantCulture)
                    && warnings(first) == "",
                "Session Commit should write the backup snapshot and CSV itself, leaving nothing for the 30-second timer. Warnings: "
                    + warnings(first)
            );

            // Storing a report, attaching it to a draft and writing an error report touch nothing in the system folder.
            string marker = newMarker();
            ShareTouchProbe.Start();
            string stored = storage.StoreReport("commit-files", "Compliance-Snapshot_COMMIT.pdf", PdfBytes()),
                staged = storage.StageOutlookReportAttachment(
                    "commit-files",
                    "Compliance-Snapshot_COMMIT.pdf",
                    reportHash
                ),
                errorResult = storage.StoreErrorReport(
                    "commit-files",
                    "error-report-" + today + ".txt",
                    "R.A.P.T.O.R. Error Entry\r\nReport ID: " + marker + "\r\nDetails: synthetic commit-queue failure"
                ),
                status = storage.WorkspaceStatus(
                    "commit-files",
                    Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}")
                );
            string[] touches = ShareTouchProbe.Stop(shared);
            Assert(
                touches.Length == 0,
                "Reports, report attachments and Full Access error reports must make no system-folder operation: "
                    + String.Join("; ", touches)
            );
            Assert(
                stored.Contains("\"publishAtCommit\":true")
                    && File.ReadAllBytes(staged).SequenceEqual(PdfBytes())
                    && !File.Exists(Path.Combine(sharedReports, "Compliance-Snapshot_COMMIT.pdf"))
                    && sharedCopies(marker) == 0
                    && errorResult.Contains("Protected Local Copy/System/Error Reports/error-report-" + today + ".txt")
                    && errorResult.Contains("\"publishAtCommit\":true")
                    && status.Contains("\"pendingFileCount\":2")
                    && status.Contains("\"noChanges\":false")
                    && waiting() == 2,
                "The report and error report wait in the local copy; the draft attaches the local copy. Status: "
                    + status
            );
            File.Delete(staged);
            Directory.Delete(Path.GetDirectoryName(staged));

            // A Commit with no record change still copies them, writes no new snapshot and leaves nothing waiting.
            Dictionary<string, object> second = commit("first@example.mil", "csv,first");
            Assert(
                !Convert.ToBoolean(second["noChanges"], CultureInfo.InvariantCulture)
                    && Convert.ToInt32(second["publishedReports"], CultureInfo.InvariantCulture) == 1
                    && Convert.ToInt32(second["publishedErrorReports"], CultureInfo.InvariantCulture) == 1
                    && File.ReadAllBytes(Path.Combine(sharedReports, "Compliance-Snapshot_COMMIT.pdf"))
                        .SequenceEqual(PdfBytes())
                    && File.ReadAllText(
                        Path.Combine(sharedReports, "Compliance-Snapshot_COMMIT.pdf.sha256"),
                        Encoding.ASCII
                    )
                        == reportHash + "  Compliance-Snapshot_COMMIT.pdf\n"
                    && sharedCopies(marker) == 1
                    && waiting() == 0
                    && !Directory.EnumerateFileSystemEntries(localReports).Any()
                    && Directory.EnumerateFiles(backup, "user-tracker-*.json.gz").Count() == 1
                    && Convert.ToString(second["csvSaved"], CultureInfo.InvariantCulture)
                        == File.GetLastWriteTimeUtc(csvPath).ToString("o", CultureInfo.InvariantCulture)
                    && warnings(second) == "",
                "Session Commit should copy waiting reports and error reports even when no record changed. Warnings: "
                    + warnings(second)
            );

            // Interrupted after the SHA-256 file was copied but before the report: the next Commit writes both again, and
            // System/Reports never holds a PDF without the hash it is checked against.
            string resumeMarker = newMarker();
            storage.StoreReport("commit-files", "Compliance-Snapshot_RESUME.pdf", PdfBytes());
            storage.StoreErrorReport("commit-files", "e.txt", "R.A.P.T.O.R. Error Entry\r\nReport ID: " + resumeMarker);
            PortableStorage.FailAfterStageForTests = "commit-report-hash-copied";
            Dictionary<string, object> third = commit("first@example.mil", "csv,first");
            Assert(
                PortableStorage.FailAfterStageForTests == null
                    && !File.Exists(Path.Combine(sharedReports, "Compliance-Snapshot_RESUME.pdf"))
                    && File.Exists(Path.Combine(sharedReports, "Compliance-Snapshot_RESUME.pdf.sha256"))
                    && File.Exists(Path.Combine(localReports, "Compliance-Snapshot_RESUME.pdf"))
                    && warnings(third)
                        .Contains("Compliance-Snapshot_RESUME.pdf: the report was not copied to System/Reports")
                    && sharedCopies(resumeMarker) == 1
                    && waiting() == 1,
                "An interrupted report copy stays in the local copy and is shown as a Commit warning. Warnings: "
                    + warnings(third)
            );

            // Interrupted after an error-report file was appended: the next Commit sees it there and does not add it
            // again, and an entry written meanwhile is appended once.
            string appendedMarker = newMarker(),
                laterMarker = newMarker();
            storage.StoreErrorReport(
                "commit-files",
                "e.txt",
                "R.A.P.T.O.R. Error Entry\r\nReport ID: " + appendedMarker
            );
            PortableStorage.FailAfterStageForTests = "commit-error-report-appended";
            Dictionary<string, object> fourth = commit("first@example.mil", "csv,first");
            Assert(
                File.Exists(Path.Combine(localErrors, "error-report-" + today + ".txt.publishing"))
                    && sharedCopies(appendedMarker) == 1
                    && File.ReadAllBytes(Path.Combine(sharedReports, "Compliance-Snapshot_RESUME.pdf"))
                        .SequenceEqual(PdfBytes())
                    && File.Exists(Path.Combine(sharedReports, "Compliance-Snapshot_RESUME.pdf.sha256"))
                    && !File.Exists(Path.Combine(localReports, "Compliance-Snapshot_RESUME.pdf"))
                    && Convert.ToInt32(fourth["publishedReports"], CultureInfo.InvariantCulture) == 1
                    && warnings(fourth).Contains("stays in the local copy for the next Commit"),
                "An interrupted error-report append is kept for the next Commit. Warnings: " + warnings(fourth)
            );
            storage.StoreErrorReport("commit-files", "e.txt", "R.A.P.T.O.R. Error Entry\r\nReport ID: " + laterMarker);
            Dictionary<string, object> fifth = commit("first@example.mil", "csv,first");
            Assert(
                sharedCopies(appendedMarker) == 1
                    && sharedCopies(laterMarker) == 1
                    && sharedCopies(resumeMarker) == 1
                    && sharedCopies(marker) == 1
                    && Convert.ToInt32(fifth["publishedErrorReports"], CultureInfo.InvariantCulture) == 1
                    && waiting() == 0
                    && !Directory.EnumerateFileSystemEntries(localErrors).Any(),
                "A resumed error-report append must not leave a second copy in the shared daily file."
            );

            // A local report that no longer matches its recorded SHA-256, and one left without its SHA-256 file by an
            // interrupted save, can never be copied: each is moved to System/Reports/Rejected in the local copy, warned
            // about once, and no longer waits, so the next Commit has nothing to do. Nothing is deleted by hand.
            storage.StoreReport("commit-files", "Compliance-Snapshot_CHANGED.pdf", PdfBytes());
            File.WriteAllBytes(
                Path.Combine(localReports, "Compliance-Snapshot_CHANGED.pdf"),
                Encoding.ASCII.GetBytes("%PDF-1.4 changed")
            );
            File.WriteAllBytes(Path.Combine(localReports, "Compliance-Snapshot_NOHASH.pdf"), PdfBytes());
            string rejected = Path.Combine(localReports, "Rejected");
            Dictionary<string, object> sixth = commit("first@example.mil", "csv,first");
            Func<string> cleanStatus = () =>
                storage.WorkspaceStatus(
                    "commit-files",
                    Encoding.UTF8.GetBytes(
                        "{\"stateHash\":\"" + Convert.ToString(first["stateHash"], CultureInfo.InvariantCulture) + "\"}"
                    )
                );
            string afterRejected = cleanStatus();
            Assert(
                !File.Exists(Path.Combine(sharedReports, "Compliance-Snapshot_CHANGED.pdf"))
                    && !File.Exists(Path.Combine(sharedReports, "Compliance-Snapshot_NOHASH.pdf"))
                    && !File.Exists(Path.Combine(sharedReports, "Compliance-Snapshot_NOHASH.pdf.sha256"))
                    && File.Exists(Path.Combine(rejected, "Compliance-Snapshot_CHANGED.pdf"))
                    && File.Exists(Path.Combine(rejected, "Compliance-Snapshot_CHANGED.pdf.sha256"))
                    && File.Exists(Path.Combine(rejected, "Compliance-Snapshot_NOHASH.pdf"))
                    && warnings(sixth).Contains("no longer matches the SHA-256 recorded when it was generated")
                    && warnings(sixth).Contains("has no SHA-256 file")
                    && warnings(sixth).Contains("moved to System/Reports/Rejected/Compliance-Snapshot_CHANGED.pdf")
                    && waiting() == 0
                    && afterRejected.Contains("\"noChanges\":true"),
                "A report that can never be copied must be set aside so it stops waiting. Warnings: "
                    + warnings(sixth)
                    + " Status: "
                    + afterRejected
            );
            Dictionary<string, object> seventh = commit("first@example.mil", "csv,first");
            Assert(
                Convert.ToBoolean(seventh["noChanges"], CultureInfo.InvariantCulture) && warnings(seventh) == "",
                "After a rejected report the next Commit has nothing to do and warns no more. Warnings: "
                    + warnings(seventh)
            );

            // A copy for a system held only briefly goes to its System/Reports straight away and never waits.
            string direct = storage.StoreReportDirect("commit-files", "Compliance-Snapshot_DIRECT.pdf", PdfBytes());
            Assert(
                direct.Contains("\"publishAtCommit\":false")
                    && File.ReadAllBytes(Path.Combine(sharedReports, "Compliance-Snapshot_DIRECT.pdf"))
                        .SequenceEqual(PdfBytes())
                    && File.ReadAllText(
                        Path.Combine(sharedReports, "Compliance-Snapshot_DIRECT.pdf.sha256"),
                        Encoding.ASCII
                    )
                        == reportHash + "  Compliance-Snapshot_DIRECT.pdf\n"
                    && !File.Exists(Path.Combine(localReports, "Compliance-Snapshot_DIRECT.pdf"))
                    && waiting() == 0,
                "A direct report copy should be written to System/Reports at once. Result: " + direct
            );

            // An error about a system held only briefly is written straight away. When that write fails, the entry
            // goes to Error Reports/Fallback, which Commit never copies and the status never counts.
            string directMarker = newMarker(),
                fallbackMarker = newMarker();
            string directResult = storage.StoreErrorReport(
                "commit-files",
                "e.txt",
                "R.A.P.T.O.R. Error Entry\r\nReport ID: " + directMarker,
                true
            );
            PortableStorage.ErrorReportStreamForTests = (path, stream) =>
                String.Equals(Path.GetFullPath(path), Path.GetFullPath(sharedDaily), StringComparison.OrdinalIgnoreCase)
                    ? new FailingErrorReportStream(stream, false, null)
                    : stream;
            string fallbackResult;
            try
            {
                fallbackResult = storage.StoreErrorReport(
                    "commit-files",
                    "e.txt",
                    "R.A.P.T.O.R. Error Entry\r\nReport ID: " + fallbackMarker,
                    true
                );
            }
            finally
            {
                PortableStorage.ErrorReportStreamForTests = null;
            }
            string afterFallback = cleanStatus();
            Assert(
                sharedCopies(directMarker) == 1
                    && directResult.Contains("\"localFallback\":false")
                    && !directResult.Contains("publishAtCommit")
                    && sharedCopies(fallbackMarker) == 0
                    && fallbackResult.Contains("Protected Local Copy/System/Error Reports/Fallback/error-report-")
                    && File.ReadAllText(
                            Path.Combine(localErrors, "Fallback", "error-report-" + today + ".txt"),
                            Encoding.UTF8
                        )
                        .Contains(fallbackMarker)
                    && waiting() == 0
                    && afterFallback.Contains("\"noChanges\":true"),
                "A fallback entry must never wait for Commit. Result: " + fallbackResult + " Status: " + afterFallback
            );
            Dictionary<string, object> eighth = commit("first@example.mil", "csv,first");
            Assert(
                Convert.ToBoolean(eighth["noChanges"], CultureInfo.InvariantCulture)
                    && sharedCopies(fallbackMarker) == 0,
                "Commit must not publish a fallback entry, which may duplicate one in the shared daily file."
            );

            // A queued entry that would push the shared daily file past its size limit goes to a numbered overflow
            // file, so it never stays waiting.
            byte[] dailyBefore = File.ReadAllBytes(sharedDaily);
            string overflow = Path.Combine(shared, "System", "Error Reports", "error-report-" + today + "-2.txt"),
                overflowMarker = newMarker();
            using (var full = new FileStream(sharedDaily, FileMode.Open, FileAccess.Write))
                full.SetLength(100L * 1024 * 1024 - 16);
            storage.StoreErrorReport(
                "commit-files",
                "e.txt",
                "R.A.P.T.O.R. Error Entry\r\nReport ID: " + overflowMarker
            );
            Dictionary<string, object> ninth = commit("first@example.mil", "csv,first");
            bool overflowed =
                File.Exists(overflow)
                && ErrorReportCopies(File.ReadAllText(overflow, Encoding.UTF8), overflowMarker) == 1
                && new FileInfo(sharedDaily).Length == 100L * 1024 * 1024 - 16
                && Convert.ToInt32(ninth["publishedErrorReports"], CultureInfo.InvariantCulture) == 1
                && waiting() == 0
                && warnings(ninth) == "";
            File.WriteAllBytes(sharedDaily, dailyBefore);
            File.Delete(overflow);
            Assert(
                overflowed,
                "A full shared daily file must not hold a queued entry back. Warnings: " + warnings(ninth)
            );

            // A backup that cannot be written never fails the Commit: it is a warning and is retried at logoff.
            PortableStorage.FailAfterStageForTests = "commit-backup";
            Dictionary<string, object> failed = commit("second@example.mil", "csv,second");
            Assert(
                PortableStorage.FailAfterStageForTests == null
                    && storage.ReadManifest("commit-files").Contains("second@example.mil")
                    && Convert.ToBoolean(failed["backupPending"], CultureInfo.InvariantCulture)
                    && warnings(failed).Contains("backup snapshot or daily CSV could not be written")
                    && queuedBackups() == 1
                    && File.ReadAllText(csvPath, Encoding.UTF8) == "csv,first",
                "A failed Commit backup is a warning and is queued for the retry. Warnings: " + warnings(failed)
            );
            storage.FinalizePendingBackups();
            Assert(
                queuedBackups() == 0 && File.ReadAllText(csvPath, Encoding.UTF8) == "csv,second",
                "The queued backup is written at logoff."
            );
        }

        // Read-Only holds no lease: its error report goes straight to the system folder, as before.
        string readOnlyMarker = newMarker();
        using (
            var readOnly = new PortableStorage(
                "DOMAIN\\commit-files-ro",
                Path.Combine(parent, "commit-files-ro", "mappings.json")
            )
        )
        {
            readOnly.Map("commit-files-ro", shared);
            string result = readOnly.StoreErrorReport(
                "commit-files-ro",
                "e.txt",
                "R.A.P.T.O.R. Error Entry\r\nReport ID: " + readOnlyMarker
            );
            Assert(
                sharedCopies(readOnlyMarker) == 1
                    && result.Contains("\"localFallback\":false")
                    && !result.Contains("publishAtCommit"),
                "A Read-Only error report should still be written to the system folder straight away. Result: " + result
            );
        }
    }

    // Local first: the Document Renamer queue is saved, read and cleared in the protected local copy only. The system
    // folder's copy left by an older version is never read, rewritten or deleted.
    private static void RunRenamerQueueLocal(PortableStorage storage, string root)
    {
        string sharedQueue = Path.Combine(root, "System", "tracker-document-renamer-queue.json"),
            sharedBefore = File.Exists(sharedQueue) ? File.ReadAllText(sharedQueue) : null,
            localQueue = Path.Combine(
                storage.LocalWorkspacePath("mapping-key"),
                "System",
                "document-renamer-queue.json.dpapi"
            ),
            queueText = "{\"version\":1,\"items\":[],\"marker\":\"synthetic-local-queue\"}";
        ShareTouchProbe.Start();
        storage.SaveRenamerQueue("mapping-key", Encoding.UTF8.GetBytes(queueText));
        string read = storage.ReadRenamerQueue("mapping-key");
        string[] touches = ShareTouchProbe.Stop(root);
        Assert(
            read.Contains("synthetic-local-queue")
                && File.Exists(localQueue)
                && !File.ReadAllText(localQueue).Contains("synthetic-local-queue")
                && (sharedBefore == null ? !File.Exists(sharedQueue) : File.ReadAllText(sharedQueue) == sharedBefore)
                && !storage.Scan("mapping-key", "legacy", true).Contains("renamer-queue"),
            "The renamer queue should round-trip in the protected local copy, leave the system folder alone and stay out of evidence scans."
        );
        Assert(
            touches.Length == 0,
            "Saving and reading the renamer queue must make no system-folder operation: " + String.Join("; ", touches)
        );
        ShareTouchProbe.Start();
        storage.ClearRenamerQueue("mapping-key");
        storage.ClearRenamerQueue("mapping-key");
        touches = ShareTouchProbe.Stop(root);
        Assert(
            storage.ReadRenamerQueue("mapping-key") == "null"
                && !File.Exists(localQueue)
                && touches.Length == 0
                && (sharedBefore == null ? !File.Exists(sharedQueue) : File.ReadAllText(sharedQueue) == sharedBefore),
            "Clearing the renamer queue is idempotent and local only. Touches: " + String.Join("; ", touches)
        );
    }

    // Local-first: a request that writes only the local copy makes no system-folder operation at any time, even after
    // a takeover; a changed fence still stops every request that writes the system folder, Session Commit included;
    // and compressing a file that is only in the system folder is refused without touching the share.
    private static void RunLocalFirstShareTouches(string parent)
    {
        string root = Path.Combine(parent, "share-touch-e2e"),
            mapped = Path.Combine(root, "mapped");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            var storage = (PortableStorage)
                typeof(TrackerContext)
                    .GetField("storage", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(context);
            Func<string, byte[]> recordsSave = email =>
                Encoding.UTF8.GetBytes("{\"database\":" + Database(email) + ",\"csv\":\"share touch\"}");
            Func<string, byte[], string> post = (action, body) =>
                RawLauncherRequest(context, "POST", "/api/storage/e2e-system/" + action, body, true, true);
            string first = post("state-commit", recordsSave("first@example.mil"));
            Assert(
                first.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "The first local records save should succeed. Response: " + first
            );
            // Every request that writes only the local copy, with no time limit since any fence check.
            Func<string[]> localOnlyRequests = () =>
            {
                string syncJob =
                    "{\"version\":1,\"systemId\":\"e2e-system\",\"runId\":\"11111111-1111-4111-8111-111111111111\",\"mode\":\"Daily Sync\",\"scope\":\"Entire System\",\"stage\":\"Discovery\",\"startedAtUtc\":\"2026-12-16T12:00:00.000Z\",\"updatedAtUtc\":\"2026-12-16T12:01:00.000Z\",\"processed\":1,\"total\":2,\"message\":\"Synthetic.\",\"recoverable\":true}";
                return new[]
                {
                    post("state-commit", recordsSave("local-" + Guid.NewGuid().ToString("N") + "@example.mil")),
                    post("workspace-status", Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}")),
                    post("sync-job", Encoding.UTF8.GetBytes(syncJob)),
                    RawLauncherRequest(context, "DELETE", "/api/storage/e2e-system/sync-job", null, true, true),
                    post(
                        "last-results",
                        Encoding.UTF8.GetBytes(
                            "{\"version\":1,\"kind\":\"reconciliation\",\"systemId\":\"logical-id\",\"savedAtUtc\":\"2026-12-16T12:00:00.000Z\",\"savedBy\":\"E2E\",\"scanned\":1,\"issues\":[]}"
                        )
                    ),
                    RawLauncherRequest(
                        context,
                        "DELETE",
                        "/api/storage/e2e-system/last-results?kind=reconciliation",
                        null,
                        true,
                        true
                    ),
                    post("organizations?name=GOV", null),
                    post("renamer-queue", Encoding.UTF8.GetBytes("{\"version\":1,\"items\":[]}")),
                    RawLauncherRequest(context, "GET", "/api/storage/e2e-system/renamer-queue", null, true, true),
                    RawLauncherRequest(context, "DELETE", "/api/storage/e2e-system/renamer-queue", null, true, true),
                    post("report?filename=Compliance-Snapshot_E2E.pdf", PdfBytes()),
                };
            };
            ShareTouchProbe.Start();
            string[] localAnswers = localOnlyRequests();
            string[] touches = ShareTouchProbe.Stop(mapped);
            Assert(
                localAnswers.All(answer => answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)),
                "Every local-only request should succeed. Responses: " + String.Join(" / ", localAnswers)
            );
            Assert(
                touches.Length == 0,
                "A request that writes only the local copy must make no system-folder operation, not even a fence read: "
                    + String.Join("; ", touches)
            );
            Assert(
                new[]
                {
                    "state-commit|POST",
                    "evidence|POST",
                    "evidence-pdf|POST",
                    "workspace-status|POST",
                    "sync-job|POST",
                    "sync-job|DELETE",
                    "last-results|POST",
                    "last-results|DELETE",
                    "organizations|POST",
                    "renamer-queue|POST",
                    "renamer-queue|GET",
                    "renamer-queue|DELETE",
                    "report|POST",
                    "saar-copy|POST",
                }.All(item => !LauncherPolicy.LeaseCheckReadsFence(item.Split('|')[0], item.Split('|')[1]))
                    && new[]
                    {
                        "workspace-publish",
                        "restore",
                        "saar-form",
                        "archive",
                        "compress",
                        "relabel-user-evidence",
                        "report-direct",
                    }.All(action => LauncherPolicy.LeaseCheckReadsFence(action, "POST"))
                    && LauncherPolicy.LeaseCheckReadsFence("state-commit", "GET"),
                "Only requests that write nothing but the local copy skip the fence read."
            );
            Assert(
                new[] { "GET", "POST", "DELETE" }.All(method =>
                    LauncherPolicy.StorageActionRequiresLease("renamer-queue", method)
                    && !LauncherPolicy.ReadOnlyStorageActionAllowed("renamer-queue", method)
                ),
                "The Document Renamer queue stays a Full Access action; Read-Only gains nothing."
            );

            // Another session takes the fence (a synthetic newer generation) while this one still holds its lock.
            string fencePath = Path.Combine(mapped, "System", "exclusive-editor-fence.json"),
                goodFence = File.ReadAllText(fencePath),
                staleFence =
                    "{\"version\":1,\"generation\":999,\"sessionId\":\"other-session\",\"actor\":\"RAPTOR\\\\Other\",\"computer\":\"SYNTHETIC\",\"createdAtUtc\":\"2026-12-16T00:00:00.0000000Z\"}";
            Action takeOverAfterGoodCheck = () =>
            {
                File.WriteAllText(fencePath, goodFence);
                Assert(
                    storage.OwnsLease("e2e-system", "e2e-session"),
                    "Restoring the fence should pass a fresh check."
                );
                File.WriteAllText(fencePath, staleFence);
            };
            // Each request that writes the system folder reads the fence again, end to end, even right after a good check.
            foreach (string action in new[] { "archive", "report-direct", "restore", "saar-form" })
            {
                takeOverAfterGoodCheck();
                ShareTouchProbe.Start();
                // Archive and restore take their arguments in the query and accept no body.
                bool takesBody = LauncherPolicy.RequestBodyLimit("/api/storage/e2e-system/" + action, "POST") > 0;
                string refused = post(action, takesBody ? Encoding.UTF8.GetBytes("{}") : null);
                touches = ShareTouchProbe.Stop(mapped);
                Assert(
                    refused.StartsWith("HTTP/1.1 403", StringComparison.Ordinal)
                        && refused.Contains("Full Access lease")
                        && touches.Any(item => item.StartsWith("fence-read ", StringComparison.Ordinal)),
                    action + " must read the fence again and refuse a stale one. Response: " + refused
                );
            }
            takeOverAfterGoodCheck();
            ShareTouchProbe.Start();
            localAnswers = localOnlyRequests();
            touches = ShareTouchProbe.Stop(mapped);
            Assert(
                localAnswers.All(answer => answer.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                    && touches.Length == 0,
                "After a takeover, local-only requests still go to the local copy without a fence read. Responses: "
                    + String.Join(" / ", localAnswers)
                    + " Touches: "
                    + String.Join("; ", touches)
            );
            ShareTouchProbe.Start();
            string publish = post("workspace-publish", Encoding.UTF8.GetBytes("{}"));
            touches = ShareTouchProbe.Stop(mapped);
            Assert(
                publish.StartsWith("HTTP/1.1 403", StringComparison.Ordinal)
                    && publish.Contains("Full Access lease")
                    && touches.Any(item => item.StartsWith("fence-read ", StringComparison.Ordinal)),
                "Session Commit must read the fence again and refuse a stale one. Response: "
                    + publish
                    + " Touches: "
                    + String.Join("; ", touches)
            );
            Assert(
                post("state-commit", recordsSave("fourth@example.mil"))
                    .StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "A refused Commit does not stop local saves; they only touch the local copy."
            );
            Func<string> renew = () =>
                RawLauncherRequest(
                    context,
                    "POST",
                    "/api/storage/e2e-system/lease-renew?session=e2e-session",
                    null,
                    true,
                    true
                );
            string lostAnswer = renew();
            Assert(
                lostAnswer.Contains("\"renewed\":true")
                    && lostAnswer.Contains("\"state\":\"lost\"")
                    && lostAnswer.Contains("\"reason\":\"taken-over\""),
                "The refused Commit's fresh check reports the loss on the lease heartbeat. Response: " + lostAnswer
            );

            RunFullAccessWatch(storage, fencePath, goodFence, staleFence, renew);
        }
        finally
        {
            context.StopE2E();
        }

        string shared = Path.Combine(parent, "share-touch-compress"),
            cache = Path.Combine(parent, "share-touch-compress-cache", "mappings.json");
        Directory.CreateDirectory(Path.Combine(shared, "Organizations", "GOV"));
        File.WriteAllText(Path.Combine(shared, "Organizations", "GOV", "Shared_Only_SAAR.pdf"), "%PDF-1.4 synthetic");
        using (var storage = new PortableStorage("DOMAIN\\share-touch", cache))
        {
            storage.Map("share-touch", shared);
            storage.LocalWorkspacePath("share-touch");
            bool refused = false;
            ShareTouchProbe.Start();
            try
            {
                storage.CompressEvidence("share-touch", "Organizations/GOV/Shared_Only_SAAR.pdf");
            }
            catch (InvalidOperationException error)
            {
                refused = error.Message.Contains("compressed only in the protected local copy");
            }
            string[] touches = ShareTouchProbe.Stop(shared);
            Assert(refused, "Compression must refuse a PDF that exists only in the system folder.");
            Assert(
                touches.Length == 0,
                "Refusing to compress a system-folder PDF must not touch the share: " + String.Join("; ", touches)
            );
        }

        // A records save into a local copy that was never initialized only checks whether the system folder has
        // records; it creates no folder there.
        string fresh = Path.Combine(parent, "share-touch-uninitialized");
        Directory.CreateDirectory(fresh);
        using (
            var storage = new PortableStorage(
                "DOMAIN\\share-touch",
                Path.Combine(parent, "share-touch-uninitialized-cache", "mappings.json")
            )
        )
        {
            storage.Map("share-fresh", fresh);
            ShareTouchProbe.Start();
            storage.SaveSystemState(
                "share-fresh",
                Encoding.UTF8.GetBytes("{\"database\":" + Database("fresh@example.mil") + ",\"csv\":\"fresh\"}")
            );
            string[] created = ShareTouchProbe
                .Stop(fresh)
                .Where(item => item.StartsWith("create-directory ", StringComparison.Ordinal))
                .ToArray();
            Assert(
                created.Length == 0,
                "A first local records save must not create folders in the system folder: " + String.Join("; ", created)
            );

            // A remembered support folder that disappears inside the 60-second window is created again.
            MethodInfo recover = typeof(PortableStorage).GetMethod(
                "RecoverTransactions",
                BindingFlags.NonPublic | BindingFlags.Instance
            );
            string transactions = Path.Combine(fresh, "System", "Storage Transactions");
            recover.Invoke(storage, new object[] { fresh });
            Directory.Delete(transactions, true);
            try
            {
                recover.Invoke(storage, new object[] { fresh });
            }
            catch (TargetInvocationException error)
            {
                throw new InvalidOperationException(
                    "Transaction recovery must recreate a support folder deleted inside the 60-second window: "
                        + error.InnerException.Message
                );
            }
            Assert(Directory.Exists(transactions), "Transaction recovery should recreate its folder.");
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            bool missingReported = false;
            try
            {
                typeof(PortableStorage)
                    .GetMethod("AcquireAuditFileLock", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new object[] { Path.Combine(fresh, "System", "Missing Audit Logs") });
            }
            catch (TargetInvocationException error)
            {
                missingReported = error.InnerException is DirectoryNotFoundException;
            }
            Assert(
                missingReported && stopwatch.Elapsed < TimeSpan.FromSeconds(5),
                "A missing audit folder must be reported at once, so it can be recreated, not as a busy audit chain."
            );
        }
    }

    private static void RunLauncherE2E(string parent)
    {
        string root = Path.Combine(parent, "launcher-e2e");
        Directory.CreateDirectory(root);
        var context = new TrackerContext(root);
        try
        {
            string authenticated = RawLauncherRequest(context, "GET", "/api/session-user", null, true, true);
            Assert(
                authenticated.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && authenticated.Contains("RAPTOR\\\\E2E")
                    && authenticated.Contains("\"profileRequired\":true"),
                "The real launcher listener should authenticate, expose the verified Windows ID, and require a missing per-user full-name profile."
            );
            Assert(
                RawLauncherRequest(context, "GET", "/api/session-user", null, false, true)
                    .StartsWith("HTTP/1.1 401", StringComparison.Ordinal),
                "The launcher must reject an API request without its ephemeral session token."
            );
            Assert(
                RawLauncherRequest(context, "POST", "/api/activity", null, true, false)
                    .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
                "The launcher must reject a state-changing request from a foreign Origin."
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "POST",
                        "/api/storage/e2e-system/manifest",
                        Encoding.UTF8.GetBytes("{}"),
                        true,
                        true,
                        null,
                        "wrong-session"
                    )
                    .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
                "A mutation must reject a lease owned by another session before parsing its body."
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "GET",
                        "/api/storage/e2e-system/scan?rules=e2e&full=1&legacy=1",
                        null,
                        true,
                        true,
                        null,
                        null
                    )
                    .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
                "A state-changing GET action must also require the exclusive lease."
            );
            Assert(
                RawLauncherRequest(context, "POST", "/api/storage/e2e-system/audit", null, true, true, 8193)
                    .StartsWith("HTTP/1.1 413", StringComparison.Ordinal),
                "The launcher must reject an audit body above its endpoint-specific limit before reading it."
            );
            string authority = "localhost:" + context.E2EPort.ToString(CultureInfo.InvariantCulture),
                origin = "http://" + authority,
                token = context.E2ESessionToken;
            Assert(
                RawLauncherHeaders(
                        context,
                        "POST /api/activity HTTP/1.1\r\nHost: "
                            + authority
                            + "\r\nOrigin: "
                            + origin
                            + "\r\nX-RAPTOR-Session-Token: "
                            + token
                            + "\r\nTransfer-Encoding: chunked\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    )
                    .StartsWith("HTTP/1.1 400", StringComparison.Ordinal),
                "Chunked request framing must be rejected at the trust boundary."
            );
            Assert(
                RawLauncherHeaders(
                        context,
                        "POST /api/activity HTTP/1.1\r\nHost: "
                            + authority
                            + "\r\nOrigin: "
                            + origin
                            + "\r\nX-RAPTOR-Session-Token: "
                            + token
                            + "\r\nContent-Length: 0\r\nContent-Length: 1\r\nConnection: close\r\n\r\n"
                    )
                    .StartsWith("HTTP/1.1 400", StringComparison.Ordinal),
                "Conflicting Content-Length headers must be rejected."
            );
            Assert(
                RawLauncherHeaders(
                        context,
                        "PATCH /api/activity HTTP/1.1\r\nHost: " + authority + "\r\nConnection: close\r\n\r\n"
                    )
                    .StartsWith("HTTP/1.1 405", StringComparison.Ordinal),
                "Unsupported HTTP methods must fail closed."
            );
            for (int attempt = 0; attempt < 40; attempt++)
            {
                string fuzzPath =
                    "/api/unknown-"
                    + attempt.ToString(CultureInfo.InvariantCulture)
                    + "?value="
                    + new string('x', attempt % 17);
                Assert(
                    RawLauncherRequest(context, "GET", fuzzPath, null, false, true)
                        .StartsWith("HTTP/1.1 401", StringComparison.Ordinal),
                    "Every randomized API path must authenticate before routing."
                );
            }
            string auditWrite = RawLauncherRequest(
                context,
                "POST",
                "/api/storage/e2e-system/audit",
                Encoding.UTF8.GetBytes("LAUNCHER E2E AUDIT"),
                true,
                true
            );
            Assert(
                auditWrite.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "The launcher should route an allowed bounded audit write through the storage layer. Response: "
                    + auditWrite
            );
            string operators = RawLauncherRequest(
                context,
                "GET",
                "/api/storage/e2e-system/operators",
                null,
                true,
                true,
                null,
                null
            );
            Assert(
                operators.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && operators.Contains("RAPTOR\\\\E2E")
                    && operators.Contains("\"fullName\":\"\""),
                "The authenticated operator directory should derive legacy Windows aliases from the verified audit chain without inventing a full name."
            );
            string lastLogon = RawLauncherRequest(
                context,
                "GET",
                "/api/storage/e2e-system/last-logon",
                null,
                true,
                true,
                null,
                null
            );
            Assert(
                lastLogon.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && lastLogon.Contains("\"available\":false"),
                "The authenticated read-only prior-logon endpoint should remain available before a first session start is recorded."
            );
            string lastResultsRead = RawLauncherRequest(
                context,
                "GET",
                "/api/storage/e2e-system/last-results",
                null,
                true,
                true
            );
            Assert(
                lastResultsRead.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && lastResultsRead.Contains("\"sync\":null"),
                "Reading saved results through the real router must not require a kind. Response: " + lastResultsRead
            );
            string lastResultsSave = RawLauncherRequest(
                context,
                "POST",
                "/api/storage/e2e-system/last-results",
                Encoding.UTF8.GetBytes(
                    "{\"version\":1,\"kind\":\"reconciliation\",\"systemId\":\"logical-id\",\"savedAtUtc\":\"2026-11-25T12:00:00.000Z\",\"savedBy\":\"E2E\",\"scanned\":1,\"issues\":[]}"
                ),
                true,
                true
            );
            Assert(
                lastResultsSave.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && lastResultsSave.Contains("\"saved\":true"),
                "Saving a result through the real router must not require a kind query value. Response: "
                    + lastResultsSave
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "DELETE",
                        "/api/storage/e2e-system/last-results?kind=reconciliation",
                        null,
                        true,
                        true
                    )
                    .StartsWith("HTTP/1.1 200", StringComparison.Ordinal)
                    && RawLauncherRequest(context, "GET", "/api/storage/e2e-system/last-results", null, true, true)
                        .Contains("\"reconciliation\":null"),
                "Clearing a saved result through the real router must remove it."
            );
            PortableStorage.FailAfterStageForTests = "scan-start";
            string failed = RawLauncherRequest(
                context,
                "GET",
                "/api/storage/e2e-system/scan?rules=e2e&full=1&legacy=1",
                null,
                true,
                true
            );
            Assert(
                failed.StartsWith("HTTP/1.1 400", StringComparison.Ordinal) && failed.Contains("Injected interruption"),
                "The launcher E2E test should surface an injected storage failure without terminating the listener."
            );
            Assert(
                RawLauncherRequest(context, "GET", "/api/storage/e2e-system/organizations", null, true, true)
                    .StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "The launcher must remain usable after an injected storage failure."
            );
            foreach (string retired in new[] { "audit-verify", "workspace", "archive-locations?organization=GOV" })
                Assert(
                    RawLauncherRequest(context, "GET", "/api/storage/e2e-system/" + retired, null, true, true)
                        .StartsWith("HTTP/1.1 404", StringComparison.Ordinal),
                    "The launcher must not answer the retired " + retired + " request."
                );
            var scanEntered = new ManualResetEvent(false);
            var allowScan = new ManualResetEvent(false);
            var scanFinished = new ManualResetEvent(false);
            var releaseFinished = new ManualResetEvent(false);
            string blockedScanResponse = null,
                deferredReleaseResponse = null;
            int blockedEnumeration = 0;
            Thread blockedScan = null,
                deferredRelease = null;
            bool entered = false,
                releasedEarly = false;
            try
            {
                PortableStorage.DirectoryEnumerationForTests = delegate(string ignored)
                {
                    if (Interlocked.CompareExchange(ref blockedEnumeration, 1, 0) == 0)
                    {
                        scanEntered.Set();
                        allowScan.WaitOne(10000);
                    }
                };
                blockedScan = new Thread(
                    new ThreadStart(
                        delegate
                        {
                            try
                            {
                                blockedScanResponse = RawLauncherRequest(
                                    context,
                                    "GET",
                                    "/api/storage/e2e-system/scan?rules=lease-race&full=1&legacy=1",
                                    null,
                                    true,
                                    true
                                );
                            }
                            catch (Exception error)
                            {
                                blockedScanResponse = error.ToString();
                            }
                            finally
                            {
                                scanFinished.Set();
                            }
                        }
                    )
                );
                blockedScan.Start();
                entered = scanEntered.WaitOne(5000);
                if (entered)
                {
                    deferredRelease = new Thread(
                        new ThreadStart(
                            delegate
                            {
                                try
                                {
                                    deferredReleaseResponse = RawLauncherRequest(
                                        context,
                                        "POST",
                                        "/api/storage/e2e-system/lease-release?session=e2e-session",
                                        null,
                                        true,
                                        true
                                    );
                                }
                                catch (Exception error)
                                {
                                    deferredReleaseResponse = error.ToString();
                                }
                                finally
                                {
                                    releaseFinished.Set();
                                }
                            }
                        )
                    );
                    deferredRelease.Start();
                    releasedEarly = releaseFinished.WaitOne(250);
                }
            }
            finally
            {
                allowScan.Set();
                if (blockedScan != null)
                    blockedScan.Join(10000);
                if (deferredRelease != null)
                    deferredRelease.Join(10000);
                PortableStorage.DirectoryEnumerationForTests = null;
            }
            Assert(entered, "The lease-release concurrency test must hold an active serialized storage operation.");
            Assert(
                !releasedEarly && scanFinished.WaitOne(0) && releaseFinished.WaitOne(0),
                "Lease release must remain deferred until the active per-system storage operation completes."
            );
            Assert(
                blockedScanResponse != null && blockedScanResponse.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "The active storage operation should complete before deferred lease release. Response: "
                    + blockedScanResponse
            );
            Assert(
                deferredReleaseResponse != null
                    && deferredReleaseResponse.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "Deferred lease release should complete after the active storage operation. Response: "
                    + deferredReleaseResponse
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "POST",
                        "/api/storage/e2e-system/manifest",
                        Encoding.UTF8.GetBytes("{}"),
                        true,
                        true
                    )
                    .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
                "A mutation must fail after the deferred release actually drops the lease."
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "POST",
                        "/api/storage/e2e-system/lease-acquire?session=e2e-session",
                        null,
                        true,
                        true
                    )
                    .Contains("\"acquired\":true"),
                "The E2E session should reacquire its lease after the deferral test."
            );
            RunLeaseRequestsWhileRootLockHeld(context);
            Assert(
                RawLauncherRequest(context, "POST", "/api/session-downgrade", null, true, true)
                    .StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "The authorization state model should allow an explicit downgrade to Read-Only."
            );
            Assert(
                RawLauncherRequest(context, "GET", "/api/storage/e2e-system/manifest", null, true, true)
                    .StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                "Read-Only must retain allowed manifest lookup."
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "GET",
                        "/api/storage/e2e-system/scan?rules=e2e&full=1&legacy=1",
                        null,
                        true,
                        true
                    )
                    .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
                "Read-Only must reject Sync after downgrade."
            );
            Assert(
                RawLauncherRequest(
                        context,
                        "POST",
                        "/api/storage/e2e-system/manifest",
                        Encoding.UTF8.GetBytes("{}"),
                        true,
                        true
                    )
                    .StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
                "Read-Only must reject manifest mutation after downgrade."
            );
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
            context.StopE2E();
        }
    }

    private static Dictionary<string, object> ItemNamed(object[] items, string name)
    {
        Dictionary<string, object> result = items
            .Cast<Dictionary<string, object>>()
            .FirstOrDefault(item => String.Equals(Convert.ToString(item["name"]), name, StringComparison.Ordinal));
        Assert(
            result != null,
            "Expected scan item was not returned: "
                + name
                + ". Returned: "
                + String.Join(
                    ", ",
                    items.Cast<Dictionary<string, object>>().Select(item => Convert.ToString(item["name"])).Take(20)
                )
        );
        return result;
    }

    private static byte[] PdfBytes()
    {
        return Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
    }

    private static byte[] EncryptedPdfBytes()
    {
        return Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<< /Encrypt 2 0 R >>\nendobj\ntrailer\n<<>>\n%%EOF\n");
    }

    private static string Sha256(byte[] bytes)
    {
        using (var hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    private static bool IsSha256(string value)
    {
        return !String.IsNullOrWhiteSpace(value)
            && value.Length == 64
            && value.All(character =>
                (character >= '0' && character <= '9')
                || (character >= 'a' && character <= 'f')
                || (character >= 'A' && character <= 'F')
            );
    }

    private static byte[] EvidenceZip(string entryName, byte[] contents)
    {
        using (var memory = new MemoryStream())
        {
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
            {
                ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                using (Stream output = entry.Open())
                    output.Write(contents, 0, contents.Length);
            }
            return memory.ToArray();
        }
    }

    private static string Database(string email)
    {
        var system = new Dictionary<string, object>
        {
            { "id", "system-1" },
            { "name", "Test System" },
            { "type", "Administrative" },
            { "organization", "GOV" },
            { "archived", false },
        };
        var user = new Dictionary<string, object>
        {
            { "id", "user-1" },
            { "systemId", "system-1" },
            { "organization", "GOV" },
            { "last", "Shaw" },
            { "first", "Vivian" },
            { "middle", "" },
            { "email", email },
            { "disabled", false },
            { "roles", new object[] { "General" } },
            { "privilegedUsernames", new object[0] },
            { "privilegedTypes", new object[0] },
            { "artifacts", new object[0] },
            { "changes", new object[0] },
        };
        return Json.Serialize(
            new Dictionary<string, object>
            {
                { "version", 2 },
                { "updated", DateTime.UtcNow.ToString("o") },
                { "systems", new object[] { system } },
                { "users", new object[] { user } },
            }
        );
    }

    private static string DatabaseWithContacts(string email, object[] contacts)
    {
        Dictionary<string, object> database = (Dictionary<string, object>)Json.DeserializeObject(Database(email));
        ((Dictionary<string, object>)((object[])database["systems"])[0])["organizationContacts"] = contacts;
        return Json.Serialize(database);
    }

    private static string DatabaseWithPendingMoves(string email, object[] moves)
    {
        Dictionary<string, object> database = (Dictionary<string, object>)Json.DeserializeObject(Database(email));
        ((Dictionary<string, object>)((object[])database["systems"])[0])["pendingEvidenceMoves"] = moves;
        return Json.Serialize(database);
    }

    private static string DatabaseWithTimeZone(string email, string timeZone)
    {
        Dictionary<string, object> database = (Dictionary<string, object>)Json.DeserializeObject(Database(email));
        ((Dictionary<string, object>)((object[])database["systems"])[0])["timeZone"] = timeZone;
        return Json.Serialize(database);
    }

    private static string DatabaseWithAccountStatus(
        string email,
        object status,
        bool disabled,
        int version,
        string minimumApplicationVersion
    )
    {
        Dictionary<string, object> database =
            (Dictionary<string, object>)Json.DeserializeObject(DatabaseWithTimeZone(email, "America/Denver"));
        Dictionary<string, object> user = (Dictionary<string, object>)((object[])database["users"])[0];
        user["accountStatus"] = status;
        user["disabled"] = disabled;
        if (version != 2)
        {
            database["version"] = version;
            database["recognitionAliases"] = new object[0];
            database["minimumApplicationVersion"] = minimumApplicationVersion;
            database["lastWriterVersion"] = "1.0.0";
        }
        return Json.Serialize(database);
    }

    private static string DatabaseWithLegacyChangeArrays(string email)
    {
        Dictionary<string, object> database = (Dictionary<string, object>)Json.DeserializeObject(Database(email));
        Dictionary<string, object> user = (Dictionary<string, object>)((object[])database["users"])[0];
        user["changes"] = new object[]
        {
            new Dictionary<string, object>
            {
                { "timestamp", "2026-01-01T00:00:00.000Z" },
                { "actor", "DOMAIN\\legacy" },
                { "action", "Legacy update" },
                { "description", "Created before change-history arrays were persisted." },
            },
        };
        return Json.Serialize(database);
    }

    private static string MultiOrganizationDatabase(string changedLmEmail = null)
    {
        var system = new Dictionary<string, object>
        {
            { "id", "system-1" },
            { "name", "Test System" },
            { "type", "Administrative" },
            { "organization", "GOV" },
            { "archived", false },
        };
        string[] organizations = { "GOV", "LM", "GOV", "NGC", "LM" };
        object[] users = organizations
            .Select(
                (organization, index) =>
                    (object)
                        new Dictionary<string, object>
                        {
                            { "id", "ordered-user-" + index.ToString(CultureInfo.InvariantCulture) },
                            { "systemId", "system-1" },
                            { "organization", organization },
                            { "last", "Ordered" + index.ToString(CultureInfo.InvariantCulture) },
                            { "first", "User" },
                            { "middle", "" },
                            {
                                "email",
                                index == 1 && !String.IsNullOrWhiteSpace(changedLmEmail)
                                    ? changedLmEmail
                                    : "ordered" + index.ToString(CultureInfo.InvariantCulture) + "@example.mil"
                            },
                            { "disabled", false },
                            { "roles", new object[] { "General" } },
                            { "privilegedUsernames", new object[0] },
                            { "privilegedTypes", new object[0] },
                            { "artifacts", new object[0] },
                            { "changes", new object[0] },
                        }
            )
            .ToArray();
        return Json.Serialize(
            new Dictionary<string, object>
            {
                { "version", 2 },
                { "updated", DateTime.UtcNow.ToString("o") },
                { "systems", new object[] { system } },
                { "users", users },
            }
        );
    }

    private static void RunLastResultsStore(PortableStorage storage, string sharedRoot)
    {
        Func<Action, bool> rejected = action =>
        {
            try
            {
                action();
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        Func<object, byte[]> body = value => Encoding.UTF8.GetBytes(Json.Serialize(value));
        Func<Dictionary<string, object>, string, object, Dictionary<string, object>> with = (source, key, value) =>
        {
            var copy = new Dictionary<string, object>(source);
            if (value == null)
                copy.Remove(key);
            else
                copy[key] = value;
            return copy;
        };
        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            workspaceSystem = Path.Combine(storage.LocalWorkspacePath("mapping-key"), "System");
        var syncResult = new Dictionary<string, object>
        {
            { "version", 1 },
            { "kind", "sync" },
            { "systemId", "logical-system-id" },
            { "savedAtUtc", now },
            { "savedBy", "Synthetic Operator" },
            { "baseStateHash", new string('a', 64) },
            {
                "review",
                new Dictionary<string, object> { { "systemId", "logical-system-id" }, { "candidates", new object[0] } }
            },
        };
        var reconciliationResult = new Dictionary<string, object>
        {
            { "version", 1 },
            { "kind", "reconciliation" },
            { "systemId", "logical-system-id" },
            { "savedAtUtc", now },
            { "savedBy", "Synthetic Operator" },
            { "scanned", 12 },
            {
                "issues",
                new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "id", "i1" },
                        { "category", "File Collision" },
                        { "severity", "High" },
                        { "summary", "Synthetic" },
                        { "detail", "Synthetic detail" },
                    },
                }
            },
        };
        Assert(
            storage.LastResults("mapping-key", "POST", body(syncResult), null).Contains("\"saved\":true")
                && storage
                    .LastResults("mapping-key", "POST", body(reconciliationResult), null)
                    .Contains("\"saved\":true"),
            "A Sync review and a Reconciliation must save even though their logical system id differs from the mapped storage id."
        );
        var read =
            (Dictionary<string, object>)Json.DeserializeObject(storage.LastResults("mapping-key", "GET", null, null));
        Assert(
            read["sync"] is Dictionary<string, object>
                && Convert.ToString(((Dictionary<string, object>)read["sync"])["baseStateHash"]) == new string('a', 64)
                && read["reconciliation"] is Dictionary<string, object>
                && ((object[])((Dictionary<string, object>)read["reconciliation"])["issues"]).Length == 1,
            "Saved results must round-trip through the protected store."
        );
        string syncFile = Path.Combine(workspaceSystem, "last-results-sync.json.dpapi"),
            syncText = File.ReadAllText(syncFile);
        Assert(
            syncText.Contains("DPAPI-CurrentUser")
                && !syncText.Contains("logical-system-id")
                && !syncText.Contains("Synthetic Operator"),
            "Saved results must be encrypted for the current Windows user on disk."
        );
        Assert(
            !Directory.EnumerateFiles(sharedRoot, "last-results-*", SearchOption.AllDirectories).Any(),
            "Saved results must never be written to the shared folder."
        );
        Assert(
            rejected(() => storage.LastResults("mapping-key", "POST", body(with(syncResult, "kind", null)), null)),
            "A saved result without a supported kind must be rejected."
        );
        Assert(
            rejected(() => storage.LastResults("mapping-key", "POST", body(with(syncResult, "kind", "outlook")), null)),
            "Only Sync and Reconciliation results may be saved."
        );
        Assert(
            rejected(() => storage.LastResults("mapping-key", "POST", body(with(syncResult, "version", 2)), null)),
            "An unknown saved-result version must be rejected."
        );
        Assert(
            rejected(() =>
                storage.LastResults("mapping-key", "POST", body(with(syncResult, "baseStateHash", "not-a-hash")), null)
            ),
            "A saved Sync review must carry a SHA-256 records fingerprint."
        );
        Assert(
            rejected(() =>
                storage.LastResults("mapping-key", "POST", body(with(reconciliationResult, "issues", "none")), null)
            ),
            "A saved Reconciliation must carry an issue list."
        );
        Assert(
            rejected(() => storage.LastResults("mapping-key", "POST", new byte[0], null))
                && rejected(() => storage.LastResults("mapping-key", "PUT", null, null))
                && rejected(() => storage.LastResults("mapping-key", "DELETE", null, "../manifest")),
            "Empty bodies, unsupported methods, and unknown kinds must be rejected."
        );
        File.WriteAllText(syncFile, "{\"version\":1,\"protection\":\"tampered\"}");
        read =
            (Dictionary<string, object>)Json.DeserializeObject(storage.LastResults("mapping-key", "GET", null, null));
        Assert(
            read["sync"] == null && !File.Exists(syncFile) && read["reconciliation"] != null,
            "An unreadable saved result must be discarded without affecting the other result."
        );
        storage.LastResults("mapping-key", "DELETE", null, "reconciliation");
        storage.LastResults("mapping-key", "DELETE", null, "reconciliation");
        read =
            (Dictionary<string, object>)Json.DeserializeObject(storage.LastResults("mapping-key", "GET", null, null));
        Assert(read["sync"] == null && read["reconciliation"] == null, "Clearing a saved result must be idempotent.");
    }

    private static void RunSaarFormSetting(PortableStorage storage, string sharedRoot)
    {
        Func<Action, bool> rejected = action =>
        {
            try
            {
                action();
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        Func<object, Dictionary<string, object>> map = extra =>
        {
            var value = new Dictionary<string, object>
            {
                { "requester", "11 USER SIGNATURE" },
                { "supervisor", "18 SUPERVISOR SIGNATURE" },
                { "isso", "21 IAO SIGNATURE" },
                { "securityManager", "32 SECURITY MANAGER SIGNATURE" },
                { "accountCreated", "CREATED BY SIGNATURE" },
            };
            if (extra is KeyValuePair<string, object>)
            {
                var pair = (KeyValuePair<string, object>)extra;
                if (pair.Value == null)
                    value.Remove(pair.Key);
                else
                    value[pair.Key] = pair.Value;
            }
            return value;
        };
        Assert(
            PortableStorage.ValidSaarFieldMap(map(null)).Count == 5
                && PortableStorage
                    .ValidSaarFieldMap(map(new KeyValuePair<string, object>("informationOwner", "")))
                    .Count == 5,
            "A complete map is accepted, and an Information Owner stage left blank is dropped."
        );
        Assert(
            rejected(() =>
                PortableStorage.ValidSaarFieldMap(map(new KeyValuePair<string, object>("securityManager", null)))
            ),
            "Every required stage needs a signature field."
        );
        Assert(
            rejected(() => PortableStorage.ValidSaarFieldMap(map(new KeyValuePair<string, object>("approver", "X")))),
            "An unknown stage is rejected."
        );
        Assert(
            rejected(() =>
                PortableStorage.ValidSaarFieldMap(
                    map(new KeyValuePair<string, object>("isso", "18 SUPERVISOR SIGNATURE"))
                )
            ),
            "One signature field cannot mark two stages."
        );
        Assert(
            rejected(() =>
                PortableStorage.ValidSaarFieldMap(map(new KeyValuePair<string, object>("isso", "IAO\r\nSIGNATURE")))
            )
                && rejected(() =>
                    PortableStorage.ValidSaarFieldMap(
                        map(new KeyValuePair<string, object>("isso", new string('x', 301)))
                    )
                )
                && rejected(() => PortableStorage.ValidSaarFieldMap(null)),
            "Control characters, overlong names and a missing map are rejected."
        );
        string pdfPath = Path.Combine(sharedRoot, "Template", PortableStorage.SaarFormFilename),
            mapPath = Path.Combine(sharedRoot, "Template", PortableStorage.SaarFormMapFilename);
        Assert(
            storage.SaarFormSetting("mapping-key", "GET", null)
                == "{\"configured\":false,\"default\":null,\"templates\":[]}",
            "A system with no form reports that none is set up."
        );
        byte[] pdf = PdfBytes();
        string hash;
        using (var sha = SHA256.Create())
            hash = String.Concat(
                sha.ComputeHash(pdf).Select(value => value.ToString("x2", CultureInfo.InvariantCulture))
            );
        Func<object, object, object, byte[]> body = (bytes, sha256, fields) =>
            Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "pdf", bytes },
                        { "sha256", sha256 },
                        { "map", fields },
                    }
                )
            );
        Assert(
            rejected(() =>
                storage.SaarFormSetting(
                    "mapping-key",
                    "POST",
                    body(Convert.ToBase64String(pdf), new string('0', 64), map(null))
                )
            ),
            "A form whose hash does not match is refused."
        );
        Assert(
            rejected(() =>
                storage.SaarFormSetting(
                    "mapping-key",
                    "POST",
                    body(Convert.ToBase64String(Encoding.ASCII.GetBytes("not a pdf")), hash, map(null))
                )
            )
                && rejected(() => storage.SaarFormSetting("mapping-key", "POST", body("***", hash, map(null))))
                && rejected(() => storage.SaarFormSetting("mapping-key", "POST", Encoding.UTF8.GetBytes("{"))),
            "Non-PDF bytes, bad base64 and bad JSON are refused."
        );
        Assert(
            rejected(() =>
                storage.SaarFormSetting(
                    "mapping-key",
                    "POST",
                    body(Convert.ToBase64String(pdf), hash, map(new KeyValuePair<string, object>("requester", null)))
                )
            )
                && !File.Exists(pdfPath)
                && !File.Exists(mapPath),
            "A refused form writes nothing."
        );
        var status =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.SaarFormSetting(
                        "mapping-key",
                        "POST",
                        body(
                            Convert.ToBase64String(pdf),
                            hash,
                            map(new KeyValuePair<string, object>("informationOwner", ""))
                        )
                    )
                );
        Assert(
            Equals(status["configured"], true)
                && Convert.ToString(status["sha256"]) == hash
                && Convert.ToInt64(status["size"]) == pdf.Length
                && ((Dictionary<string, object>)status["map"]).Count == 5
                && File.ReadAllBytes(pdfPath).SequenceEqual(pdf),
            "A valid form is stored in Template with its map and reported as set up."
        );
        Assert(
            (
                (Func<string, bool>)(
                    audit =>
                        audit.Contains(
                            Json.Serialize(
                                    "DD 2875 TEMPLATE ADDED: Template\\DD2875_Blank.pdf; label (none); SHA-256 " + hash
                                )
                                .Trim('"')
                        )
                )
            )(storage.ReadAuditLogs("mapping-key")),
            "Setting the form is audited with its hash."
        );
        Assert(
            storage.SaarFormSetting("mapping-key", "GET", null).Contains("\"configured\":true"),
            "The stored form reads back as set up."
        );
        File.AppendAllText(pdfPath, "% edited by hand\n");
        status =
            (Dictionary<string, object>)Json.DeserializeObject(storage.SaarFormSetting("mapping-key", "GET", null));
        Assert(
            Equals(status["configured"], false)
                && Convert.ToString(status["problem"]).Contains("changed after it was set up"),
            "A form changed after setup is no longer read with the old map."
        );
        File.WriteAllText(mapPath, "not json");
        Assert(
            Convert
                .ToString(
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(storage.SaarFormSetting("mapping-key", "GET", null))
                    )["problem"]
                )
                .Contains("unreadable"),
            "An unreadable map is reported, not trusted."
        );
        File.Delete(pdfPath);
        File.Delete(mapPath);
    }

    private static void RunTrainingCompletionValidation()
    {
        Func<Dictionary<string, object>, bool> refused = record =>
        {
            try
            {
                PortableStorage.ValidateUserTrainingCompletions(record);
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        Func<string, string, string, Dictionary<string, object>> entry = (id, kind, completedOn) =>
            new Dictionary<string, object>
            {
                { "id", id },
                { "kind", kind },
                { "completedOn", completedOn },
                { "recordedAt", "2026-12-09T15:00:00.000Z" },
                { "recordedBy", "Synthetic Operator" },
            };
        Func<object[], Dictionary<string, object>> user = list => new Dictionary<string, object>
        {
            { "trainingCompletions", list },
        };
        PortableStorage.ValidateUserTrainingCompletions(new Dictionary<string, object>());
        PortableStorage.ValidateUserTrainingCompletions(
            user(new object[] { entry("a", "DTA Training", "2026-03-01"), entry("b", "DTA Training", "2025-03-01") })
        );
        Dictionary<string, object> extra = entry("a", "DTA Training", "2026-03-01");
        extra["note"] = "x";
        Assert(
            refused(
                user(
                    new object[] { entry("a", "DTA Training", "2026-03-01"), entry("a", "DTA Training", "2025-03-01") }
                )
            )
                && refused(user(new object[] { entry("a", "DoD Cyber Cert", "2026-03-01") }))
                && refused(user(new object[] { entry("a", "DTA Training", "2026-02-30") }))
                && refused(user(new object[] { entry("a", "DTA Training", "1999-12-31") }))
                && refused(user(new object[] { entry("a", "DTA Training", "26AUG2026") }))
                && refused(user(new object[] { extra }))
                && refused(user(new object[] { entry("", "DTA Training", "2026-03-01") }))
                && refused(
                    user(
                        Enumerable
                            .Range(0, 101)
                            .Select(i => (object)entry("id" + i, "DTA Training", "2026-03-01"))
                            .ToArray()
                    )
                )
                && refused(new Dictionary<string, object> { { "trainingCompletions", "2026-03-01" } }),
            "Training completions must be unique DTA Training entries with real dates from 2000 on, exactly five fields, and at most 100 per user."
        );
    }

    private static void RunUserAccountStatusValidation()
    {
        string floor = PortableStorage.MinimumApplicationVersionForAccountStatus;
        Func<object, object, string, bool> refusedWith = (status, disabled, minimum) =>
        {
            var user = new Dictionary<string, object> { { "disabled", disabled }, { "accountStatus", status } };
            try
            {
                PortableStorage.ValidateUserAccountStatus(user, minimum);
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        Func<object, object, bool> refused = (status, disabled) => refusedWith(status, disabled, floor);
        PortableStorage.ValidateUserAccountStatus(new Dictionary<string, object> { { "disabled", true } }, "1.0.0");
        PortableStorage.ValidateUserAccountStatus(new Dictionary<string, object> { { "disabled", false } }, "1.0.0");
        Assert(
            !refused("inProgress", false)
                && refused("inProgress", true)
                && refused("InProgress", false)
                && refused("active", false)
                && refused("", false)
                && refused(null, false)
                && refused(1, false)
                && refused(new string('x', 5000), false),
            "accountStatus must be exactly inProgress, and only on a user who is not disabled."
        );
        Assert(
            refusedWith("inProgress", false, "1.9.7")
                && refusedWith("inProgress", false, "1.0.0")
                && !refusedWith("inProgress", false, "99.0.0"),
            "An In Progress user is accepted only in a records file whose minimum application version older releases refuse."
        );
    }

    private static void RunOrganizationNoticePolicyValidation()
    {
        Func<Action, bool> rejected = action =>
        {
            try
            {
                action();
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        Func<object[], Dictionary<string, object>> system = policies => new Dictionary<string, object>
        {
            { "id", "s1" },
            { "organizationNoticePolicies", policies },
        };
        Func<string, object[], Dictionary<string, object>> policy = (organization, emails) =>
            new Dictionary<string, object> { { "organization", organization }, { "groupEmails", emails } };
        Func<object[], bool> refuses = policies =>
            rejected(() => PortableStorage.ValidateSystemOrganizationNoticePolicies(system(policies)));
        PortableStorage.ValidateSystemOrganizationNoticePolicies(new Dictionary<string, object> { { "id", "s1" } });
        PortableStorage.ValidateSystemOrganizationNoticePolicies(
            system(
                new object[]
                {
                    policy("Example Org", new object[] { "accounts@example.test" }),
                    policy("Partner Org", new object[] { "a@partner.example.test", "b@partner.example.test" }),
                }
            )
        );
        Assert(
            refuses(
                new object[]
                {
                    policy("Example Org", new object[] { "accounts@example.test" }),
                    policy("example org", new object[] { "other@example.test" }),
                }
            ),
            "An organization can have only one notice policy, whatever its case."
        );
        Assert(
            refuses(new object[] { policy("Example Org", new object[0]) })
                && refuses(
                    new object[]
                    {
                        policy(
                            "Example Org",
                            new object[]
                            {
                                "a@example.test",
                                "b@example.test",
                                "c@example.test",
                                "d@example.test",
                                "e@example.test",
                            }
                        ),
                    }
                ),
            "A policy needs between 1 and 4 group email addresses."
        );
        Assert(
            refuses(new object[] { policy("Example Org", new object[] { "nobody" }) })
                && refuses(new object[] { policy("Example Org", new object[] { "a@example.test", "A@example.test" }) })
                && refuses(new object[] { policy(" ", new object[] { "a@example.test" }) }),
            "Group emails must be valid and unrepeated, and the organization named."
        );
        var extra = policy("Example Org", new object[] { "a@example.test" });
        extra["lockUserEmail"] = true;
        Assert(
            refuses(new object[] { extra })
                && rejected(() =>
                    PortableStorage.ValidateSystemOrganizationNoticePolicies(
                        new Dictionary<string, object> { { "id", "s1" }, { "organizationNoticePolicies", "none" } }
                    )
                ),
            "A policy has only its two fields, and the policies must be a list."
        );
    }

    private static void RunSaarRequestValidation()
    {
        Func<Action, bool> rejected = action =>
        {
            try
            {
                action();
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        Func<Dictionary<string, object>> open = () =>
            new Dictionary<string, object>
            {
                { "id", "r1" },
                { "created", "2026-12-01T15:00:00.000Z" },
                { "createdBy", "Synthetic Operator" },
                {
                    "person",
                    new Dictionary<string, object>
                    {
                        { "last", "Rivera" },
                        { "first", "Ana" },
                        { "middle", "" },
                        { "organization", "Example Org" },
                        { "email", "ana.rivera@example.test" },
                        { "designation", "CIV" },
                    }
                },
                { "accountType", "Privileged" },
                { "privilegedTypes", new object[] { "Admin" } },
                { "justification", "Needs admin access." },
                { "stage", "requester" },
                { "stageSince", "2026-12-01T15:00:00.000Z" },
                { "copies", new object[0] },
                { "drafts", new object[0] },
                { "status", "open" },
            };
        Func<object[], Dictionary<string, object>> system = requests => new Dictionary<string, object>
        {
            { "id", "s1" },
            { "saarRequests", requests },
        };
        Func<Dictionary<string, object>, string, object, Dictionary<string, object>> with = (source, key, value) =>
        {
            var copied = new Dictionary<string, object>(source);
            if (value == null)
                copied.Remove(key);
            else
                copied[key] = value;
            return copied;
        };
        Func<Action<Dictionary<string, object>>, bool> refuses = change =>
        {
            var request = open();
            change(request);
            return rejected(() => PortableStorage.ValidateSystemSaarRequests(system(new object[] { request })));
        };
        var copy = new Dictionary<string, object>
        {
            { "filename", "r1-1.pdf" },
            { "sha256", new string('a', 64) },
            { "received", "2026-12-01T15:00:00.000Z" },
            { "receivedBy", "Synthetic Operator" },
            { "signedStages", new object[] { "requester" } },
        };
        var draft = new Dictionary<string, object>
        {
            { "stage", "supervisor" },
            { "to", "sponsor@example.test" },
            { "at", "2026-12-01T15:00:00.000Z" },
            { "by", "Synthetic Operator" },
        };
        var closed = open();
        closed["id"] = "r2";
        closed["status"] = "closed";
        closed["stage"] = "complete";
        closed["ended"] = "2026-12-02T15:00:00.000Z";
        closed["endedBy"] = "Synthetic Operator";
        closed["closedArtifact"] = "Rivera_Ana_(Example Org)_PRIV_SAAR_02DEC2026.pdf";
        closed["copies"] = new object[] { copy };
        closed["drafts"] = new object[] { draft };
        PortableStorage.ValidateSystemSaarRequests(new Dictionary<string, object> { { "id", "s1" } });
        PortableStorage.ValidateSystemSaarRequests(system(new object[] { open(), closed }));
        Assert(
            rejected(() => PortableStorage.ValidateSystemSaarRequests(system(new object[] { open(), open() }))),
            "Request IDs must be unique."
        );
        Assert(
            rejected(() =>
                PortableStorage.ValidateSystemSaarRequests(
                    system(
                        Enumerable
                            .Range(0, PortableStorage.SaarRequestLimit + 1)
                            .Select(index =>
                            {
                                var request = open();
                                request["id"] = "r" + index;
                                return (object)request;
                            })
                            .ToArray()
                    )
                )
            ),
            "At most 2,000 requests per system."
        );
        Assert(
            refuses(request => request["stage"] = "approver")
                && refuses(request => request["status"] = "done")
                && refuses(request => request["accountType"] = "General"),
            "Stage, status and account type must be known, and a General request has no privileged types."
        );
        Assert(
            refuses(request => ((Dictionary<string, object>)request["person"])["designation"] = "GOV")
                && refuses(request => ((Dictionary<string, object>)request["person"])["email"] = "nobody")
                && refuses(request => request.Remove("person")),
            "The person needs a supported designation and a valid email."
        );
        Assert(
            refuses(request => request["justification"] = new string('x', 2001))
                && refuses(request => request["justification"] = "  ")
                && refuses(request => request["created"] = "yesterday"),
            "Justification and times are bounded and checked."
        );
        Assert(
            refuses(request =>
            {
                request["ended"] = "2026-12-02T15:00:00.000Z";
                request["endedBy"] = "Synthetic Operator";
            })
                && refuses(request => request["closedArtifact"] = "x.pdf")
                && refuses(request => request["endReason"] = "x"),
            "An open request has no end, filed SAAR or reason."
        );
        Assert(
            refuses(request =>
            {
                request["status"] = "closed";
                request["ended"] = "2026-12-02T15:00:00.000Z";
                request["endedBy"] = "Synthetic Operator";
            }),
            "A closed request names the SAAR it filed."
        );
        Assert(
            refuses(request => request["copies"] = new object[] { with(copy, "sha256", null) })
                && refuses(request =>
                    request["copies"] = new object[]
                    {
                        with(copy, "signedStages", new object[] { "requester", "requester" }),
                    }
                ),
            "A copy needs a SHA-256 and unrepeated known stages."
        );
        var matched = with(with(copy, "matchedTemplateId", "rev2"), "matchedTemplateSha256", new string('c', 64));
        var acceptsMatched = open();
        acceptsMatched["copies"] = new object[] { matched };
        PortableStorage.ValidateSystemSaarRequests(system(new object[] { acceptsMatched }));
        Assert(
            refuses(request => request["copies"] = new object[] { with(matched, "matchedTemplateSha256", "x") })
                && refuses(request =>
                    request["copies"] = new object[] { with(copy, "matchedTemplateSha256", new string('c', 64)) }
                ),
            "A copy's template SHA-256 must be a SHA-256 and is only kept with the template it names."
        );
        Assert(
            refuses(request => request["drafts"] = new object[] { with(draft, "to", "nobody") })
                && refuses(request => request["drafts"] = new object[] { with(draft, "stage", "complete") }),
            "A draft needs a valid address and a signing stage."
        );
        Assert(
            rejected(() =>
                PortableStorage.ValidateSystemSaarRequests(
                    new Dictionary<string, object> { { "id", "s1" }, { "saarRequests", "none" } }
                )
            ),
            "saarRequests must be a list."
        );
        Assert(
            refuses(request => request["copies"] = new object[] { with(copy, "evidence", new string('x', 261)) }),
            "A copy's evidence filename is bounded."
        );
        var linkedCopy = open();
        linkedCopy["copies"] = new object[]
        {
            with(copy, "evidence", "Rivera_Ana_(Example Org)_GEN_SAAR_02DEC2026.pdf"),
        };
        PortableStorage.ValidateSystemSaarRequests(system(new object[] { linkedCopy }));
        var sizedCopy = open();
        sizedCopy["copies"] = new object[] { with(copy, "size", 1234567) };
        PortableStorage.ValidateSystemSaarRequests(system(new object[] { sizedCopy }));
        Assert(
            refuses(request => request["copies"] = new object[] { with(copy, "size", 0) })
                && refuses(request => request["copies"] = new object[] { with(copy, "size", "12") })
                && refuses(request => request["copies"] = new object[] { with(copy, "size", 26 * 1024 * 1024) }),
            "A copy's size, when kept, is a whole number of bytes up to 25 MB."
        );
        var delegated = open();
        delegated["delegatedTo"] = new Dictionary<string, object>
        {
            { "organization", "Partner Org" },
            { "email", "accounts@partner.example.test" },
        };
        PortableStorage.ValidateSystemSaarRequests(system(new object[] { delegated }));
        Assert(
            refuses(request =>
                request["delegatedTo"] = new Dictionary<string, object>
                {
                    { "organization", "Partner Org" },
                    { "email", "nobody" },
                }
            )
                && refuses(request =>
                    request["delegatedTo"] = new Dictionary<string, object>
                    {
                        { "organization", " " },
                        { "email", "accounts@partner.example.test" },
                    }
                )
                && refuses(request => request["delegatedTo"] = "Partner Org"),
            "A delegated organization needs a name and a valid return address."
        );
    }

    private static void RunSaarCopies(PortableStorage storage, string sharedRoot)
    {
        Func<Action, bool> rejected = action =>
        {
            try
            {
                action();
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
        };
        Func<byte[], string> sha = bytes =>
        {
            using (var algorithm = SHA256.Create())
                return String.Concat(
                    algorithm.ComputeHash(bytes).Select(value => value.ToString("x2", CultureInfo.InvariantCulture))
                );
        };
        Assert(
            rejected(() => storage.ReadSaarFile("mapping-key", null, null)),
            "Without a form set up there is no blank DD 2875 to read."
        );
        byte[] blank = PdfBytes();
        var map = new Dictionary<string, object>
        {
            { "requester", "12 User Signature" },
            { "supervisor", "20 Sponsor Signature" },
            { "isso", "22 ISSM Signature" },
            { "securityManager", "14a Security Manager Signature" },
            { "accountCreated", "Part IV Row 1 Created By" },
        };
        storage.SaarFormSetting(
            "mapping-key",
            "POST",
            Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "pdf", Convert.ToBase64String(blank) },
                        { "sha256", sha(blank) },
                        { "map", map },
                    }
                )
            )
        );
        Assert(
            storage.ReadSaarFile("mapping-key", null, null).SequenceEqual(blank),
            "The blank DD 2875 reads back after setup."
        );
        string staged = storage.StageOutlookTemplateAttachment("mapping-key", "saar-form");
        Assert(
            Path.GetFileName(staged) == PortableStorage.SaarFormFilename
                && File.ReadAllBytes(staged).SequenceEqual(blank),
            "Outlook attaches the hash-checked blank DD 2875."
        );
        File.Delete(staged);
        Directory.Delete(Path.GetDirectoryName(staged));
        byte[] first = Encoding.ASCII.GetBytes(
                "%PDF-1.4\n% requester signed\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
            ),
            second = Encoding.ASCII.GetBytes(
                "%PDF-1.4\n% sponsor signed\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
            );
        Assert(
            rejected(() => storage.StoreSaarCopy("mapping-key", "req-1", new string('0', 64), first, "0")),
            "A copy whose hash does not match is refused."
        );
        Assert(
            rejected(() => storage.StoreSaarCopy("mapping-key", "../req-1", sha(first), first, "0"))
                && rejected(() => storage.StoreSaarCopy("mapping-key", "req 1", sha(first), first, "0")),
            "A request ID that is not a plain ID is refused."
        );
        Assert(
            rejected(() =>
                storage.StoreSaarCopy(
                    "mapping-key",
                    "req-1",
                    sha(Encoding.ASCII.GetBytes("not a pdf")),
                    Encoding.ASCII.GetBytes("not a pdf"),
                    "0"
                )
            ),
            "A copy that is not a PDF is refused."
        );
        Assert(
            rejected(() => storage.StoreSaarCopy("mapping-key", "req-1", sha(first), first, null))
                && rejected(() => storage.StoreSaarCopy("mapping-key", "req-1", sha(first), first, "51"))
                && rejected(() => storage.StoreSaarCopy("mapping-key", "req-1", sha(first), first, "x")),
            "A store must say how many copies the request already records."
        );
        var stored =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.StoreSaarCopy("mapping-key", "req-1", sha(first), first, "0"));
        var storedSecond =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.StoreSaarCopy("mapping-key", "req-1", sha(second), second, "1"));
        string directory = Path.Combine(sharedRoot, "System", PortableStorage.SaarInProgressDirectoryName, "req-1"),
            localDirectory = Path.Combine(
                storage.LocalWorkspacePath("mapping-key"),
                "System",
                PortableStorage.SaarInProgressDirectoryName,
                "req-1"
            );
        Assert(
            Convert.ToString(stored["filename"]) == "01.pdf"
                && Convert.ToString(storedSecond["filename"]) == "02.pdf"
                && Convert.ToString(stored["sha256"]) == sha(first)
                && File.ReadAllBytes(Path.Combine(localDirectory, "02.pdf")).SequenceEqual(second)
                && File.Exists(Path.Combine(localDirectory, "01.pdf.sha256"))
                && !Directory.Exists(directory),
            "Copies are numbered in order with SHA-256 sidecars under System\\SAAR In Progress of the local copy, not the system folder."
        );
        Assert(
            !storage.ReadAuditLogs("mapping-key").Contains("SAAR COPY STORED"),
            "Storing a copy writes no audit line to the system folder; the page's SAAR COPY ADDED line records it."
        );
        Assert(
            rejected(() => storage.ReadSaarFile("mapping-key", "req-1", "01.pdf")),
            "Without Full Access a copy not yet committed is not read from the local copy."
        );
        Action<string, string, byte[]> seed = (request, name, bytes) =>
        {
            string folder = Path.Combine(sharedRoot, "System", PortableStorage.SaarInProgressDirectoryName, request);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name), bytes);
            File.WriteAllText(Path.Combine(folder, name + ".sha256"), sha(bytes) + "  " + name + "\n");
        };
        // As a Commit would publish them.
        seed("req-1", "01.pdf", first);
        seed("req-1", "02.pdf", second);
        Assert(
            storage.ReadSaarFile("mapping-key", "req-1", "01.pdf").SequenceEqual(first)
                && storage.ReadSaarFile("mapping-key", "req-1", "01.pdf", sha(first)).SequenceEqual(first)
                && rejected(() => storage.ReadSaarFile("mapping-key", "req-1", "01.pdf", sha(second)))
                && rejected(() => storage.ReadSaarFile("mapping-key", "req-1", "01.pdf", "not-a-hash")),
            "A committed copy reads back from the system folder, checked against the SHA-256 its request recorded."
        );
        Assert(
            rejected(() => storage.ReadSaarFile("mapping-key", "req-1", "..\\01.pdf"))
                && rejected(() => storage.ReadSaarFile("mapping-key", "req-1", "09.pdf")),
            "Only stored copy names are read."
        );
        string attachment = storage.StageOutlookSaarCopyAttachment(
            "mapping-key",
            "req-1",
            "02.pdf",
            "Rivera_Ana_(Example_Org)_SAAR_copy_02.pdf"
        );
        Assert(
            Path.GetFileName(attachment) == "Rivera_Ana_(Example_Org)_SAAR_copy_02.pdf"
                && File.ReadAllBytes(attachment).SequenceEqual(second),
            "Outlook attaches a stored copy under the name the operator chose."
        );
        File.Delete(attachment);
        Directory.Delete(Path.GetDirectoryName(attachment));
        Assert(
            rejected(() => PortableStorage.ValidateSaarCopyReference("req-1", "02.pdf", "..\\x.pdf"))
                && rejected(() => PortableStorage.ValidateSaarCopyReference("req-1", "02.pdf", "copy.exe"))
                && rejected(() => PortableStorage.ValidateSaarCopyReference("req-1", "2.pdf", "copy.pdf")),
            "Attachment names and copy names are checked before Outlook starts."
        );
        Func<string, string, string, Dictionary<string, object>> copyRef = (request, file, name) =>
            new Dictionary<string, object>
            {
                { "request", request },
                { "file", file },
                { "name", name },
            };
        string[][] batch = PortableStorage.OutlookSaarCopyReferences(
            new Dictionary<string, object>
            {
                {
                    "saarCopies",
                    new object[]
                    {
                        copyRef("req-1", "01.pdf", "Rivera_SAAR_copy_01.pdf"),
                        copyRef("req-1", "02.pdf", "Rivera_SAAR_copy_02.pdf"),
                    }
                },
            }
        );
        string[] stagedCopies = storage.StageOutlookSaarCopyAttachments("mapping-key", batch);
        Assert(
            stagedCopies.Length == 2
                && Path.GetFileName(stagedCopies[0]) == "Rivera_SAAR_copy_01.pdf"
                && File.ReadAllBytes(stagedCopies[1]).SequenceEqual(second),
            "One draft attaches several stored copies, each under its own name."
        );
        foreach (string path in stagedCopies)
        {
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path));
        }
        Assert(
            PortableStorage
                .OutlookSaarCopyReferences(
                    new Dictionary<string, object>
                    {
                        { "saarRequest", "req-1" },
                        { "saarFile", "02.pdf" },
                        { "saarAttachmentName", "copy.pdf" },
                    }
                )
                .Length == 1
                && PortableStorage
                    .OutlookSaarCopyReferences(new Dictionary<string, object> { { "to", "a@example.test" } })
                    .Length == 0,
            "A single copy still works, and a draft without one attaches none."
        );
        Assert(
            rejected(() =>
                PortableStorage.OutlookSaarCopyReferences(
                    new Dictionary<string, object>
                    {
                        {
                            "saarCopies",
                            new object[]
                            {
                                copyRef("req-1", "01.pdf", "same.pdf"),
                                copyRef("req-2", "01.pdf", "SAME.pdf"),
                            }
                        },
                    }
                )
            ),
            "Two copies under one attachment name are refused."
        );
        Assert(
            rejected(() =>
                PortableStorage.OutlookSaarCopyReferences(
                    new Dictionary<string, object>
                    {
                        {
                            "saarCopies",
                            Enumerable
                                .Range(1, PortableStorage.OutlookSaarCopyLimit + 1)
                                .Select(index => (object)copyRef("req-1", "01.pdf", "copy" + index + ".pdf"))
                                .ToArray()
                        },
                    }
                )
            )
                && rejected(() =>
                    PortableStorage.OutlookSaarCopyReferences(
                        new Dictionary<string, object> { { "saarCopies", new object[0] } }
                    )
                ),
            "A draft attaches 1 to 25 SAAR copies."
        );
        Assert(
            rejected(() =>
                PortableStorage.OutlookSaarCopyReferences(
                    new Dictionary<string, object>
                    {
                        { "saarCopies", new object[] { copyRef("../req-1", "01.pdf", "a.pdf") } },
                    }
                )
            )
                && rejected(() =>
                    PortableStorage.OutlookSaarCopyReferences(
                        new Dictionary<string, object>
                        {
                            { "saarRequest", "req-1" },
                            { "saarFile", "01.pdf" },
                            { "saarAttachmentName", "a.pdf" },
                            { "saarCopies", new object[] { copyRef("req-1", "02.pdf", "b.pdf") } },
                        }
                    )
                )
                && rejected(() =>
                    PortableStorage.OutlookSaarCopyReferences(
                        new Dictionary<string, object> { { "saarCopies", new object[] { "req-1" } } }
                    )
                ),
            "Each listed copy is checked, and a single copy and a list are not mixed."
        );
        string stagingRoot = Path.Combine(Path.GetTempPath(), "RAPTOR", "Outlook Attachments");
        int stagedBefore = Directory.Exists(stagingRoot) ? Directory.GetDirectories(stagingRoot).Length : 0;
        Assert(
            rejected(() =>
                storage.StageOutlookSaarCopyAttachments(
                    "mapping-key",
                    new[] { new[] { "req-1", "01.pdf", "ok.pdf" }, new[] { "req-1", "09.pdf", "missing.pdf" } }
                )
            )
                && (Directory.Exists(stagingRoot) ? Directory.GetDirectories(stagingRoot).Length : 0) == stagedBefore,
            "If one copy cannot be staged, the copies already staged are removed."
        );
        string ended = Path.Combine(sharedRoot, "System", PortableStorage.SaarInProgressDirectoryName, "req-ended"),
            recent = Path.Combine(sharedRoot, "System", PortableStorage.SaarInProgressDirectoryName, "req-recent"),
            foreign = Path.Combine(sharedRoot, "System", PortableStorage.SaarInProgressDirectoryName, "req-foreign");
        seed("req-ended", "01.pdf", first);
        seed("req-recent", "01.pdf", first);
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "notes.txt"), "kept");
        DateTime old = DateTime.UtcNow.AddDays(-3);
        foreach (string folder in new[] { directory, ended, foreign })
        {
            foreach (string file in Directory.GetFiles(folder))
                File.SetLastWriteTimeUtc(file, old);
            Directory.SetLastWriteTimeUtc(folder, old);
        }
        Assert(
            storage.RemoveEndedSaarCopyFolders(
                "mapping-key",
                new HashSet<string>(new[] { "req-ended", "req-recent", "req-foreign" }),
                DateTime.UtcNow - PortableStorage.SaarCopyCleanupGrace,
                new List<string>()
            ) == 1
                && !Directory.Exists(ended)
                && Directory.Exists(directory)
                && Directory.Exists(recent)
                && Directory.Exists(foreign),
            "Only the old copies of an ended request are removed; other, recent and unexpected folders stay."
        );
        Assert(
            storage
                .ReadAuditLogs("mapping-key")
                .Contains("SAAR COPIES REMOVED: 1 ended request no longer open; req-ended"),
            "Removing copies is audited."
        );
        string inProgress = Path.Combine(sharedRoot, "System", PortableStorage.SaarInProgressDirectoryName);
        string lockA = Path.Combine(inProgress, "req-lock-a"),
            lockB = Path.Combine(inProgress, "req-lock-b"),
            lockC = Path.Combine(inProgress, "req-lock-c");
        seed("req-lock-a", "01.pdf", first);
        seed("req-lock-b", "01.pdf", first);
        seed("req-lock-b", "02.pdf", second);
        seed("req-lock-c", "01.pdf", first);
        Action ageLockFolders = () =>
        {
            foreach (string folder in new[] { lockA, lockB, lockC }.Where(Directory.Exists))
            {
                foreach (string file in Directory.GetFiles(folder))
                {
                    try
                    {
                        File.SetLastWriteTimeUtc(file, old);
                    }
                    catch (IOException)
                    {
                        // The locked copy keeps the old time it was given before the lock.
                    }
                }
                Directory.SetLastWriteTimeUtc(folder, old);
            }
        };
        ageLockFolders();
        var lockEnded = new HashSet<string>(new[] { "req-lock-a", "req-lock-b", "req-lock-c" });
        var lockFailures = new List<string>();
        // A copy open on another computer: the second of three ended folders cannot be fully removed.
        using (new FileStream(Path.Combine(lockB, "02.pdf"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            int lockRemoved = storage.RemoveEndedSaarCopyFolders(
                "mapping-key",
                lockEnded,
                DateTime.UtcNow - PortableStorage.SaarCopyCleanupGrace,
                lockFailures
            );
            Assert(
                lockRemoved == 2
                    && !Directory.Exists(lockA)
                    && !Directory.Exists(lockC)
                    && File.Exists(Path.Combine(lockB, "02.pdf"))
                    && File.Exists(Path.Combine(lockB, "02.pdf.sha256"))
                    && !File.Exists(Path.Combine(lockB, "01.pdf"))
                    && lockFailures.Count == 1
                    && lockFailures[0].StartsWith("req-lock-b: ", StringComparison.Ordinal),
                "A folder that cannot be removed is reported and the folders after it are still removed; no PDF loses its sidecar."
            );
            Assert(
                storage
                    .ReadAuditLogs("mapping-key")
                    .Contains(
                        "SAAR COPIES REMOVED: 2 ended requests no longer open; req-lock-a, req-lock-c; partly removed, rest kept for a later Commit: req-lock-b"
                    ),
                "Folders removed before and after a failure, and the partly removed one, are audited."
            );
            ageLockFolders();
            var lockPublished = new Dictionary<string, object>
            {
                {
                    "systems",
                    new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "id", "mapping-key" },
                            {
                                "saarRequests",
                                new object[]
                                {
                                    new Dictionary<string, object>
                                    {
                                        { "id", "req-lock-b" },
                                        { "status", "cancelled" },
                                    },
                                }
                            },
                        },
                    }
                },
            };
            List<string> lockWarnings = storage.RemoveEndedSaarCopiesAfterCommit("mapping-key", lockPublished);
            Assert(
                lockWarnings.Count == 1 && lockWarnings[0].Contains("req-lock-b") && Directory.Exists(lockB),
                "A copy still open is a Commit warning that names the request."
            );
        }
        ageLockFolders();
        Assert(
            storage.RemoveEndedSaarCopyFolders(
                "mapping-key",
                lockEnded,
                DateTime.UtcNow - PortableStorage.SaarCopyCleanupGrace,
                new List<string>()
            ) == 1
                && !Directory.Exists(lockB),
            "Once the copy is closed, a later cleanup removes the rest of the folder."
        );
        Func<string, string, Dictionary<string, object>> endedRecord = (id, status) =>
            new Dictionary<string, object> { { "id", id }, { "status", status } };
        string unrecorded = Path.Combine(
            sharedRoot,
            "System",
            PortableStorage.SaarInProgressDirectoryName,
            "req-unrecorded"
        );
        seed("req-unrecorded", "01.pdf", first);
        foreach (string folder in new[] { recent, unrecorded })
        {
            foreach (string file in Directory.GetFiles(folder))
                File.SetLastWriteTimeUtc(file, old);
            Directory.SetLastWriteTimeUtc(folder, old);
        }
        var published = new Dictionary<string, object>
        {
            {
                "systems",
                new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "id", "mapping-key" },
                        {
                            "saarRequests",
                            new object[] { endedRecord("req-1", "open"), endedRecord("req-recent", "cancelled") }
                        },
                    },
                }
            },
        };
        Assert(
            storage.RemoveEndedSaarCopiesAfterCommit("other-system", published).Count == 0
                && Directory.Exists(recent)
                && storage.RemoveEndedSaarCopiesAfterCommit("mapping-key", published).Count == 0
                && !Directory.Exists(recent)
                && Directory.Exists(directory)
                && Directory.Exists(unrecorded),
            "After a Commit only a request the published record ends loses its copies; an open request and a folder with no record keep theirs."
        );
        Assert(
            storage.RemoveEndedSaarCopiesAfterCommit("mapping-key", new Dictionary<string, object>()).Count == 1
                && Directory.Exists(directory),
            "A cleanup that cannot read the published record removes nothing and returns a Commit warning."
        );
        File.AppendAllText(Path.Combine(directory, "01.pdf"), "% edited\n");
        Assert(
            rejected(() => storage.ReadSaarFile("mapping-key", "req-1", "01.pdf")),
            "A copy edited after it was stored is not used."
        );
        Directory.Delete(Path.Combine(sharedRoot, "System", PortableStorage.SaarInProgressDirectoryName), true);
        Assert(
            rejected(() => storage.ReadSaarFile("mapping-key", "req-1", "01.pdf"))
                && !Directory.Exists(Path.Combine(sharedRoot, "System", PortableStorage.SaarInProgressDirectoryName)),
            "Reading a copy never creates SAAR In Progress in the system folder."
        );
        File.Delete(Path.Combine(sharedRoot, "Template", PortableStorage.SaarFormFilename));
        File.Delete(Path.Combine(sharedRoot, "Template", PortableStorage.SaarFormMapFilename));
    }

    private static void RunSaarTemplates(PortableStorage storage, string sharedRoot)
    {
        const string system = "mapping-key";
        string templates = Path.Combine(sharedRoot, "Template");
        Func<Action, string, bool> rejected = (action, text) =>
        {
            try
            {
                action();
                return false;
            }
            catch (InvalidDataException error)
            {
                return text == null || error.Message.Contains(text);
            }
        };
        Func<string, byte[]> form = tag =>
            Encoding.ASCII.GetBytes("%PDF-1.4\n% " + tag + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
        Func<string, Dictionary<string, object>> map = prefix => new Dictionary<string, object>
        {
            { "requester", prefix + " USER SIGNATURE" },
            { "supervisor", prefix + " SUPERVISOR SIGNATURE" },
            { "isso", prefix + " IAO SIGNATURE" },
            { "securityManager", prefix + " SECURITY MANAGER SIGNATURE" },
            { "accountCreated", prefix + " CREATED BY SIGNATURE" },
        };
        Func<byte[], string, Dictionary<string, object>> upload = (pdf, prefix) =>
            new Dictionary<string, object>
            {
                { "pdf", Convert.ToBase64String(pdf) },
                { "sha256", Sha256(pdf) },
                { "map", map(prefix) },
            };
        Func<Dictionary<string, object>, Dictionary<string, object>> post = request =>
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.SaarFormSetting(system, "POST", Encoding.UTF8.GetBytes(Json.Serialize(request)))
                );
        Func<Dictionary<string, object>> get = () =>
            (Dictionary<string, object>)Json.DeserializeObject(storage.SaarFormSetting(system, "GET", null));
        Func<Dictionary<string, object>, Dictionary<string, object>[]> rows = reply =>
            ((object[])reply["templates"]).Cast<Dictionary<string, object>>().ToArray();
        Func<Dictionary<string, object>, string, Dictionary<string, object>> row = (reply, id) =>
            rows(reply).FirstOrDefault(value => Convert.ToString(value["id"]) == id);
        Func<string, bool> audited = text => storage.ReadAuditLogs(system).Contains(Json.Serialize(text).Trim('"'));
        Func<string, string> path = name => Path.Combine(templates, name);
        Action clear = () =>
        {
            foreach (string file in Directory.GetFiles(templates, "DD2875_*"))
                File.Delete(file);
        };
        clear();

        byte[] first = form("first form");
        var added = upload(first, "A");
        added["label"] = "  2026 revision  ";
        var status = post(added);
        Assert(
            File.Exists(path("DD2875_Blank.pdf"))
                && File.Exists(path("DD2875_Blank.json"))
                && !File.Exists(path("DD2875_rev2.pdf"))
                && Convert.ToString(status["default"]) == "blank"
                && rows(status).Length == 1
                && Convert.ToString(row(status, "blank")["label"]) == "2026 revision"
                && Equals(row(status, "blank")["default"], true),
            "The first form on a system goes into the original Blank pair, with its label trimmed."
        );
        clear();

        // A pair written by the single-form release: no label, no index.
        byte[] legacy = form("legacy form");
        File.WriteAllBytes(path("DD2875_Blank.pdf"), legacy);
        File.WriteAllText(
            path("DD2875_Blank.json"),
            Json.Serialize(
                new Dictionary<string, object>
                {
                    { "version", 1 },
                    { "sha256", Sha256(legacy) },
                    { "saved", "2026-10-01T12:00:00.0000000Z" },
                    { "map", map("OLD") },
                }
            ),
            Encoding.UTF8
        );
        status = get();
        var topLevel = status
            .Where(entry => entry.Key != "default" && entry.Key != "templates")
            .Select(entry => entry.Key)
            .ToArray();
        Assert(
            Convert.ToString(status["default"]) == "blank"
                && rows(status).Length == 1
                && Convert.ToString(row(status, "blank")["label"]) == ""
                && topLevel.SequenceEqual(new[] { "configured", "filename", "sha256", "size", "saved", "map" })
                && Equals(status["configured"], true)
                && Convert.ToString(status["filename"]) == "DD2875_Blank.pdf"
                && Convert.ToString(status["sha256"]) == Sha256(legacy)
                && Convert.ToString(status["saved"]) == "2026-10-01T12:00:00.0000000Z"
                && Json.Serialize(storage.SaarFormStatus(system))
                    == Json.Serialize(
                        status.Where(entry => topLevel.Contains(entry.Key)).ToDictionary(e => e.Key, e => e.Value)
                    ),
            "A legacy Blank pair alone is the one default form, and the top level reads exactly as before."
        );

        DateTime legacyWritten = File.GetLastWriteTimeUtc(path("DD2875_Blank.pdf"));
        byte[] second = form("second form");
        added = upload(second, "B");
        added["label"] = "2022 revision";
        status = post(added);
        Assert(
            File.ReadAllBytes(path("DD2875_rev2.pdf")).SequenceEqual(second)
                && File.Exists(path("DD2875_rev2.json"))
                && Sha256(File.ReadAllBytes(path("DD2875_Blank.pdf"))) == Sha256(legacy)
                && File.GetLastWriteTimeUtc(path("DD2875_Blank.pdf")) == legacyWritten
                && !File.Exists(path(PortableStorage.SaarTemplateIndexFilename))
                && Convert.ToString(status["default"]) == "blank"
                && Convert.ToString(status["filename"]) == "DD2875_Blank.pdf"
                && rows(status).Select(value => Convert.ToString(value["id"])).SequenceEqual(new[] { "blank", "rev2" })
                && Equals(row(status, "rev2")["default"], false)
                && Convert.ToString(row(status, "rev2")["sha256"]) == Sha256(second),
            "Adding a form writes the next revN pair and leaves the Blank pair and the default alone."
        );
        Assert(
            audited(
                "DD 2875 TEMPLATE ADDED: Template\\DD2875_rev2.pdf; label 2022 revision; SHA-256 "
                    + Sha256(second)
                    + "; signature stages requester=B USER SIGNATURE"
            ),
            "Adding a form is audited with its file, label, hash and stages."
        );
        Assert(
            rejected(() => post(upload(legacy, "C")), "This form is already stored as DD2875_Blank.pdf.")
                && rejected(
                    () =>
                    {
                        var replace = upload(second, "C");
                        replace["id"] = "blank";
                        post(replace);
                    },
                    "This form is already stored as 2022 revision."
                )
                && !File.Exists(path("DD2875_rev3.pdf")),
            "A form already stored under another id is refused."
        );
        foreach (
            string id in new[]
            {
                "../x",
                "REV2",
                "rev0",
                "rev1",
                "rev01",
                "templates",
                "Templates",
                "rev10000",
                "rev2\n",
                "",
            }
        )
        {
            string bad = id;
            var replace = upload(form("bad " + bad), "D");
            replace["id"] = bad;
            Assert(
                !PortableStorage.SaarTemplateId(bad)
                    && rejected(() => post(replace), "The DD 2875 form id is invalid.")
                    && rejected(
                        () => post(new Dictionary<string, object> { { "op", "default" }, { "id", bad } }),
                        "The DD 2875 form id is invalid."
                    )
                    && (
                        bad.Length == 0
                        || rejected(() => storage.ReadSaarFile(system, null, bad), "The DD 2875 form id is invalid.")
                    ),
                "The form id " + Json.Serialize(bad) + " is refused before any path is built."
            );
        }
        Assert(
            PortableStorage.SaarTemplateId("rev2")
                && PortableStorage.SaarTemplateId("rev9999")
                && PortableStorage.SaarTemplateId("blank")
                && Directory.GetFiles(templates, "DD2875_*").Length == 4,
            "Valid ids pass, and refused ids wrote nothing."
        );
        Assert(
            rejected(
                () =>
                {
                    var replace = upload(form("third form"), "E");
                    replace["id"] = "rev9";
                    post(replace);
                },
                "That DD 2875 form is not stored, so it cannot be replaced."
            )
                && rejected(
                    () => post(new Dictionary<string, object> { { "op", "default" }, { "id", "rev9" } }),
                    "Only a stored DD 2875 form with no problem can be the default."
                )
                && rejected(
                    () => post(new Dictionary<string, object> { { "op", "delete" }, { "id", "rev2" } }),
                    "unknown operation"
                )
                && rejected(
                    () =>
                    {
                        var labelled = upload(form("third form"), "E");
                        labelled["label"] = new string('x', 81);
                        post(labelled);
                    },
                    "up to 80 printable characters"
                )
                && rejected(
                    () =>
                    {
                        var labelled = upload(form("third form"), "E");
                        labelled["label"] = "2022\r\nrevision";
                        post(labelled);
                    },
                    "up to 80 printable characters"
                )
                && !File.Exists(path("DD2875_rev3.pdf")),
            "Replacing or defaulting an unknown form, deleting, and bad labels are refused."
        );

        byte[] third = form("third form");
        added = upload(third, "E");
        added["makeDefault"] = true;
        status = post(added);
        Assert(
            Convert.ToString(status["default"]) == "rev3"
                && Convert.ToString(status["filename"]) == "DD2875_rev3.pdf"
                && Convert.ToString(status["sha256"]) == Sha256(third)
                && Equals(row(status, "rev3")["default"], true)
                && Equals(row(status, "blank")["default"], false)
                && File.ReadAllText(path(PortableStorage.SaarTemplateIndexFilename))
                    == "{\"version\":1,\"default\":\"rev3\"}"
                && audited("DD 2875 DEFAULT TEMPLATE: Template\\DD2875_rev3.pdf"),
            "Make Default on an added form writes the index, and the top level then describes that form."
        );
        status = post(new Dictionary<string, object> { { "op", "default" }, { "id", "rev2" } });
        Assert(
            Convert.ToString(status["default"]) == "rev2"
                && Convert.ToString(status["filename"]) == "DD2875_rev2.pdf"
                && Convert.ToString(((Dictionary<string, object>)status["map"])["requester"]) == "B USER SIGNATURE"
                && audited("DD 2875 DEFAULT TEMPLATE: Template\\DD2875_rev2.pdf (2022 revision)"),
            "A stored form can be made the default on its own, and that is audited with its label."
        );

        byte[] blankBefore = File.ReadAllBytes(path("DD2875_Blank.pdf")),
            rev2Before = File.ReadAllBytes(path("DD2875_rev2.pdf"));
        string blankMap = File.ReadAllText(path("DD2875_Blank.json")),
            rev2Map = File.ReadAllText(path("DD2875_rev2.json"));
        byte[] thirdFixed = form("third form fixed");
        var replaced = upload(thirdFixed, "F");
        replaced["id"] = "rev3";
        status = post(replaced);
        Assert(
            File.ReadAllBytes(path("DD2875_rev3.pdf")).SequenceEqual(thirdFixed)
                && Convert.ToString(row(status, "rev3")["sha256"]) == Sha256(thirdFixed)
                && File.ReadAllBytes(path("DD2875_Blank.pdf")).SequenceEqual(blankBefore)
                && File.ReadAllBytes(path("DD2875_rev2.pdf")).SequenceEqual(rev2Before)
                && File.ReadAllText(path("DD2875_Blank.json")) == blankMap
                && File.ReadAllText(path("DD2875_rev2.json")) == rev2Map
                && Convert.ToString(status["default"]) == "rev2"
                && audited(
                    "DD 2875 TEMPLATE REPLACED: Template\\DD2875_rev3.pdf; label (none); SHA-256 " + Sha256(thirdFixed)
                ),
            "Replacing a form by id changes only that pair, and is audited."
        );

        Assert(
            storage.ReadSaarFile(system, null, "rev3").SequenceEqual(thirdFixed)
                && storage.ReadSaarFile(system, null, "blank").SequenceEqual(legacy)
                && storage.ReadSaarFile(system, null, null).SequenceEqual(second)
                && storage.ReadSaarFile(system, null, "").SequenceEqual(second)
                && rejected(
                    () => storage.ReadSaarFile(system, null, "rev9"),
                    "That DD 2875 form is not stored on this system."
                ),
            "Each stored form reads back by id, no id reads the default, and an unknown id is refused."
        );
        Assert(
            rejected(() => storage.ReadSaarFile(system, "../x", "rev2"), "The SAAR request ID is invalid.")
                && rejected(
                    () => storage.ReadSaarFile(system, "bad id", "not a copy"),
                    "The SAAR request ID is invalid."
                )
                && rejected(() => storage.ReadSaarFile(system, "req-1", "rev2"), "The SAAR copy name is invalid."),
            "With a request id the request id is checked first, and a form id is never read as a copy."
        );
        string staged = storage.StageOutlookTemplateAttachment(system, "saar-form");
        Assert(
            Path.GetFileName(staged) == "DD2875_rev2.pdf"
                && File.ReadAllBytes(staged).SequenceEqual(second)
                && storage.SaarFormAttachmentName(system) == "DD2875_rev2.pdf",
            "Outlook attaches the default form and reports it under that form's file name."
        );
        File.Delete(staged);
        Directory.Delete(Path.GetDirectoryName(staged));

        File.AppendAllText(path("DD2875_rev3.pdf"), "% replaced by hand\n");
        status = get();
        Assert(
            Equals(status["configured"], true)
                && Convert.ToString(status["default"]) == "rev2"
                && Convert
                    .ToString(row(status, "rev3")["problem"])
                    .Contains("Template\\DD2875_rev3.pdf changed after it was set up")
                && !row(status, "rev3").ContainsKey("sha256")
                && !row(status, "blank").ContainsKey("problem")
                && !row(status, "rev2").ContainsKey("problem")
                && rejected(() => storage.ReadSaarFile(system, null, "rev3"), "changed after it was set up")
                && rejected(
                    () => post(new Dictionary<string, object> { { "op", "default" }, { "id", "rev3" } }),
                    "Only a stored DD 2875 form with no problem can be the default."
                ),
            "A form replaced by hand shows a problem on its own row only, and cannot be read or made the default."
        );

        File.WriteAllText(path(PortableStorage.SaarTemplateIndexFilename), "{\"version\":1,\"default\":\"rev7\"}");
        status = get();
        Assert(
            Convert.ToString(status["default"]) == "blank"
                && Convert.ToString(status["filename"]) == "DD2875_Blank.pdf"
                && rows(status)
                    .Select(value => Convert.ToString(value["id"]))
                    .SequenceEqual(new[] { "blank", "rev2", "rev3", "rev7" })
                && Convert.ToString(row(status, "rev7")["filename"]) == "DD2875_rev7.pdf"
                && Convert.ToString(row(status, "rev7")["problem"])
                    == "Template\\DD2875_Templates.json names this form as the default, but it is not stored, so DD2875_Blank.pdf is the default instead.",
            "An index naming a missing form falls back to Blank and reports the missing form on its own row."
        );
        File.WriteAllText(path(PortableStorage.SaarTemplateIndexFilename), "{\"version\":1,\"default\":\"rev3\"}");
        status = get();
        Assert(
            Convert.ToString(status["default"]) == "blank"
                && rows(status).Length == 3
                && Convert
                    .ToString(row(status, "rev3")["problem"])
                    .StartsWith(
                        "Template\\DD2875_Templates.json names this form as the default, but it is not usable, so DD2875_Blank.pdf is the default instead. Template\\DD2875_rev3.pdf changed"
                    ),
            "An index naming a broken form falls back and says why on that form's row."
        );
        File.WriteAllText(path(PortableStorage.SaarTemplateIndexFilename), "not json");
        status = get();
        Assert(
            Convert.ToString(status["default"]) == "blank"
                && rows(status).Length == 3
                && rows(status).All(value => Convert.ToString(value["id"]) != "Templates"),
            "An unreadable index falls back to Blank, and the index file is never read as a form."
        );
        File.Delete(path("DD2875_Blank.pdf"));
        status = get();
        Assert(
            Convert.ToString(status["default"]) == "rev2"
                && Convert.ToString(status["filename"]) == "DD2875_rev2.pdf"
                && Convert.ToString(row(status, "blank")["problem"])
                    == "Template\\DD2875_Blank.pdf is missing. Set up the form again.",
            "With Blank unusable and no index the lowest usable revN is the default."
        );
        Assert(
            !LauncherPolicy.ReadOnlyStorageActionAllowed("saar-form", "POST")
                && LauncherPolicy.ReadOnlyStorageActionAllowed("saar-form", "GET")
                && LauncherPolicy.ReadOnlyStorageActionAllowed("saar-file", "GET")
                && LauncherPolicy.StorageActionRequiresLease("saar-form", "POST"),
            "Read-Only Access can list the forms but every change needs Full Access and the lease."
        );

        // An add that stopped after the PDF was written is completed by the same add, not refused as a duplicate.
        foreach (string orphan in new[] { "DD2875_rev2.pdf", "DD2875_Blank.pdf" })
        {
            clear();
            byte[] half = form("half written " + orphan);
            File.WriteAllBytes(path(orphan), half);
            status = post(upload(half, "G"));
            string orphanId = orphan == "DD2875_Blank.pdf" ? "blank" : "rev2";
            Assert(
                rows(status).Length == 1
                    && Convert.ToString(status["default"]) == orphanId
                    && Convert.ToString(row(status, orphanId)["sha256"]) == Sha256(half)
                    && !File.Exists(path("DD2875_rev3.pdf"))
                    && (orphanId == "rev2" || !File.Exists(path("DD2875_rev2.pdf")))
                    && audited("DD 2875 TEMPLATE ADDED: Template\\" + orphan),
                "Adding the form " + orphan + " already holds without its map completes that pair."
            );
        }
        clear();
        File.WriteAllBytes(path("DD2875_rev2.pdf"), first);
        post(upload(second, "B"));
        Assert(
            rejected(
                () =>
                {
                    var replace = upload(first, "H");
                    replace["id"] = "rev3";
                    post(replace);
                },
                "This form is already stored as DD2875_rev2.pdf, which is not usable. Use Replace on that form."
            ),
            "Replacing another form with bytes an unusable form holds points at Replace on that form."
        );

        // The index names rev4, which has no files: an add skips it, and Replace on its row fills it in.
        clear();
        post(upload(first, "A"));
        post(upload(second, "B"));
        File.WriteAllText(path(PortableStorage.SaarTemplateIndexFilename), "{\"version\":1,\"default\":\"rev4\"}");
        File.WriteAllBytes(path("DD2875_Rev5.pdf"), form("hand placed"));
        status = post(upload(third, "E"));
        Assert(
            File.Exists(path("DD2875_rev6.pdf"))
                && !File.Exists(path("DD2875_rev3.pdf"))
                && Convert.ToString(status["default"]) == "blank"
                && Convert.ToString(row(status, "rev4")["problem"]).Contains("but it is not stored"),
            "An add goes after the form the index names and after any revN file in another letter case."
        );
        var fill = upload(form("fills rev4"), "I");
        fill["id"] = "rev4";
        status = post(fill);
        Assert(
            Convert.ToString(status["default"]) == "rev4"
                && !row(status, "rev4").ContainsKey("problem")
                && audited("DD 2875 TEMPLATE ADDED: Template\\DD2875_rev4.pdf"),
            "Replace on the row of a form the index names but that has no files stores that form."
        );
        foreach (string label in new[] { "2022\u202Erevision", "2022\u200Brevision", "x; SHA-256 0", "a\u2028b" })
        {
            var labelled = upload(form("label " + label), "J");
            labelled["label"] = label;
            Assert(
                rejected(() => post(labelled), "up to 80 printable characters, with no semicolon"),
                "The label " + Json.Serialize(label) + " is refused."
            );
        }
        var malformed = upload(Encoding.ASCII.GetBytes("not a pdf at all, just text"), "K");
        malformed["id"] = "rev2";
        Assert(
            rejected(() => post(malformed), "The DD 2875 form does not contain a valid PDF header."),
            "A malformed upload is reported against the uploaded form, not DD2875_Blank.pdf."
        );
        clear();
    }

    private static void RunSaarTemplateCache(PortableStorage storage, string sharedRoot)
    {
        const string system = "mapping-key";
        string templates = Path.Combine(sharedRoot, "Template"),
            pdfPath = Path.Combine(templates, PortableStorage.SaarFormFilename),
            mapPath = Path.Combine(templates, PortableStorage.SaarFormMapFilename);
        Func<string, byte[]> form = tag =>
            Encoding.ASCII.GetBytes("%PDF-1.4\n% " + tag + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
        Func<byte[], Dictionary<string, object>> upload = pdf => new Dictionary<string, object>
        {
            { "pdf", Convert.ToBase64String(pdf) },
            { "sha256", Sha256(pdf) },
            {
                "map",
                new Dictionary<string, object>
                {
                    { "requester", "C USER SIGNATURE" },
                    { "supervisor", "C SUPERVISOR SIGNATURE" },
                    { "isso", "C IAO SIGNATURE" },
                    { "securityManager", "C SECURITY MANAGER SIGNATURE" },
                    { "accountCreated", "C CREATED BY SIGNATURE" },
                }
            },
        };
        Func<Dictionary<string, object>, string> post = request =>
            storage.SaarFormSetting(system, "POST", Encoding.UTF8.GetBytes(Json.Serialize(request)));
        Func<Dictionary<string, object>> get = () =>
            (Dictionary<string, object>)Json.DeserializeObject(storage.SaarFormSetting(system, "GET", null));
        Func<Func<object>, int> reads = action =>
        {
            int before = storage.SaarTemplatePdfReads;
            action();
            return storage.SaarTemplatePdfReads - before;
        };
        Func<Action, bool> refused = action =>
        {
            try
            {
                action();
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        foreach (string file in Directory.GetFiles(templates, "DD2875_*"))
            File.Delete(file);
        byte[] first = form("cached form");
        Assert(
            reads(() => post(upload(first))) == 1
                && reads(() => get()) == 0
                && reads(() => get()) == 0
                && Equals(get()["configured"], true),
            "SAAR Requests reads and hashes a stored form once; later opens reuse it while it is unchanged."
        );
        string staged = null;
        Assert(
            reads(() => staged = storage.StageOutlookTemplateAttachment(system, "saar-form")) == 0
                && reads(() => storage.SaarFormAttachmentName(system)) == 0
                && reads(() => storage.ReadSaarFile(system, null, "")) == 0
                && Sha256(File.ReadAllBytes(staged)) == Sha256(first),
            "An Outlook draft attaches the default form without reading it from the system folder again."
        );
        Directory.Delete(Path.GetDirectoryName(staged), true);
        DateTime written = File.GetLastWriteTimeUtc(pdfPath);
        byte[] tampered = (byte[])first.Clone();
        tampered[tampered.Length - 8] = (byte)'X';
        File.WriteAllBytes(pdfPath, tampered);
        File.SetLastWriteTimeUtc(pdfPath, written);
        Assert(
            Sha256(storage.ReadSaarFile(system, null, "")) == Sha256(first),
            "A form edited without changing its length or time is never served: the bytes handed out match the recorded SHA-256."
        );
        File.SetLastWriteTimeUtc(pdfPath, written.AddMinutes(1));
        Dictionary<string, object> changed = null;
        Assert(
            reads(() => changed = get()) == 1
                && !Equals(changed["configured"], true)
                && Convert.ToString(changed["problem"]).Contains("changed after it was set up")
                && refused(() => storage.ReadSaarFile(system, null, "")),
            "A changed write time makes RAPTOR read the form again, and the edited form is refused."
        );
        post(new Dictionary<string, object>(upload(first)) { { "id", "blank" } });
        Assert(
            Equals(get()["configured"], true) && reads(() => get()) == 0,
            "Replace writes the form straight to the system folder and the next open uses it."
        );
        string mapText = File.ReadAllText(mapPath);
        File.WriteAllText(mapPath, "not json");
        Assert(
            Convert.ToString(get()["problem"]).Contains("is unreadable"),
            "A changed map file is read again even when the PDF is unchanged."
        );
        File.WriteAllText(mapPath, mapText);
        byte[] second = form("second cached form");
        var added = upload(second);
        added["makeDefault"] = true;
        post(added);
        Assert(
            Convert.ToString(get()["default"]) == "rev2" && storage.SaarFormAttachmentName(system) == "DD2875_rev2.pdf",
            "Make Default takes effect at once."
        );
        string aside = templates + "-aside";
        Directory.Move(templates, aside);
        try
        {
            Assert(
                !Equals(get()["configured"], true) && !Directory.Exists(templates),
                "Reading the form status never creates Template in the system folder."
            );
        }
        finally
        {
            Directory.Move(aside, templates);
        }
        foreach (string file in Directory.GetFiles(templates, "DD2875_*"))
            File.Delete(file);
    }

    private static void RunSaarCleanupAfterCommit(string parent)
    {
        string shared = Path.Combine(parent, "saar-cleanup-share"),
            cache = Path.Combine(parent, "saar-cleanup", "mappings.json"),
            copies = Path.Combine(shared, "System", PortableStorage.SaarInProgressDirectoryName);
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\saarcleanup", cache))
        {
            Assert(
                storage.MapForFullSession("system-1", shared, "saar-cleanup-session"),
                "The SAAR cleanup test requires its own isolated editor lease."
            );
            Func<string, string, Dictionary<string, object>> request = (id, status) =>
            {
                var value = new Dictionary<string, object>
                {
                    { "id", id },
                    { "created", "2026-12-01T15:00:00.000Z" },
                    { "createdBy", "Synthetic Operator" },
                    {
                        "person",
                        new Dictionary<string, object>
                        {
                            { "last", "Example" },
                            { "first", "Pat" },
                            { "middle", "" },
                            { "organization", "GOV" },
                            { "email", "pat.example@example.test" },
                            { "designation", "CIV" },
                        }
                    },
                    { "accountType", "General" },
                    { "privilegedTypes", new object[0] },
                    { "justification", "Synthetic access." },
                    { "stage", status == "closed" ? "complete" : "supervisor" },
                    { "stageSince", "2026-12-01T15:00:00.000Z" },
                    { "copies", new object[0] },
                    { "drafts", new object[0] },
                    { "status", status },
                };
                if (status != "open")
                {
                    value["ended"] = "2026-12-02T15:00:00.000Z";
                    value["endedBy"] = "Synthetic Operator";
                }
                if (status == "closed")
                    value["closedArtifact"] = "Example_Pat_(GOV)_GEN_SAAR_02DEC2026.pdf";
                return value;
            };
            DateTime old = DateTime.UtcNow.AddDays(-3);
            foreach (string id in new[] { "req-open", "req-closed", "req-cancelled", "req-unrecorded" })
            {
                string folder = Path.Combine(copies, id);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "01.pdf"), "%PDF-1.4\n%%EOF\n");
                File.WriteAllText(Path.Combine(folder, "01.pdf.sha256"), new string('a', 64));
                foreach (string file in Directory.GetFiles(folder))
                    File.SetLastWriteTimeUtc(file, old);
                Directory.SetLastWriteTimeUtc(folder, old);
            }
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("cleanup@example.mil"));
            ((Dictionary<string, object>)((object[])database["systems"])[0])["saarRequests"] = new object[]
            {
                request("req-open", "open"),
                request("req-closed", "closed"),
                request("req-cancelled", "cancelled"),
            };
            byte[] commit = Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "saar" } })
            );
            storage.SaveSystemState("system-1", commit);
            Assert(
                Directory.Exists(Path.Combine(copies, "req-closed"))
                    && Directory.Exists(Path.Combine(copies, "req-cancelled")),
                "Saving locally removes nothing from the system folder; ended requests keep their copies until Commit."
            );
            storage.PublishWorkspace("system-1", commit);
            Assert(
                !Directory.Exists(Path.Combine(copies, "req-closed"))
                    && !Directory.Exists(Path.Combine(copies, "req-cancelled"))
                    && Directory.Exists(Path.Combine(copies, "req-open"))
                    && Directory.Exists(Path.Combine(copies, "req-unrecorded"))
                    && storage
                        .ReadAuditLogs("system-1")
                        .Contains("SAAR COPIES REMOVED: 2 ended requests no longer open"),
                "After Commit publishes the record, only requests it records as closed or cancelled lose their copies; open requests and folders with no record keep theirs."
            );
        }
    }

    // Local-first PR 7: SAAR copies are kept in the local copy and published at Session Commit.
    private static void RunSaarCopiesLocal(string parent)
    {
        string shared = Path.Combine(parent, "saar-local-share"),
            cache = Path.Combine(parent, "saar-local", "mappings.json"),
            copies = Path.Combine(shared, "System", PortableStorage.SaarInProgressDirectoryName);
        Directory.CreateDirectory(shared);
        Func<string, byte[]> pdf = text =>
            Encoding.ASCII.GetBytes("%PDF-1.4\n% " + text + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
        Func<string, string, Dictionary<string, object>> copy = (filename, hash) =>
            new Dictionary<string, object>
            {
                { "filename", filename },
                { "sha256", hash },
                { "received", "2026-12-01T16:00:00.000Z" },
                { "receivedBy", "Synthetic Operator" },
                { "signedStages", new object[0] },
            };
        Func<string, string, object[], Dictionary<string, object>> request = (id, status, list) =>
        {
            var value = new Dictionary<string, object>
            {
                { "id", id },
                { "created", "2026-12-01T15:00:00.000Z" },
                { "createdBy", "Synthetic Operator" },
                {
                    "person",
                    new Dictionary<string, object>
                    {
                        { "last", "Example" },
                        { "first", "Pat" },
                        { "middle", "" },
                        { "organization", "GOV" },
                        { "email", "pat.example@example.test" },
                        { "designation", "CIV" },
                    }
                },
                { "accountType", "General" },
                { "privilegedTypes", new object[0] },
                { "justification", "Synthetic access." },
                { "stage", "supervisor" },
                { "stageSince", "2026-12-01T15:00:00.000Z" },
                { "copies", list },
                { "drafts", new object[0] },
                { "status", status },
            };
            if (status != "open")
            {
                value["ended"] = "2026-12-02T15:00:00.000Z";
                value["endedBy"] = "Synthetic Operator";
            }
            return value;
        };
        Func<Dictionary<string, object>[], string> database = requests =>
        {
            var value = (Dictionary<string, object>)Json.DeserializeObject(Database("saar-local@example.mil"));
            ((Dictionary<string, object>)((object[])value["systems"])[0])["saarRequests"] = requests
                .Cast<object>()
                .ToArray();
            return Json.Serialize(value);
        };
        Func<string, byte[]> commitBody = text =>
            Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object> { { "database", Json.DeserializeObject(text) }, { "csv", "saar" } }
                )
            );
        Func<Action, string> failure = action =>
        {
            try
            {
                action();
                return "";
            }
            catch (Exception error)
            {
                return error.GetType().Name + ": " + error.Message;
            }
        };
        using (var storage = new PortableStorage("DOMAIN\\saarlocal", cache))
        {
            Assert(
                storage.MapForFullSession("system-1", shared, "saar-local-session"),
                "The local SAAR copy test requires its own isolated editor lease."
            );
            storage.PublishWorkspace("system-1", commitBody(database(new Dictionary<string, object>[0])));
            string workspace = storage.LocalWorkspacePath("system-1"),
                local = Path.Combine(workspace, "System", PortableStorage.SaarInProgressDirectoryName);
            Func<int> waiting = () =>
                Convert.ToInt32(
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(
                                storage.WorkspaceStatus(
                                    "system-1",
                                    Encoding.UTF8.GetBytes("{\"stateHash\":\"" + new string('a', 64) + "\"}")
                                )
                            )
                    )["pendingSaarCopyCount"],
                    CultureInfo.InvariantCulture
                );

            // Storing, reading, staging for Outlook and the status poll touch nothing in the system folder.
            byte[] first = pdf("requester signed"),
                second = pdf("sponsor signed");
            ShareTouchProbe.Start();
            var stored =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.StoreSaarCopy("system-1", "req-a", Sha256(first), first, "0"));
            storage.StoreSaarCopy("system-1", "req-a", Sha256(second), second, "1");
            byte[] read = storage.ReadSaarFile("system-1", "req-a", "02.pdf", Sha256(second));
            string staged = storage.StageOutlookSaarCopyAttachment(
                "system-1",
                "req-a",
                "01.pdf",
                "Example_Pat_(GOV)_SAAR_copy_01.pdf",
                Sha256(first)
            );
            int pending = waiting();
            string[] touches = ShareTouchProbe.Stop(shared);
            Assert(
                touches.Length == 0,
                "Storing, reading and attaching a SAAR copy and the status poll must make no system-folder operation: "
                    + String.Join("; ", touches)
            );
            Assert(
                Convert.ToString(stored["filename"]) == "01.pdf"
                    && read.SequenceEqual(second)
                    && File.ReadAllBytes(staged).SequenceEqual(first)
                    && pending == 2
                    && File.Exists(Path.Combine(local, "req-a", "02.pdf.sha256"))
                    && !Directory.Exists(copies),
                "Copies are stored, read and attached from the local copy and wait for Commit."
            );
            File.Delete(staged);
            Directory.Delete(Path.GetDirectoryName(staged));
            Assert(
                Convert.ToString(
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(
                                storage.StoreSaarCopy("system-1", "req-b", Sha256(first), first, "4")
                            )
                    )["filename"]
                ) == "05.pdf",
                "Numbering follows the copies the request records as well as the local folder, without listing the system folder."
            );
            Directory.Delete(Path.Combine(local, "req-b"), true);

            // Read-Only on the same Windows profile never sees a copy that is not committed.
            using (var readOnly = new PortableStorage("DOMAIN\\saarlocal", cache))
            {
                readOnly.Map("system-1", shared);
                Assert(
                    failure(() => readOnly.ReadSaarFile("system-1", "req-a", "01.pdf", Sha256(first)))
                        .StartsWith("FileNotFoundException", StringComparison.Ordinal),
                    "Read-Only reads SAAR copies only from the system folder."
                );
            }

            string withCopies = database(
                new[]
                {
                    request(
                        "req-a",
                        "open",
                        new object[] { copy("01.pdf", Sha256(first)), copy("02.pdf", Sha256(second)) }
                    ),
                }
            );
            string manifest = Path.Combine(shared, "System", "information-system-user-tracker.json");

            // A crash after the first copy is published leaves the records unchanged; the retry finishes and does not
            // write a copy the system folder already has with the same SHA-256.
            string before = File.ReadAllText(manifest);
            PortableStorage.FailAfterStageForTests = "commit-saar-copy-published";
            string interrupted = failure(() => storage.PublishWorkspace("system-1", commitBody(withCopies)));
            Assert(
                interrupted.Contains("Injected interruption")
                    && File.ReadAllBytes(Path.Combine(copies, "req-a", "01.pdf")).SequenceEqual(first)
                    && !File.Exists(Path.Combine(copies, "req-a", "02.pdf"))
                    && File.ReadAllText(manifest) == before,
                "An interrupted Commit publishes copies before the records: " + interrupted
            );
            File.Delete(Path.Combine(local, "req-a", "01.pdf.published"));
            ShareTouchProbe.Start();
            var published =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.PublishWorkspace("system-1", commitBody(withCopies)));
            string[] retryWrites = ShareTouchProbe
                .Stop(shared)
                .Where(item => item.StartsWith("write ", StringComparison.Ordinal) && item.Contains("req-a"))
                .ToArray();
            Assert(
                Convert.ToInt32(published["publishedSaarCopies"], CultureInfo.InvariantCulture) == 1
                    && retryWrites.Length == 2
                    && retryWrites.All(item => item.Contains("02.pdf"))
                    && File.ReadAllBytes(Path.Combine(copies, "req-a", "02.pdf")).SequenceEqual(second)
                    && File.ReadAllText(Path.Combine(copies, "req-a", "02.pdf.sha256")) == Sha256(second) + "  02.pdf\n"
                    && waiting() == 0
                    && File.Exists(Path.Combine(local, "req-a", "01.pdf")),
                "The retry skips the copy already published and writes only the other one: "
                    + String.Join("; ", retryWrites)
            );
            Assert(
                !storage.ReadAuditLogs("system-1").Contains("SAAR COPY STORED"),
                "Storing a copy writes no audit line to the system folder."
            );

            // A local copy that no longer matches the request's SHA-256 is not served; the system folder's copy is.
            File.WriteAllBytes(Path.Combine(local, "req-a", "02.pdf"), pdf("edited locally"));
            Assert(
                storage.ReadSaarFile("system-1", "req-a", "02.pdf", Sha256(second)).SequenceEqual(second),
                "A wrong local copy falls back to the system folder."
            );
            File.WriteAllBytes(Path.Combine(local, "req-a", "02.pdf"), second);

            // A different file under a name the committed records refer to fails closed; one no record refers to is
            // replaced.
            byte[] third = pdf("ISSM signed"),
                other = pdf("another computer");
            File.WriteAllBytes(Path.Combine(copies, "req-a", "03.pdf"), other);
            string referenced = database(
                new[]
                {
                    request(
                        "req-a",
                        "open",
                        new object[]
                        {
                            copy("01.pdf", Sha256(first)),
                            copy("02.pdf", Sha256(second)),
                            copy("03.pdf", Sha256(other)),
                        }
                    ),
                }
            );
            storage.PublishWorkspace("system-1", commitBody(referenced));
            storage.StoreSaarCopy("system-1", "req-a", Sha256(third), third, "2");
            string collision = database(
                new[]
                {
                    request(
                        "req-a",
                        "open",
                        new object[]
                        {
                            copy("01.pdf", Sha256(first)),
                            copy("02.pdf", Sha256(second)),
                            copy("03.pdf", Sha256(third)),
                        }
                    ),
                }
            );
            string beforeCollision = File.ReadAllText(manifest);
            string collided = failure(() => storage.PublishWorkspace("system-1", commitBody(collision)));
            Assert(
                collided.StartsWith("IOException", StringComparison.Ordinal)
                    && collided.Contains("03.pdf")
                    && File.ReadAllBytes(Path.Combine(copies, "req-a", "03.pdf")).SequenceEqual(other)
                    && File.ReadAllText(manifest) == beforeCollision
                    && storage.ReadRecoveryCenter("system-1").Contains("saar-copy-publish"),
                "A different copy under a referenced name must fail closed before the records change: " + collided
            );
            byte[] orphan = pdf("left by an older version");
            Directory.CreateDirectory(Path.Combine(copies, "req-c"));
            File.WriteAllBytes(Path.Combine(copies, "req-c", "01.pdf"), orphan);
            storage.StoreSaarCopy("system-1", "req-c", Sha256(first), first, "0");
            // req-a's 03.pdf is set aside by the record no longer naming it; req-d starts and ends in this session.
            storage.StoreSaarCopy("system-1", "req-d", Sha256(first), first, "0");
            string ended = database(
                new[]
                {
                    request(
                        "req-a",
                        "open",
                        new object[] { copy("01.pdf", Sha256(first)), copy("02.pdf", Sha256(second)) }
                    ),
                    request("req-c", "open", new object[] { copy("01.pdf", Sha256(first)) }),
                    request("req-d", "cancelled", new object[] { copy("01.pdf", Sha256(first)) }),
                }
            );
            string endedResult = failure(() => storage.PublishWorkspace("system-1", commitBody(ended)));
            Assert(
                endedResult == ""
                    && File.ReadAllBytes(Path.Combine(copies, "req-c", "01.pdf")).SequenceEqual(first)
                    && !Directory.Exists(Path.Combine(copies, "req-d"))
                    && !Directory.Exists(Path.Combine(local, "req-d")),
                "An unreferenced file is replaced, and a request that started and ended in the session is never published: "
                    + endedResult
            );

            // An unreferenced local copy stops counting as waiting after an hour and is removed after the grace period.
            string stray = Path.Combine(local, "req-a", "03.pdf");
            File.SetLastWriteTimeUtc(stray, DateTime.UtcNow.AddHours(-2));
            Directory.CreateDirectory(Path.Combine(local, "req-gone"));
            File.WriteAllBytes(Path.Combine(local, "req-gone", "01.pdf"), first);
            File.SetLastWriteTimeUtc(Path.Combine(local, "req-gone", "01.pdf"), DateTime.UtcNow.AddDays(-15));
            Directory.CreateDirectory(Path.Combine(local, "req-young"));
            File.WriteAllBytes(Path.Combine(local, "req-young", "01.pdf"), first);
            storage.PublishWorkspace("system-1", commitBody(ended));
            Assert(
                File.Exists(stray + ".held")
                    && !Directory.Exists(Path.Combine(local, "req-gone"))
                    && Directory.Exists(Path.Combine(local, "req-young"))
                    && !Directory.Exists(Path.Combine(copies, "req-gone")),
                "Orphan local copies are held, then purged after the grace period; a young one is kept."
            );
            Directory.Delete(Path.Combine(local, "req-young"), true);
            Assert(waiting() == 0, "Held and published copies no longer wait for Commit.");

            // After a reopen that pulls records where another computer committed a different 02.pdf, the local copy is
            // quarantined and never served.
            byte[] theirs = pdf("their copy two");
            File.WriteAllBytes(Path.Combine(copies, "req-c", "02.pdf"), theirs);
            File.WriteAllText(Path.Combine(copies, "req-c", "02.pdf.sha256"), Sha256(theirs) + "  02.pdf\n");
            storage.StoreSaarCopy("system-1", "req-c", Sha256(second), second, "1");
            storage.SaveManifest(
                "system-1",
                database(
                    new[]
                    {
                        request(
                            "req-a",
                            "open",
                            new object[] { copy("01.pdf", Sha256(first)), copy("02.pdf", Sha256(second)) }
                        ),
                        request(
                            "req-c",
                            "open",
                            new object[] { copy("01.pdf", Sha256(first)), copy("02.pdf", Sha256(theirs)) }
                        ),
                    }
                )
            );
            storage.FinalizeMappedBackups();
            storage.VerifyLatest("system-1", "system-1");
            Assert(
                !File.Exists(Path.Combine(local, "req-c", "02.pdf"))
                    && Directory
                        .GetFiles(
                            Path.Combine(workspace, "System", PortableStorage.SaarQuarantineDirectoryName, "req-c"),
                            "02-*.pdf"
                        )
                        .Length == 1
                    && storage.ReadRecoveryCenter("system-1").Contains("saar-copy-quarantine")
                    && storage.ReadSaarFile("system-1", "req-c", "02.pdf", Sha256(theirs)).SequenceEqual(theirs),
                "A local copy that differs from the pulled record is quarantined, and the committed copy is served."
            );

            // A copy the records name that is in neither the local copy nor the system folder fails closed at every
            // Commit, not only the first: a local copy that changed is quarantined by Commit 1, and Commit 2 must not
            // write records naming it.
            byte[] fourth = pdf("information owner signed");
            Func<object[], string> withC = extra =>
                database(
                    new[]
                    {
                        request(
                            "req-a",
                            "open",
                            new object[] { copy("01.pdf", Sha256(first)), copy("02.pdf", Sha256(second)) }
                        ),
                        request(
                            "req-c",
                            "open",
                            new object[] { copy("01.pdf", Sha256(first)), copy("02.pdf", Sha256(theirs)) }
                                .Concat(extra)
                                .ToArray()
                        ),
                    }
                );
            Assert(
                Convert.ToString(
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(
                                storage.StoreSaarCopy("system-1", "req-c", Sha256(fourth), fourth, "2")
                            )
                    )["filename"]
                ) == "03.pdf",
                "The next req-c copy is 03.pdf."
            );
            File.WriteAllBytes(Path.Combine(local, "req-c", "03.pdf"), pdf("changed on disk"));
            string lostRecords = withC(new object[] { copy("03.pdf", Sha256(fourth)) }),
                beforeLost = File.ReadAllText(manifest);
            string lost1 = failure(() => storage.PublishWorkspace("system-1", commitBody(lostRecords)));
            string lost2 = failure(() => storage.PublishWorkspace("system-1", commitBody(lostRecords)));
            Assert(
                lost1.Contains("no longer matches")
                    && !File.Exists(Path.Combine(local, "req-c", "03.pdf"))
                    && lost2.StartsWith("IOException", StringComparison.Ordinal)
                    && lost2.Contains("neither the local copy nor the system folder")
                    && lost2.Contains(PortableStorage.SaarQuarantineDirectoryName)
                    && !File.Exists(Path.Combine(copies, "req-c", "03.pdf"))
                    && File.ReadAllText(manifest) == beforeLost,
                "A copy lost after Commit 1 quarantined it must also stop Commit 2 before the records change: "
                    + lost1
                    + " | "
                    + lost2
            );
            // Putting the original file back lets the Commit publish it.
            File.WriteAllBytes(Path.Combine(local, "req-c", "03.pdf"), fourth);
            Assert(
                failure(() => storage.PublishWorkspace("system-1", commitBody(lostRecords))) == ""
                    && File.ReadAllBytes(Path.Combine(copies, "req-c", "03.pdf")).SequenceEqual(fourth),
                "The original file put back is published at the next Commit."
            );

            // A published marker for a copy whose records were never committed is not trusted: the share is checked
            // again, and a different file an uncommitted session left there is replaced.
            byte[] fifth = pdf("security manager signed");
            storage.StoreSaarCopy("system-1", "req-c", Sha256(fifth), fifth, "3");
            string fifthRecords = withC(new object[] { copy("03.pdf", Sha256(fourth)), copy("04.pdf", Sha256(fifth)) });
            PortableStorage.FailAfterStageForTests = "commit-saar-copy-published";
            string fifthInterrupted = failure(() => storage.PublishWorkspace("system-1", commitBody(fifthRecords)));
            File.WriteAllBytes(Path.Combine(copies, "req-c", "04.pdf"), pdf("another session"));
            string fifthRetry = failure(() => storage.PublishWorkspace("system-1", commitBody(fifthRecords)));
            Assert(
                fifthInterrupted.Contains("Injected interruption")
                    && File.Exists(Path.Combine(local, "req-c", "04.pdf.published"))
                    && fifthRetry == ""
                    && File.ReadAllBytes(Path.Combine(copies, "req-c", "04.pdf")).SequenceEqual(fifth),
                "A marker for a copy the committed records do not name must not skip the check: " + fifthRetry
            );

            // A copy whose local copy is gone counts when the system folder already holds it with the same SHA-256.
            byte[] sixth = pdf("account creator signed");
            storage.StoreSaarCopy("system-1", "req-c", Sha256(sixth), sixth, "4");
            string sixthRecords = withC(
                new object[]
                {
                    copy("03.pdf", Sha256(fourth)),
                    copy("04.pdf", Sha256(fifth)),
                    copy("05.pdf", Sha256(sixth)),
                }
            );
            PortableStorage.FailAfterStageForTests = "commit-saar-copy-published";
            failure(() => storage.PublishWorkspace("system-1", commitBody(sixthRecords)));
            foreach (string suffix in new[] { "", ".sha256", ".published" })
                File.Delete(Path.Combine(local, "req-c", "05.pdf" + suffix));
            var sixthResult =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.PublishWorkspace("system-1", commitBody(sixthRecords)));
            Assert(
                Convert.ToInt32(sixthResult["publishedSaarCopies"], CultureInfo.InvariantCulture) == 0
                    && storage.ReadManifest("system-1").Contains(Sha256(sixth))
                    && storage.ReadSaarFile("system-1", "req-c", "05.pdf", Sha256(sixth)).SequenceEqual(sixth),
                "A copy already in the system folder lets the Commit go on without its local copy."
            );

            // A Commit refused because the records in the system folder changed writes no copy.
            storage.StoreSaarCopy("system-1", "req-r", Sha256(first), first, "0");
            storage.SaveSystemState(
                "system-1",
                commitBody(database(new[] { request("req-r", "open", new object[] { copy("01.pdf", Sha256(first)) }) }))
            );
            storage.SaveManifest("system-1", Database("someone-else@example.mil"));
            string refused = failure(() =>
                storage.PublishWorkspace(
                    "system-1",
                    commitBody(
                        database(new[] { request("req-r", "open", new object[] { copy("01.pdf", Sha256(first)) }) })
                    )
                )
            );
            Assert(
                refused.Contains("changed during this session") && !Directory.Exists(Path.Combine(copies, "req-r")),
                "A refused Commit must write no SAAR copy to the system folder: " + refused
            );
        }
    }

    private static void RunIndividualEmailCc()
    {
        Func<Action, bool> rejected = action =>
        {
            try
            {
                action();
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        Assert(
            OutlookDraftFallback.NormalizeCc("", "user@example.test") == ""
                && OutlookDraftFallback.NormalizeCc("  ", "") == "",
            "An empty CC list is allowed and stays empty."
        );
        Assert(
            OutlookDraftFallback.NormalizeCc(
                "isso@example.test; ISSO@example.test;user@example.test; issm@example.test",
                "user@example.test"
            ) == "isso@example.test; issm@example.test",
            "CC must drop duplicates and the To address while keeping order."
        );
        Assert(
            rejected(() => OutlookDraftFallback.NormalizeCc("isso@example.test", "")),
            "CC is allowed only on a draft with a To recipient, never on a BCC batch."
        );
        Assert(
            rejected(() => OutlookDraftFallback.NormalizeCc("not-an-address", "user@example.test"))
                && rejected(() =>
                    OutlookDraftFallback.NormalizeCc("isso@example.test\r\nBcc: x@example.test", "user@example.test")
                ),
            "Invalid or header-injecting CC addresses must be rejected."
        );
        Assert(
            rejected(() =>
                OutlookDraftFallback.NormalizeCc(
                    String.Join(";", Enumerable.Range(1, 21).Select(index => "contact" + index + "@example.test")),
                    "user@example.test"
                )
            ),
            "At most 20 CC addresses are allowed."
        );
        string eml = Encoding.UTF8.GetString(
            OutlookDraftFallback.BuildEml(
                "user@example.test",
                new string[0],
                "Subject",
                "<p>Body</p>",
                new string[0],
                "isso@example.test; issm@example.test"
            )
        );
        Assert(
            eml.Contains("\r\nTo: user@example.test\r\n")
                && eml.Contains("\r\nCc: isso@example.test, issm@example.test\r\n")
                && !eml.Contains("Bcc:"),
            "The fallback draft must carry the CC header. Result: " + eml.Substring(0, Math.Min(300, eml.Length))
        );
        Assert(
            !Encoding
                .UTF8.GetString(
                    OutlookDraftFallback.BuildEml(
                        "user@example.test",
                        new string[0],
                        "Subject",
                        "<p>Body</p>",
                        new string[0]
                    )
                )
                .Contains("Cc:"),
            "A draft without CC must not carry a CC header."
        );
    }

    private static void RunStorageEnumerationFuzz(string parent)
    {
        string fuzzRoot = Path.Combine(parent, "Storage Fuzz (Mapped), Unicode-\u00e9");
        Directory.CreateDirectory(fuzzRoot);
        string[] organizations =
        {
            "GDMS",
            "NGC",
            "LM",
            "GOV",
            "Boeing",
            "Org With Spaces",
            "Org_(Mixed)",
            "Org-\u00e9",
        };
        string[] separators = { "_", "__", " ", "   ", ", " };
        var random = new Random(0x53a91f27);
        const int total = 800;
        for (int index = 0; index < total; index++)
        {
            string organization = organizations[index % organizations.Length];
            string directory = Path.Combine(
                fuzzRoot,
                organization,
                "Layer " + (index % 4).ToString(),
                "Batch_" + (index % 31).ToString("00")
            );
            Directory.CreateDirectory(directory);
            string separator = separators[index % separators.Length];
            string stem =
                "Last"
                + index.ToString("0000")
                + separator
                + "First"
                + index.ToString("0000")
                + separator
                + "("
                + organization
                + ")"
                + separator
                + (index % 2 == 0 ? "DoD Cyber Cert" : "GEN User Agreement")
                + separator
                + "26AUG2026";
            switch (index % 4)
            {
                case 0:
                    File.WriteAllBytes(Path.Combine(directory, stem + ".pdf"), PdfBytes());
                    break;
                case 1:
                    File.WriteAllBytes(
                        Path.Combine(directory, stem + ".pdf.zip"),
                        EvidenceZip(stem + ".pdf", PdfBytes())
                    );
                    break;
                case 2:
                    var invalid = new byte[32 + random.Next(224)];
                    random.NextBytes(invalid);
                    File.WriteAllBytes(Path.Combine(directory, stem + ".pdf"), invalid);
                    break;
                default:
                    File.WriteAllText(Path.Combine(directory, stem + ".txt"), "Not evidence", Encoding.UTF8);
                    break;
            }
        }

        string cache = Path.Combine(parent, "storage-fuzz-mappings.json");
        using (var fuzzStorage = new PortableStorage("DOMAIN\\fuzz-operator", cache))
        {
            fuzzStorage.Map("fuzz-system", fuzzRoot);
            object[] nativeItems;
            try
            {
                PortableStorage.ForceNativeEnumerationForTests = true;
                nativeItems = (object[])Json.DeserializeObject(fuzzStorage.Scan("fuzz-system", "fuzz-rules", true));
            }
            finally
            {
                PortableStorage.ForceNativeEnumerationForTests = false;
            }
            Assert(
                nativeItems.Length == total,
                "Native enumeration fuzz should return every generated file exactly once."
            );
            int nativeAccepted = nativeItems
                .Cast<Dictionary<string, object>>()
                .Count(item => Convert.ToBoolean(item["accepted"]));
            string firstNativeError = String.Join(
                " | ",
                nativeItems
                    .Cast<Dictionary<string, object>>()
                    .Where(item => !Convert.ToBoolean(item["accepted"]))
                    .Select(item => Convert.ToString(item["error"]))
                    .Where(message => !String.IsNullOrWhiteSpace(message))
                    .Distinct()
                    .Take(3)
            );
            Assert(
                nativeAccepted == total / 2,
                "Native enumeration fuzz should accept only the valid PDF and PDF-in-ZIP cases; accepted "
                    + nativeAccepted.ToString()
                    + " of "
                    + total.ToString()
                    + ". Errors: "
                    + firstNativeError
            );

            string localFuzzRoot = fuzzStorage.LocalWorkspacePath("fuzz-system");
            foreach (
                string source in Directory
                    .EnumerateFiles(fuzzRoot, "*", SearchOption.AllDirectories)
                    .Where(file =>
                        !file.StartsWith(Path.Combine(fuzzRoot, "System"), StringComparison.OrdinalIgnoreCase)
                    )
            )
            {
                string destination = Path.Combine(localFuzzRoot, source.Substring(fuzzRoot.Length + 1));
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                File.Copy(source, destination, true);
            }
            fuzzStorage.Scan("fuzz-system", "fuzz-rules", false);
            object[] incrementalItems = (object[])
                Json.DeserializeObject(fuzzStorage.Scan("fuzz-system", "fuzz-rules", false));
            Assert(
                incrementalItems.Length == total,
                "Incremental managed enumeration should return the same complete fuzz corpus."
            );
            Assert(
                incrementalItems.Cast<Dictionary<string, object>>().Count(item => Convert.ToBoolean(item["unchanged"]))
                    == total * 3 / 4,
                "Incremental Sync should reuse validation for every unchanged PDF or ZIP while leaving irrelevant extensions uncached."
            );

            object[] repeatedNativeItems;
            try
            {
                PortableStorage.ForceNativeEnumerationForTests = true;
                repeatedNativeItems = (object[])
                    Json.DeserializeObject(fuzzStorage.Scan("fuzz-system", "fuzz-rules", false));
            }
            finally
            {
                PortableStorage.ForceNativeEnumerationForTests = false;
            }
            Assert(
                repeatedNativeItems.Length == total
                    && repeatedNativeItems
                        .Cast<Dictionary<string, object>>()
                        .Count(item => Convert.ToBoolean(item["accepted"]))
                        == total / 2,
                "Repeated native enumeration should remain deterministic after the shared Sync index exists."
            );

            object[] shellItems;
            try
            {
                PortableStorage.ForceShellEnumerationForTests = true;
                shellItems = (object[])Json.DeserializeObject(fuzzStorage.Scan("fuzz-system", "fuzz-rules", false));
            }
            finally
            {
                PortableStorage.ForceShellEnumerationForTests = false;
            }
            Assert(
                shellItems.Length == total,
                "Windows Explorer namespace enumeration should return every generated file exactly once; returned "
                    + shellItems.Length.ToString()
                    + " of "
                    + total.ToString()
                    + "."
            );
            Assert(
                shellItems.Cast<Dictionary<string, object>>().Count(item => Convert.ToBoolean(item["accepted"]))
                    == total / 2,
                "Windows Explorer namespace enumeration should preserve evidence validation results."
            );
            Assert(
                shellItems
                    .Cast<Dictionary<string, object>>()
                    .All(item => Convert.ToString(item["path"]).IndexOf("..", StringComparison.Ordinal) < 0),
                "Windows Explorer namespace enumeration must not return paths outside the mapped root."
            );
        }
    }

    private static void RunLocalDatabaseScanBoundary(string parent)
    {
        string root = Path.Combine(parent, "local-boundary-share"),
            cache = Path.Combine(parent, "local-boundary", "mappings.json");
        Directory.CreateDirectory(root);
        using (var storage = new PortableStorage("DOMAIN\\local-boundary", cache))
        {
            storage.Map("local-boundary", root);
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("local@example.mil"));
            var user = (Dictionary<string, object>)((object[])database["users"])[0];
            user["disabled"] = true;
            string disabledName = "Shaw_Vivian_(GOV)_GEN_SAAR_DISABLED_24AUG2026.pdf.zip",
                archived = "Organizations/GOV/GOV SAAR Archive/" + disabledName;
            user["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", disabledName },
                    { "path", archived },
                },
            };
            storage.SaveSystemState(
                "local-boundary",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object> { { "database", database }, { "csv", "local database" } }
                    )
                )
            );
            Func<object, object> reverseKeys = null;
            reverseKeys = value =>
            {
                var map = value as Dictionary<string, object>;
                if (map != null)
                {
                    var reversed = new Dictionary<string, object>();
                    foreach (KeyValuePair<string, object> pair in map.Reverse())
                        reversed[pair.Key] = reverseKeys(pair.Value);
                    return reversed;
                }
                var list = value as object[];
                return list != null ? list.Select(reverseKeys).ToArray() : value;
            };
            string localDatabasePath = Path.Combine(
                storage.LocalWorkspacePath("local-boundary"),
                "System",
                "information-system-user-tracker.local.json"
            );
            DateTime localDatabaseWritten = File.GetLastWriteTimeUtc(localDatabasePath);
            string localDatabaseText = File.ReadAllText(localDatabasePath);
            var reorderedSave =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.SaveSystemState(
                            "local-boundary",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(
                                    new Dictionary<string, object>
                                    {
                                        { "database", reverseKeys(database) },
                                        { "csv", "local database" },
                                    }
                                )
                            )
                        )
                    );
            Assert(
                Convert.ToBoolean(reorderedSave["unchanged"])
                    && File.GetLastWriteTimeUtc(localDatabasePath) == localDatabaseWritten
                    && File.ReadAllText(localDatabasePath) == localDatabaseText,
                "Saving the same records with a different field order must not rewrite the local database."
            );
            var changedDatabase = (Dictionary<string, object>)reverseKeys(database);
            ((Dictionary<string, object>)((object[])changedDatabase["users"])[0])["email"] =
                "changed-local@example.mil";
            var changedSave =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.SaveSystemState(
                            "local-boundary",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(
                                    new Dictionary<string, object>
                                    {
                                        { "database", changedDatabase },
                                        { "csv", "local database" },
                                    }
                                )
                            )
                        )
                    );
            Assert(
                !Convert.ToBoolean(changedSave["unchanged"])
                    && File.ReadAllText(localDatabasePath) != localDatabaseText,
                "A real record change must still be saved. Result: " + Json.Serialize(changedSave)
            );
            storage.SaveSystemState(
                "local-boundary",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object> { { "database", database }, { "csv", "local database" } }
                    )
                )
            );
            string local = storage.LocalWorkspacePath("local-boundary"),
                incoming = Path.Combine(local, "Organizations", "GOV"),
                localName = "Local_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf";
            File.WriteAllBytes(Path.Combine(incoming, localName), PdfBytes());
            string sharedOnly = "Shared_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf",
                sharedDirectory = Path.Combine(root, "Organizations", "GOV", "GOV DoD Cyber Cert");
            Directory.CreateDirectory(sharedDirectory);
            File.WriteAllBytes(Path.Combine(sharedDirectory, sharedOnly), PdfBytes());
            string manualOrganization = "MANUAL_ORG",
                manualOrganizationDirectory = Path.Combine(local, "Organizations", manualOrganization);
            Directory.CreateDirectory(manualOrganizationDirectory);
            Directory.CreateDirectory(Path.Combine(manualOrganizationDirectory, "Nested Organization"));
            Directory.CreateDirectory(Path.Combine(local, "Organizations", "SAAR"));
            int networkEnumerations = 0;
            PortableStorage.DirectoryEnumerationForTests = delegate(string directory)
            {
                if (
                    directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(directory, root, StringComparison.OrdinalIgnoreCase)
                )
                {
                    networkEnumerations++;
                    throw new IOException("Routine lookup attempted shared-folder enumeration.");
                }
            };
            try
            {
                string working = storage.ReadWorkingManifest("local-boundary");
                Assert(
                    working.Contains("local@example.mil")
                        && working.Contains(disabledName)
                        && working.Contains("\"disabled\":true"),
                    "Disabled state and archived evidence associations must come from the protected local JSON database."
                );
                Assert(
                    storage.ListOrganizations("local-boundary").Contains("GOV"),
                    "Organization scope must load from local JSON and local workspace folders."
                );
                string[] localOrganizations = (string[])
                    Json.Deserialize(storage.ListOrganizations("local-boundary"), typeof(string[]));
                Assert(
                    localOrganizations.Contains(manualOrganization)
                        && !localOrganizations.Contains("Nested Organization")
                        && !localOrganizations.Contains("SAAR"),
                    "A manually created local organization must be discovered even when absent from JSON; nested and reserved folders must remain excluded."
                );
                Assert(
                    Directory.Exists(Path.Combine(manualOrganizationDirectory, manualOrganization + " Complete"))
                        && !Directory.Exists(Path.Combine(manualOrganizationDirectory, manualOrganization + " Rework")),
                    "A discovered local organization must receive its Complete folder and no Rework folder."
                );
                Assert(
                    !storage.ReadWorkingManifest("local-boundary").Contains(manualOrganization),
                    "Local organization discovery must not invent user records or rewrite the JSON database."
                );
                // Organization folders follow the working database without re-reading it on every listing: a saved change that
                // adds an organization lists it, and a deleted folder of a known organization is recreated.
                var withNewOrganization = (Dictionary<string, object>)Json.DeserializeObject(Json.Serialize(database));
                var addedUser =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(Json.Serialize(((object[])withNewOrganization["users"])[0]));
                addedUser["id"] = "user-new-org";
                addedUser["organization"] = "NEWORG";
                addedUser["email"] = "neworg@example.mil";
                addedUser["disabled"] = false;
                addedUser["artifacts"] = new object[0];
                withNewOrganization["users"] = ((object[])withNewOrganization["users"])
                    .Concat(new object[] { addedUser })
                    .ToArray();
                storage.SaveSystemState(
                    "local-boundary",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "database", withNewOrganization },
                                { "csv", "local database" },
                            }
                        )
                    )
                );
                string newOrganizationDirectory = Path.Combine(local, "Organizations", "NEWORG");
                Assert(
                    (
                        (string[])Json.Deserialize(storage.ListOrganizations("local-boundary"), typeof(string[]))
                    ).Contains("NEWORG") && Directory.Exists(newOrganizationDirectory),
                    "An organization added in a saved change must be listed with its folder."
                );
                Directory.Delete(newOrganizationDirectory, true);
                Assert(
                    (
                        (string[])Json.Deserialize(storage.ListOrganizations("local-boundary"), typeof(string[]))
                    ).Contains("NEWORG") && Directory.Exists(Path.Combine(newOrganizationDirectory, "NEWORG Complete")),
                    "A deleted folder of an organization in the unchanged database must be recreated."
                );
                storage.SaveSystemState(
                    "local-boundary",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object> { { "database", database }, { "csv", "local database" } }
                        )
                    )
                );
                Directory.Delete(newOrganizationDirectory, true);
                Assert(
                    !storage.ListEvidenceLocations("local-boundary").Contains(sharedOnly),
                    "Routine location lookup must not discover unrecorded shared evidence."
                );
                storage.ListArchivedEvidenceLocations("local-boundary", "GOV");
                foreach (bool legacy in new[] { false, true })
                {
                    var pipeline =
                        (Dictionary<string, object>)
                            Json.DeserializeObject(
                                storage.RunSyncPipeline("local-boundary", "boundary-rules", false, "GOV", legacy)
                            );
                    var scan = (Dictionary<string, object>)pipeline["scan"];
                    Assert(
                        Json.Serialize(scan).Contains(localName) && !Json.Serialize(scan).Contains(sharedOnly),
                        "Neither Daily nor Legacy mode may scan shared folders without explicit Full Rescan."
                    );
                    string run = Convert.ToString(scan["runId"]);
                    Assert(
                        storage.CommitSyncJournal("local-boundary", run).Contains("\"committed\":true")
                            && storage.CommitSyncJournal("local-boundary", run).Contains("\"committed\":true"),
                        "Local-workspace journals must commit from their own cache and remain safely repeatable."
                    );
                    string committedJournal = Directory
                        .EnumerateFiles(
                            Path.GetDirectoryName(cache),
                            "sync-" + run + ".jsonl",
                            SearchOption.AllDirectories
                        )
                        .SingleOrDefault();
                    if (!String.IsNullOrWhiteSpace(committedJournal))
                        File.Delete(committedJournal);
                    string missingJournalCommit = storage.CommitSyncJournal("local-boundary", run);
                    Assert(
                        missingJournalCommit.Contains("\"committed\":true")
                            && missingJournalCommit.Contains("\"journalMissing\":true"),
                        "A missing or pruned Sync journal must remain an idempotent success after the database commit instead of reviving stale file actions."
                    );
                }
                Assert(
                    networkEnumerations == 0,
                    "Routine status, organization, location, Archive, pipeline, and commit operations must perform zero shared-folder enumerations."
                );
            }
            finally
            {
                PortableStorage.DirectoryEnumerationForTests = null;
            }
            Assert(
                storage.ScanWithJournal("local-boundary", "boundary-rules", true, "GOV", false).Contains(sharedOnly),
                "Explicit Full Rescan must still discover network evidence."
            );
            Assert(
                storage.ReadWorkingManifest("local-boundary").Contains(disabledName),
                "Full discovery must preserve recorded disabled history in local JSON."
            );
        }
    }

    private static void RunLegacyWorkspaceRecovery(string parent)
    {
        string root = Path.Combine(parent, "legacy-workspace-recovery"),
            cache = Path.Combine(parent, "legacy-recovery-cache", "mappings.json");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        var storage = new PortableStorage("DOMAIN\\recovery-operator", cache);
        try
        {
            storage.Map("legacy-recovery", root);
            storage.SaveManifest("legacy-recovery", Database("shared-base@example.mil"));
            storage.FinalizeMappedBackups();
            storage.VerifyLatest("legacy-recovery", "system-1");
            byte[] localCommit = Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "database", Json.DeserializeObject(Database("unsent-local@example.mil")) },
                        { "csv", "local" },
                    }
                )
            );
            storage.SaveSystemState("legacy-recovery", localCommit);
            string workspace = storage.LocalWorkspacePath("legacy-recovery"),
                system = Path.Combine(workspace, "System");
            File.Delete(Path.Combine(system, "information-system-user-tracker.base.json"));
            File.Delete(Path.Combine(system, "information-system-user-tracker.base.json.sha256"));
            storage.SaveManifest("legacy-recovery", Database("newer-shared@example.mil"));
            storage.FinalizeMappedBackups();
            bool blocked = false;
            try
            {
                storage.VerifyLatest("legacy-recovery", "system-1");
            }
            catch (InvalidDataException error)
            {
                blocked =
                    error.Message.IndexOf(
                        "predates safe cross-computer reconciliation",
                        StringComparison.OrdinalIgnoreCase
                    ) >= 0;
            }
            Assert(
                blocked,
                "A dirty legacy workspace without its three-way merge base must fail closed after the shared master changes."
            );
            var status =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.LegacyWorkspaceRecoveryStatus("legacy-recovery", "system-1"));
            Assert(
                Convert.ToBoolean(status["required"])
                    && !Convert.ToBoolean(status["baseSnapshotAvailable"])
                    && !Convert.ToBoolean(status["sharedDataWillChange"])
                    && Convert.ToInt32(status["userCount"]) == 1,
                "Guided recovery status must explain the preserved local workspace without claiming shared mutations."
            );
            byte[] exportRequest = Encoding.UTF8.GetBytes("{\"logicalSystemId\":\"system-1\"}"),
                resetRequest = Encoding.UTF8.GetBytes(
                    "{\"logicalSystemId\":\"system-1\",\"confirmation\":\"BACK UP AND RESET\"}"
                );
            var review =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.ExportLegacyWorkspaceRecovery("legacy-recovery", exportRequest));
            string reviewPath = Convert.ToString(review["path"], CultureInfo.InvariantCulture);
            Assert(
                File.Exists(reviewPath)
                    && File.Exists(reviewPath + ".sha256")
                    && Convert.ToString(review["sha256"]).Length == 64,
                "Recovery export must create a protected SHA-256-verified review ZIP."
            );
            string sharedBefore = storage.ReadManifest("legacy-recovery");
            var recovered =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.ResetLegacyWorkspaceRecovery("legacy-recovery", resetRequest));
            Assert(
                Convert.ToBoolean(recovered["recoveryCompleted"])
                    && Directory.Exists(
                        Convert.ToString(recovered["archivedWorkspacePath"], CultureInfo.InvariantCulture)
                    )
                    && storage.ReadWorkingManifest("legacy-recovery").Contains("newer-shared@example.mil")
                    && storage.ReadManifest("legacy-recovery") == sharedBefore,
                "Recovery must archive rather than delete the stale workspace, rebuild from the newest verified shared master, and leave shared records unchanged."
            );
            string audit = storage.ReadAuditLogs("legacy-recovery");
            Assert(
                audit.Contains("LEGACY WORKSPACE RECOVERY EXPORT")
                    && audit.Contains("LEGACY WORKSPACE RECOVERY COMPLETED"),
                "Review export and recovery completion must be recorded in the tamper-evident shared audit chain."
            );
        }
        finally
        {
            storage.Dispose();
        }
    }

    // Cancels a waiting move, so that none waits when the next Full Rescan starts.
    private static void TakeBackMove(PortableStorage storage, string target, string source, string action)
    {
        InvokePrivate(
            storage,
            "QueueShareMove",
            "mapping-key",
            target.Replace('\\', '/'),
            source.Replace('\\', '/'),
            action,
            null,
            null,
            true
        );
    }

    private static byte[] TimestampedEvidenceZip(string entry, byte[] pdf, int day)
    {
        using (var memory = new MemoryStream())
        {
            byte[] bytes = EvidenceZip(entry, pdf);
            memory.Write(bytes, 0, bytes.Length);
            memory.Position = 0;
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Update, true))
                archive.Entries[0].LastWriteTime = new DateTimeOffset(2026, 9, day, 12, 0, 0, TimeSpan.Zero);
            return memory.ToArray();
        }
    }

    // The first row of the CSV that the page sends with a Commit (csvRows in app/csv-utils.ts), which
    // tests/csv-backup-columns.test.ts compares with this list.
    private static readonly string[] PublicationCsvHeader =
    {
        "Last name",
        "First name",
        "Email",
        "Storage organization",
        "Affiliated organizations",
        "Information system",
        "System status",
        "User status",
        "Roles",
        "Privileged username",
        "Privileged user type",
        "Identity source",
        "Organization source",
        "Official email source",
        "Account type source",
        "Artifact",
        "Status",
        "Filename",
        "Active exception",
        "Exception through",
        "Exception approver",
        "Exception reason",
    };

    private static string PublicationCsvCells(IEnumerable<string> cells)
    {
        return String.Join(",", cells.Select(value => "\"" + value.Replace("\"", "\"\"") + "\""));
    }

    // One row as the page makes it. The other cells say which column they are, so a change to one of them shows.
    private static string PublicationCsvRow(
        string organization,
        string filename,
        string status = "Current",
        string email = ""
    )
    {
        string[] cells = PublicationCsvHeader.Select(name => name + ", as sent").ToArray();
        cells[2] = email;
        cells[3] = organization;
        cells[16] = status;
        cells[17] = filename;
        return PublicationCsvCells(cells);
    }

    private static string PublicationCsvText(IEnumerable<string> rows)
    {
        return String.Join("\n", new[] { PublicationCsvCells(PublicationCsvHeader) }.Concat(rows));
    }

    private static string PublicationCsv(string organization, string filename)
    {
        return PublicationCsvText(new[] { PublicationCsvRow(organization, filename) });
    }

    // R.A.P.T.O.R. keeps one information system. A workstation from before that may list several mapped folders.
    // Writes one valid audit entry after previous, the way the launcher would, straight into its daily file.
    private static Dictionary<string, object> WriteSyntheticAuditEntry(
        string auditDirectory,
        Dictionary<string, object> previous,
        DateTime instantUtc,
        string action
    )
    {
        MethodInfo entryHash = typeof(PortableStorage).GetMethod(
            "AuditEntryHash",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        long sequence = previous == null ? 1 : Convert.ToInt64(previous["sequence"]) + 1;
        string previousHash = previous == null ? new string('0', 64) : Convert.ToString(previous["entryHash"]),
            timestamp = instantUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        var entry = new Dictionary<string, object>
        {
            { "version", 1 },
            { "sequence", sequence },
            { "timestampUtc", timestamp },
            { "actor", "DOMAIN\\audit-tester" },
            { "action", action },
            { "previousHash", previousHash },
            {
                "entryHash",
                (string)
                    entryHash.Invoke(
                        null,
                        new object[] { 1, sequence, timestamp, "DOMAIN\\audit-tester", action, previousHash }
                    )
            },
        };
        File.AppendAllText(
            Path.Combine(
                auditDirectory,
                "audit-" + instantUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl"
            ),
            Json.Serialize(entry) + "\n",
            new UTF8Encoding(false)
        );
        return entry;
    }

    private static Dictionary<string, object> LastAuditEntry(string auditDirectory)
    {
        string newest = Directory
            .EnumerateFiles(auditDirectory, "audit-*.jsonl")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .Last();
        return (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllLines(newest, Encoding.UTF8).Last());
    }

    // An append lists the audit folder once and reads only the newest daily file; older days' files are remembered in
    // the local checkpoint. A change to an older file is still caught by complete verification (Verify, the viewer, a
    // start or last-logon read once the last complete check is 7 days old, and an append once it is 30 days old; the
    // limits themselves are tested in PortableAuditTailTests.cs). Reads never write the shared anchor log.
    private static void RunAuditNewestFileCheckpoint(string parent)
    {
        string folder = Path.Combine(parent, "audit-newest-file"),
            cache = Path.Combine(parent, "audit-newest-file-cache", "mappings.json"),
            auditDirectory = Path.Combine(folder, "System", "Audit Logs"),
            anchorPath = Path.Combine(auditDirectory, "head-anchors.jsonl");
        Directory.CreateDirectory(auditDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(cache));
        Dictionary<string, object> previous = null;
        for (int day = 1; day <= 3; day++)
        {
            for (int index = 1; index <= 2; index++)
            {
                string action = String.Format(CultureInfo.InvariantCulture, "OLD ACTION {0}{1}", day, index);
                previous = WriteSyntheticAuditEntry(
                    auditDirectory,
                    previous,
                    new DateTime(2020, 1, day, 9, index, 0, DateTimeKind.Utc),
                    action
                );
            }
        }
        string olderFile = Path.Combine(auditDirectory, "audit-2020-01-02.jsonl");
        using (var storage = new PortableStorage("DOMAIN\\audit-tester", cache))
        {
            storage.Map("audit-newest", folder);
            Assert(
                storage.ReadAuditLogs("audit-newest").Contains("\"entries\":6") && !File.Exists(anchorPath),
                "Viewing the audit log verifies the chain but never creates the shared anchor log."
            );
            storage.AppendAudit("audit-newest", "FIRST TODAY");
            Assert(File.Exists(anchorPath), "The first append writes the shared anchor log.");
            string todayName = Path.GetFileName(
                Directory
                    .EnumerateFiles(auditDirectory, "audit-*.jsonl")
                    .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                    .Last()
            );
            var probes = new List<string>();
            PortableStorage.AuditShareProbeForTests = delegate(string probe)
            {
                lock (probes)
                    probes.Add(probe);
            };
            try
            {
                storage.AppendAudit("audit-newest", "SECOND TODAY");
            }
            finally
            {
                PortableStorage.AuditShareProbeForTests = null;
            }
            string[] listings = probes.Where(probe => probe.StartsWith("list:", StringComparison.Ordinal)).ToArray(),
                statted = probes
                    .Where(probe => probe.StartsWith("stat:", StringComparison.Ordinal))
                    .Select(probe => probe.Substring(5))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            Assert(
                listings.Length == 1 && statted.Length == 1 && statted[0] == todayName,
                "An append lists the audit folder once and reads only today's file from the share. Share reads: "
                    + String.Join(", ", probes.ToArray())
            );

            // Entries written without an anchor (a session that stopped before its anchor) leave the anchor log behind.
            // Every read path still verifies, but only the next append writes the catching-up anchor.
            WriteSyntheticAuditEntry(
                auditDirectory,
                LastAuditEntry(auditDirectory),
                DateTimeOffset
                    .Parse(
                        Convert.ToString(LastAuditEntry(auditDirectory)["timestampUtc"]),
                        CultureInfo.InvariantCulture
                    )
                    .UtcDateTime.AddTicks(1),
                "WRITTEN WITHOUT ANCHOR"
            );
            byte[] anchorsBefore = File.ReadAllBytes(anchorPath);
            Assert(
                storage.ReadAuditLogs("audit-newest").Contains("\"healthy\":true")
                    && storage.ReadOperators("audit-newest").Contains("\"auditEntries\":9")
                    && storage.VerifyAuditLogs("audit-newest").Contains("\"entries\":9")
                    && storage.ReadLastLogon("audit-newest").Length > 0
                    && File.ReadAllBytes(anchorPath).SequenceEqual(anchorsBefore),
                "Verify, the audit viewer, the operator list, and last logon must not write the shared anchor log."
            );
            // The anchored head is among the newest entries the complete verification just read, so confirming it needs
            // no second listing and scan of the whole history.
            probes.Clear();
            PortableStorage.AuditShareProbeForTests = delegate(string probe)
            {
                lock (probes)
                    probes.Add(probe);
            };
            try
            {
                storage.VerifyAuditLogs("audit-newest");
            }
            finally
            {
                PortableStorage.AuditShareProbeForTests = null;
            }
            Assert(
                probes.Count(probe => probe.StartsWith("list:", StringComparison.Ordinal)) == 1,
                "Verify with a lagging anchor log lists the audit folder once. Share reads: "
                    + String.Join(", ", probes.ToArray())
            );
            storage.AppendAudit("audit-newest", "THIRD TODAY");
            Assert(
                File.ReadAllBytes(anchorPath).Length > anchorsBefore.Length
                    && storage.VerifyAuditLogs("audit-newest").Contains("\"anchoredEntries\":10"),
                "The next append brings the anchor log up to date."
            );

            // An older day's file changed without changing its length or time is never re-read by an append, but every
            // complete verification refuses it.
            byte[] intactOlder = File.ReadAllBytes(olderFile);
            DateTime olderTime = File.GetLastWriteTimeUtc(olderFile);
            File.WriteAllText(
                olderFile,
                Encoding.UTF8.GetString(intactOlder).Replace("OLD ACTION 21", "OLD ACTION 29"),
                new UTF8Encoding(false)
            );
            File.SetLastWriteTimeUtc(olderFile, olderTime);
            Assert(
                File.ReadAllBytes(olderFile).Length == intactOlder.Length
                    && !File.ReadAllBytes(olderFile).SequenceEqual(intactOlder),
                "The tampered older file keeps its length."
            );
            foreach (string check in new[] { "verify", "view" })
            {
                bool refused = false;
                try
                {
                    if (check == "verify")
                        storage.VerifyAuditLogs("audit-newest");
                    else
                        storage.ReadAuditLogs("audit-newest");
                }
                catch (InvalidDataException)
                {
                    refused = true;
                }
                Assert(refused, "A complete verification (" + check + ") must refuse a changed older audit file.");
            }

            // Positive control for the 30-day gate: while the last complete verification is recent, an append with the
            // tampered older file in place still reuses the checkpoint and reads only today's file.
            probes.Clear();
            PortableStorage.AuditShareProbeForTests = delegate(string probe)
            {
                lock (probes)
                    probes.Add(probe);
            };
            try
            {
                storage.AppendAudit("audit-newest", "WITHIN THE WEEK");
            }
            finally
            {
                PortableStorage.AuditShareProbeForTests = null;
            }
            string[] recentStats = probes
                .Where(probe => probe.StartsWith("stat:", StringComparison.Ordinal))
                .Select(probe => probe.Substring(5))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Assert(
                probes.Count(probe => probe.StartsWith("list:", StringComparison.Ordinal)) == 1
                    && recentStats.Length == 1
                    && recentStats[0] == todayName,
                "Soon after a complete verification an append reuses the checkpoint. Share reads: "
                    + String.Join(", ", probes.ToArray())
            );

            // Once the last complete verification is 30 days old, the next append verifies the whole chain first.
            string checkpointPath = Directory
                .EnumerateFiles(Path.GetDirectoryName(cache), "verified-audit-head.cache", SearchOption.AllDirectories)
                .Single();
            byte[] entropy = (byte[])
                typeof(PortableStorage)
                    .GetMethod("AuditCheckpointEntropy", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, null);
            var envelope =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        Encoding.UTF8.GetString(
                            ProtectedData.Unprotect(
                                File.ReadAllBytes(checkpointPath),
                                entropy,
                                DataProtectionScope.CurrentUser
                            )
                        )
                    );
            envelope["fullVerifiedAtUtc"] = DateTime.UtcNow.AddDays(-31).ToString("o", CultureInfo.InvariantCulture);
            File.WriteAllBytes(
                checkpointPath,
                ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(Json.Serialize(envelope)),
                    entropy,
                    DataProtectionScope.CurrentUser
                )
            );
            bool weeklyRefused = false;
            try
            {
                storage.AppendAudit("audit-newest", "AFTER A WEEK");
            }
            catch (InvalidDataException)
            {
                weeklyRefused = true;
            }
            Assert(
                weeklyRefused,
                "When the last complete verification is 30 days old, an append verifies the whole chain and refuses a changed older file."
            );
            File.WriteAllBytes(olderFile, intactOlder);
            File.SetLastWriteTimeUtc(olderFile, olderTime);
            storage.AppendAudit("audit-newest", "AFTER RESTORE");
            Assert(
                storage.VerifyAuditLogs("audit-newest").Contains("\"entries\":12"),
                "With the older file restored, appends continue and a complete verification passes."
            );

            // Reading today's file length and time after the entries are written can fail on a flaky share. The entries
            // are already on disk, so the append still succeeds and writes its anchor; failing it would invite a retry
            // that writes the same action twice.
            int todayStats = 0;
            PortableStorage.AuditShareProbeForTests = delegate(string probe)
            {
                if (probe == "stat:" + todayName && ++todayStats == 2)
                    throw new IOException("Simulated share error reading the audit file after the append.");
            };
            try
            {
                storage.AppendAudit("audit-newest", "STAT FAILS AFTER WRITE");
            }
            finally
            {
                PortableStorage.AuditShareProbeForTests = null;
            }
            string verifiedAfterStatFailure = storage.VerifyAuditLogs("audit-newest");
            Assert(
                todayStats == 2
                    && File.ReadAllLines(Path.Combine(auditDirectory, todayName), Encoding.UTF8)
                        .Count(line => line.Contains("STAT FAILS AFTER WRITE")) == 1
                    && verifiedAfterStatFailure.Contains("\"entries\":13")
                    && verifiedAfterStatFailure.Contains("\"anchoredEntries\":13"),
                "A failed read of the audit file after a successful append must not fail the append. Result: "
                    + verifiedAfterStatFailure
            );
            storage.AppendAudit("audit-newest", "AFTER STAT FAILURE");
            Assert(
                storage.VerifyAuditLogs("audit-newest").Contains("\"entries\":14"),
                "Appends continue after a failed read of the audit file."
            );
        }
    }

    private static void RunSingleSystemMappingCache(string parent)
    {
        string first = Path.Combine(parent, "single-system-first"),
            last = Path.Combine(parent, "single-system-last"),
            replacement = Path.Combine(parent, "single-system-replacement"),
            cache = Path.Combine(parent, "single-system-cache", "mappings.json");
        foreach (string directory in new[] { first, last, replacement, Path.GetDirectoryName(cache) })
            Directory.CreateDirectory(directory);
        File.WriteAllText(
            cache,
            Json.Serialize(
                new Dictionary<string, object>
                {
                    { "version", 2 },
                    { "lastSystemId", "last" },
                    {
                        "mappings",
                        new object[]
                        {
                            new Dictionary<string, object> { { "systemId", "first" }, { "path", first } },
                            new Dictionary<string, object> { { "systemId", "last" }, { "path", last } },
                        }
                    },
                }
            ),
            Encoding.UTF8
        );
        using (var storage = new PortableStorage("DOMAIN\\single-system", cache))
        {
            string reported = storage.CachedMappings(false),
                again = storage.CachedMappings(false),
                saved = File.ReadAllText(cache, Encoding.UTF8);
            Assert(
                reported.Contains("\"droppedMappings\":[\"single-system-first\"]")
                    && !again.Contains("droppedMappings"),
                "The dropped folder is reported to the operator exactly once."
            );
            Assert(
                saved.Contains("\"lastSystemId\":\"last\"")
                    && saved.Contains("single-system-last")
                    && !saved.Contains("single-system-first"),
                "Only the last-used mapping is kept; the other shared folder is untouched."
            );
            Assert(
                Directory.Exists(first) && !Directory.EnumerateFileSystemEntries(first).Any(),
                "The dropped folder itself is never changed."
            );
            storage.Map("replacement", replacement);
            string remapped = File.ReadAllText(cache, Encoding.UTF8);
            Assert(
                remapped.Contains("single-system-replacement")
                    && !remapped.Contains("single-system-last")
                    && remapped.Contains("\"lastSystemId\":\"replacement\""),
                "Mapping a folder replaces the one saved mapping."
            );
            Assert(
                storage.InspectFolderManifest(last) == null
                    && File.ReadAllText(cache, Encoding.UTF8) == remapped
                    && storage.FolderPath("replacement") == Path.GetFullPath(replacement),
                "Inspecting a chosen folder never changes the saved or active mapping."
            );
        }
    }

    private static void RunPublicationRecovery(string parent)
    {
        string shared = Path.Combine(parent, "publication-recovery-share"),
            cache = Path.Combine(parent, "publication-recovery", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\publication-recovery", cache))
        {
            Assert(
                storage.MapForFullSession("publication-recovery", shared, "publication-recovery-session"),
                "Publication recovery tests require an isolated editor lease."
            );
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("recovery@example.mil"));
            var user = (Dictionary<string, object>)((object[])database["users"])[0];
            storage.PublishWorkspace(
                "publication-recovery",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "initial" } })
                )
            );
            string workspace = storage.LocalWorkspacePath("publication-recovery"),
                incoming = Path.Combine(workspace, "Organizations", "GOV"),
                rework = Path.Combine(workspace, "Organizations", "GOV", "GOV Rework");

            string movedName = "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_16OCT2026.pdf.zip",
                movedRelative = "Organizations/GOV/GOV DoD Cyber Cert/" + movedName;
            byte[] movedBytes = EvidenceZip(movedName.Substring(0, movedName.Length - 4), PdfBytes());
            storage.StoreEvidence("publication-recovery", "GOV", "DoD Cyber Cert", movedName, movedBytes);
            Directory.CreateDirectory(rework);
            File.Move(Path.Combine(incoming, movedName), Path.Combine(rework, movedName));
            user["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", movedName },
                    { "path", movedRelative },
                    { "sha256", Sha256(movedBytes) },
                },
            };
            var movedResult =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "publication-recovery",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(
                                    new Dictionary<string, object>
                                    {
                                        { "database", database },
                                        { "csv", PublicationCsv("GOV", movedName) },
                                    }
                                )
                            )
                        )
                    );
            Assert(
                File.Exists(Path.Combine(shared, movedRelative.Replace('/', Path.DirectorySeparatorChar)))
                    && ((object[])movedResult["completionErrors"]).Length == 0,
                "Publication must recover a hash-matching pending file moved between local workflow folders."
            );
            database = (Dictionary<string, object>)movedResult["manifest"];
            user = (Dictionary<string, object>)((object[])database["users"])[0];

            string sharedName = "Shaw_Vivian_(GOV)_User_Agreement_16OCT2026.pdf.zip",
                sharedRelative = "Organizations/GOV/GOV User Agreement/" + sharedName;
            byte[] sharedBytes = EvidenceZip(sharedName.Substring(0, sharedName.Length - 4), PdfBytes());
            storage.StoreEvidence("publication-recovery", "GOV", "User Agreement", sharedName, sharedBytes);
            string sharedDestination = Path.Combine(shared, sharedRelative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(sharedDestination));
            File.WriteAllBytes(sharedDestination, sharedBytes);
            File.Delete(Path.Combine(incoming, sharedName));
            user["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "User Agreement" },
                    { "filename", sharedName },
                    { "path", sharedRelative },
                    { "sha256", Sha256(sharedBytes) },
                },
            };
            var sharedResult =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "publication-recovery",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(
                                    new Dictionary<string, object>
                                    {
                                        { "database", database },
                                        { "csv", PublicationCsv("GOV", sharedName) },
                                    }
                                )
                            )
                        )
                    );
            var sharedArtifact =
                (Dictionary<string, object>)
                    (
                        (object[])
                            (
                                (Dictionary<string, object>)
                                    ((object[])((Dictionary<string, object>)sharedResult["manifest"])["users"])[0]
                            )["artifacts"]
                    )[0];
            Assert(
                Convert.ToString(sharedArtifact["path"]) == sharedRelative
                    && Convert.ToString(sharedArtifact["sha256"]) == Sha256(sharedBytes),
                "A stale local entry must self-heal from an exact verified shared copy without re-uploading it."
            );
            database = (Dictionary<string, object>)sharedResult["manifest"];
            user = (Dictionary<string, object>)((object[])database["users"])[0];
            user["artifacts"] = new object[0];

            string orphanName = "Unused_Record_(GOV)_GEN_SAAR_16OCT2026.pdf.zip";
            byte[] orphanBytes = EvidenceZip(orphanName.Substring(0, orphanName.Length - 4), PdfBytes());
            storage.StoreEvidence("publication-recovery", "GOV", "SAAR", orphanName, orphanBytes);
            File.Delete(Path.Combine(incoming, orphanName));
            var orphanResult =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "publication-recovery",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(
                                    new Dictionary<string, object> { { "database", database }, { "csv", "initial" } }
                                )
                            )
                        )
                    );
            string orphanWarnings = String.Join(
                " | ",
                ((object[])orphanResult["completionErrors"]).Select(Convert.ToString)
            );
            Assert(
                orphanWarnings.Contains(orphanName) && orphanWarnings.Contains("stale unreferenced publication entry"),
                "An absent unreferenced pending item must be pruned with a filename-specific diagnostic instead of blocking publication."
            );
            database = (Dictionary<string, object>)orphanResult["manifest"];
            user = (Dictionary<string, object>)((object[])database["users"])[0];

            string missingName = "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_15OCT2026.pdf.zip",
                missingRelative = "Organizations/GOV/GOV DoD Cyber Cert/" + missingName;
            byte[] missingBytes = EvidenceZip(missingName.Substring(0, missingName.Length - 4), PdfBytes());
            storage.StoreEvidence("publication-recovery", "GOV", "DoD Cyber Cert", missingName, missingBytes);
            File.Delete(Path.Combine(incoming, missingName));
            user["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", missingName },
                    { "path", missingRelative },
                    { "sha256", Sha256(missingBytes) },
                },
            };
            var missingResult =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "publication-recovery",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(
                                    new Dictionary<string, object>
                                    {
                                        { "database", database },
                                        { "csv", PublicationCsv("GOV", missingName) },
                                    }
                                )
                            )
                        )
                    );
            storage.FinalizeMappedBackups();
            string missingWarnings = String.Join(
                " | ",
                ((object[])missingResult["completionErrors"]).Select(Convert.ToString)
            );
            var missingUser =
                (Dictionary<string, object>)
                    ((object[])((Dictionary<string, object>)missingResult["manifest"])["users"])[0];
            string backup = File.ReadAllText(
                Path.Combine(
                    shared,
                    "System",
                    "backup",
                    "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                )
            );
            Assert(
                ((object[])missingUser["artifacts"]).Length == 0
                    && missingWarnings.Contains(missingName)
                    && missingWarnings.Contains("isolated as Missing")
                    && missingWarnings.Contains("Organizations/GOV/")
                    && backup == PublicationCsvText(new[] { PublicationCsvRow("GOV", "", "Missing") }),
                "Genuinely absent referenced evidence must be isolated as Missing with its filename and expected local location while unrelated publication continues and the CSV remains consistent."
            );
            storage.ReleaseLease("publication-recovery", "publication-recovery-session");
        }
    }

    private static void RunPublicationCollisions(string parent)
    {
        string shared = Path.Combine(parent, "publish-collisions"),
            cache = Path.Combine(parent, "pc", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\publication", cache))
        {
            Assert(
                storage.MapForFullSession("collisions", shared, "collision-session"),
                "Publication collision tests require an isolated editor lease."
            );
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("collisions@example.mil"));
            var user = (Dictionary<string, object>)((object[])database["users"])[0];
            storage.PublishWorkspace(
                "collisions",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "initial" } })
                )
            );
            string filename = "Shaw_Vivian_(GOV)_GEN_SAAR_25SEP2026.pdf.zip",
                relative = "Organizations/GOV/GOV SAAR/" + filename,
                destination = Path.Combine(shared, relative.Replace('/', Path.DirectorySeparatorChar));
            byte[] localZip = TimestampedEvidenceZip(filename.Substring(0, filename.Length - 4), PdfBytes(), 25),
                sharedZip = TimestampedEvidenceZip(filename.Substring(0, filename.Length - 4), PdfBytes(), 26);
            Assert(
                Sha256(localZip) != Sha256(sharedZip),
                "The duplicate fixture must contain the same PDF in different ZIP containers."
            );
            storage.StoreEvidence("collisions", "GOV", "SAAR", filename, localZip);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.WriteAllBytes(destination, sharedZip);
            user["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", filename },
                    { "path", relative },
                    { "sha256", Sha256(localZip) },
                },
            };
            string csv = PublicationCsv("GOV", filename);
            byte[] request = Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", csv } })
            );
            int sharedEvidenceEnumerations = 0;
            PortableStorage.DirectoryEnumerationForTests = path =>
            {
                if (path.StartsWith(Path.Combine(shared, "Organizations"), StringComparison.OrdinalIgnoreCase))
                    sharedEvidenceEnumerations++;
            };
            try
            {
                var duplicate =
                    (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("collisions", request));
                var savedArtifact =
                    (Dictionary<string, object>)
                        (
                            (object[])
                                (
                                    (Dictionary<string, object>)
                                        ((object[])((Dictionary<string, object>)duplicate["manifest"])["users"])[0]
                                )["artifacts"]
                        )[0];
                Assert(
                    Convert.ToInt32(duplicate["reusedFiles"]) == 1
                        && Convert.ToString(savedArtifact["sha256"]) == Sha256(sharedZip)
                        && File.ReadAllBytes(destination).SequenceEqual(sharedZip),
                    "Identical PDF content must reuse the existing shared ZIP and record its container hash without replacing shared bytes."
                );
                string workspace = storage.LocalWorkspacePath("collisions"),
                    mapPath = Path.Combine(workspace, "System", "workspace-evidence.json");
                string clearMap = Convert.ToString(
                    typeof(PortableStorage)
                        .GetMethod("ReadProtectedLocalJson", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(storage, new object[] { mapPath, "workspace-evidence", 50L * 1024 * 1024 })
                );
                Assert(
                    clearMap.Contains(Sha256(localZip)) && clearMap.Contains(Sha256(sharedZip)),
                    "Protected receipts must retain separate local and shared container hashes."
                );
                string manifest = Path.Combine(shared, "System", "information-system-user-tracker.json"),
                    duplicateManifestHash = Sha256(File.ReadAllBytes(manifest));
                storage.PublishWorkspace("collisions", request);
                Assert(
                    Sha256(File.ReadAllBytes(manifest)) == duplicateManifestHash
                        && storage.ReadWorkingManifest("collisions").Contains(Sha256(sharedZip)),
                    "Retrying stale browser state must retain the reused shared ZIP hash."
                );

                string archiveName = "Chen_Henry_(GOV)_PRIV_DEV_SAAR_25SEP2026.pdf.zip";
                byte[] changedPdf = Encoding.ASCII.GetBytes(
                        "%PDF-1.4\n% distinct archived evidence\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
                    ),
                    archiveZip = TimestampedEvidenceZip(
                        archiveName.Substring(0, archiveName.Length - 4),
                        changedPdf,
                        25
                    ),
                    existingArchiveZip = TimestampedEvidenceZip(
                        archiveName.Substring(0, archiveName.Length - 4),
                        PdfBytes(),
                        25
                    );
                storage.StoreEvidence("collisions", "GOV", "SAAR", archiveName, archiveZip);
                string archive = Convert.ToString(
                        (
                            (Dictionary<string, object>)
                                Json.DeserializeObject(
                                    storage.ArchiveEvidence("collisions", "Organizations/GOV/GOV SAAR/" + archiveName)
                                )
                        )["archived"]
                    ),
                    archiveDestination = Path.Combine(shared, archive.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(archiveDestination));
                File.WriteAllBytes(archiveDestination, existingArchiveZip);
                user["artifacts"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "kind", "SAAR" },
                        { "filename", archiveName },
                        { "path", archive },
                        { "sha256", Sha256(archiveZip) },
                    },
                };
                request = Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object>
                        {
                            { "database", database },
                            { "csv", csv.Replace(filename, archiveName) },
                        }
                    )
                );
                string conflictName =
                        archiveName.Substring(0, archiveName.Length - 8)
                        + "_CONFLICT_"
                        + Sha256(changedPdf).Substring(0, 8).ToUpperInvariant()
                        + ".pdf.zip",
                    conflictDestination = Path.Combine(Path.GetDirectoryName(archiveDestination), conflictName);
                PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
                bool interruptedCopy = false;
                try
                {
                    storage.PublishWorkspace("collisions", request);
                }
                catch (IOException error)
                {
                    interruptedCopy = error.Message.Contains("Injected interruption");
                }
                Assert(
                    interruptedCopy
                        && File.Exists(conflictDestination)
                        && File.ReadAllBytes(archiveDestination).SequenceEqual(existingArchiveZip)
                        && Sha256(File.ReadAllBytes(manifest)) == duplicateManifestHash
                        && storage.ReadWorkingManifest("collisions").Contains(conflictName),
                    "A distinct archive PDF must keep both versions and persist resolved local references before a failed transfer can affect the master JSON."
                );
                string publicationJournal = Path.Combine(workspace, "System", "workspace-publication.json");
                string clearJournal = Convert.ToString(
                    typeof(PortableStorage)
                        .GetMethod("ReadProtectedLocalJson", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(
                            storage,
                            new object[] { publicationJournal, "workspace-publication", 50L * 1024 * 1024 }
                        )
                );
                Assert(
                    clearJournal.Contains(conflictName) && clearJournal.Contains("sourceSha256"),
                    "The recovery journal must record the resolved archive destination and local source hash."
                );
                string publicationProgress = Path.Combine(workspace, "System", "workspace-publication-progress.jsonl");
                Assert(
                    File.Exists(publicationProgress) && new FileInfo(publicationProgress).Length > 0,
                    "Per-file publication progress must append to a bounded protected journal instead of rewriting the full recovery plan."
                );
                string liveProgress = storage.ReadWorkspacePublicationProgress("collisions");
                Assert(
                    liveProgress.Contains("\"active\":true")
                        && liveProgress.Contains("\"phase\":\"evidence-copy\"")
                        && liveProgress.Contains("\"processed\":1")
                        && liveProgress.Contains(conflictName),
                    "Session Commit must expose its current stage, file movement count, and latest filename without waiting behind the publication root lock."
                );
                PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
                bool interruptedCompletion = false;
                try
                {
                    storage.PublishWorkspace("collisions", request);
                }
                catch (IOException error)
                {
                    interruptedCompletion = error.Message.Contains("Injected interruption");
                }
                Assert(
                    interruptedCompletion,
                    "The retry fixture must interrupt after the shared master was committed."
                );
                var recovered =
                    (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("collisions", request));
                storage.FinalizeMappedBackups();
                Assert(
                    Convert.ToInt32(recovered["archivedConflicts"]) == 1
                        && File.ReadAllBytes(conflictDestination).SequenceEqual(archiveZip)
                        && File.ReadAllBytes(archiveDestination).SequenceEqual(existingArchiveZip)
                        && Directory.GetFiles(Path.GetDirectoryName(archiveDestination), "*_CONFLICT_*.zip").Length == 1
                        && storage.ReadWorkingManifest("collisions").Contains(conflictName),
                    "Repeated interrupted publication must reuse the same deterministic conflict filename and preserve both archive versions."
                );
                Assert(
                    File.ReadAllText(
                        Path.Combine(
                            shared,
                            "System",
                            "backup",
                            "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                        )
                    ) == PublicationCsv("GOV", conflictName),
                    "CSV references must follow the resolved archived evidence filename."
                );
                string recoveredHash = Sha256(File.ReadAllBytes(manifest));
                storage.PublishWorkspace("collisions", request);
                Assert(
                    Sha256(File.ReadAllBytes(manifest)) == recoveredHash,
                    "A completed archive conflict must reconcile stale browser references on later retries."
                );
                ((Dictionary<string, object>)((object[])user["artifacts"])[0]).Remove("sha256");
                storage.PublishWorkspace(
                    "collisions",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object>
                            {
                                { "database", database },
                                { "csv", csv.Replace(filename, archiveName) },
                            }
                        )
                    )
                );
                Assert(
                    Sha256(File.ReadAllBytes(manifest)) == recoveredHash,
                    "Legacy browser references without a stored hash must reuse the protected publication receipt on retry."
                );
                Assert(
                    !Directory.Exists(Path.Combine(workspace, "Organizations", "GOV", "GOV SAAR Archive")),
                    "Archive collision resolution must not create local Archive folders."
                );

                // Legacy local archive files have no routing-map entry.
                string legacyName = "Legacy_User_(GOV)_GEN_SAAR_24SEP2026.pdf.zip",
                    legacyRelative = "Organizations/GOV/GOV SAAR Archive/" + legacyName,
                    legacyLocal = Path.Combine(workspace, legacyRelative.Replace('/', Path.DirectorySeparatorChar)),
                    legacyShared = Path.Combine(shared, legacyRelative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(legacyLocal));
                File.WriteAllBytes(
                    legacyLocal,
                    TimestampedEvidenceZip(legacyName.Substring(0, legacyName.Length - 4), changedPdf, 25)
                );
                File.WriteAllBytes(
                    legacyShared,
                    TimestampedEvidenceZip(legacyName.Substring(0, legacyName.Length - 4), PdfBytes(), 25)
                );
                File.Delete(Path.Combine(workspace, "System", "workspace-evidence-map.v2"));
                var legacy =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            storage.PublishWorkspace(
                                "collisions",
                                Encoding.UTF8.GetBytes(
                                    Json.Serialize(
                                        new Dictionary<string, object>
                                        {
                                            { "database", recovered["manifest"] },
                                            { "csv", csv },
                                        }
                                    )
                                )
                            )
                        );
                Assert(
                    Convert.ToInt32(legacy["archivedConflicts"]) == 1 && !File.Exists(legacyLocal),
                    "Legacy local archives must use the same conflict-preserving publication rules."
                );

                byte[] activeZip = TimestampedEvidenceZip(filename.Substring(0, filename.Length - 4), changedPdf, 25);
                storage.StoreEvidence("collisions", "GOV", "SAAR", filename, activeZip);
                Dictionary<string, object> activeDatabase = (Dictionary<string, object>)legacy["manifest"],
                    activeUser = (Dictionary<string, object>)((object[])activeDatabase["users"])[0];
                activeUser["artifacts"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "kind", "SAAR" },
                        { "filename", filename },
                        { "path", relative },
                        { "sha256", Sha256(activeZip) },
                    },
                };
                string activeConflictName =
                        filename.Substring(0, filename.Length - 8)
                        + "_CONFLICT_"
                        + Sha256(changedPdf).Substring(0, 8).ToUpperInvariant()
                        + ".pdf.zip",
                    activeConflictDestination = Path.Combine(Path.GetDirectoryName(destination), activeConflictName);
                var activeConflict =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            storage.PublishWorkspace(
                                "collisions",
                                Encoding.UTF8.GetBytes(
                                    Json.Serialize(
                                        new Dictionary<string, object>
                                        {
                                            { "database", activeDatabase },
                                            { "csv", csv },
                                        }
                                    )
                                )
                            )
                        );
                Assert(
                    Convert.ToInt32(activeConflict["archivedConflicts"]) == 1
                        && File.ReadAllBytes(destination).SequenceEqual(sharedZip)
                        && File.ReadAllBytes(activeConflictDestination).SequenceEqual(activeZip)
                        && storage.ReadWorkingManifest("collisions").Contains(activeConflictName),
                    "A different active file with the same destination name must preserve both copies, publish the local record under a deterministic review filename, and allow the session commit to finish."
                );
                Assert(
                    sharedEvidenceEnumerations == 0,
                    "Publication collision checks must read exact shared destinations without enumerating network evidence folders."
                );
            }
            finally
            {
                PortableStorage.DirectoryEnumerationForTests = null;
                PortableStorage.FailAfterStageForTests = null;
                storage.ReleaseLease("collisions", "collision-session");
            }
        }
    }

    private static OutlookIntakeMessage FakeOutlookMessage(string id, string sender, string filename, byte[] bytes)
    {
        var message = new OutlookIntakeMessage
        {
            MessageId = id,
            Sender = sender,
            ReceivedUtc = new DateTime(2026, 11, 20, 15, 0, 0, DateTimeKind.Utc),
        };
        if (filename != null)
            message.Attachments.Add(
                new OutlookIntakeAttachment { Filename = filename, SaveAs = path => File.WriteAllBytes(path, bytes) }
            );
        return message;
    }

    // A different PDF under a recorded document's name is held for the operator instead of being copied beside it.
    private static void RunOutlookIntakeSameName(string parent)
    {
        string shared = Path.Combine(parent, "outlook-same-name-share"),
            cache = Path.Combine(parent, "outlook-same-name", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\intake", cache))
        {
            Assert(
                storage.MapForFullSession("samename", shared, "samename-session"),
                "The same-name intake test requires its own isolated editor lease."
            );
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("vivian.shaw@example.mil"));
            storage.PublishWorkspace(
                "samename",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "initial" } })
                )
            );
            string workspace = storage.LocalWorkspacePath("samename"),
                intake = Path.Combine(workspace, "Organizations", "GOV");
            Directory.CreateDirectory(intake);
            Func<string, byte[]> pdfFor = tag =>
                Encoding.ASCII.GetBytes("%PDF-1.4\n% " + tag + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
            byte[] recordedPdf = pdfFor("recorded plain"),
                zippedPdf = pdfFor("recorded zipped"),
                damagedZip = Encoding.ASCII.GetBytes("PK\u0003\u0004 damaged recorded zip");
            const string plainName = "Shaw_Vivian_(GOV)_DTA_Training_01JAN2026.pdf",
                zipName = "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_01JAN2026.pdf.zip",
                zipPdfName = "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_01JAN2026.pdf",
                offlineName = "Shaw_Vivian_(GOV)_SAAR_01JAN2026.pdf",
                damagedName = "Shaw_Vivian_(GOV)_User_Agreement_01JAN2026.pdf";
            byte[] recordedZip = TimestampedEvidenceZip(zipPdfName, zippedPdf, 1);
            Assert(
                storage.StoreEvidence("samename", "GOV", "DoD Cyber Cert", zipName, recordedZip) == zipName,
                "The zipped recorded-evidence fixture must be stored locally."
            );
            string damagedPath = Path.Combine(workspace, "Organizations", "GOV", "Damaged", damagedName + ".zip");
            Directory.CreateDirectory(Path.GetDirectoryName(damagedPath));
            File.WriteAllBytes(damagedPath, damagedZip);
            ((Dictionary<string, object>)((object[])database["users"])[0])["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "DTA Training" },
                    { "filename", plainName },
                    { "sha256", Sha256(recordedPdf) },
                },
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", zipName },
                    { "sha256", Sha256(recordedZip) },
                },
                // Stored only on the shared folder, which is not reachable: the recorded copy cannot be read.
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", offlineName + ".zip" },
                    { "sha256", Sha256(pdfFor("offline zip")) },
                },
                new Dictionary<string, object>
                {
                    { "kind", "User Agreement" },
                    { "filename", damagedName + ".zip" },
                    { "sha256", Sha256(damagedZip) },
                    { "path", "Organizations/GOV/Damaged/" + damagedName + ".zip" },
                },
            };
            storage.SaveSystemState(
                "samename",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "recorded" } })
                )
            );
            byte[] otherPdf = pdfFor("different content");
            storage.OutlookRecordedHashBudget = TimeSpan.Zero;
            var index = storage.OutlookRecordedEvidence("samename");
            Assert(
                index.HashedThisCheck == 0 && index.Names.ContainsKey(zipPdfName) && index.Names.ContainsKey(plainName),
                "Every recorded document, plain or zipped, must be indexed by name without reading any file."
            );
            Assert(
                storage.OutlookRecordedMatch(index, Sha256(otherPdf), zipPdfName) == null && index.HashedThisCheck == 1,
                "A same-named zip is read once for the exact-hash check."
            );
            OutlookRecordedNameMatch zipMatch = storage.OutlookRecordedSameName(index, Sha256(otherPdf), zipPdfName),
                zipAgain = storage.OutlookRecordedSameName(index, Sha256(otherPdf), zipPdfName),
                zipSame = storage.OutlookRecordedSameName(index, Sha256(zippedPdf), zipPdfName);
            Assert(
                zipMatch != null
                    && !zipMatch.Same
                    && zipMatch.Compared
                    && zipMatch.Label == "Shaw, Vivian (DoD Cyber Cert)"
                    && zipAgain != null
                    && zipAgain.Compared
                    && zipSame != null
                    && zipSame.Same
                    && index.HashedThisCheck == 1,
                "The name check must reuse the PDF hash the exact-hash check computed, so each recorded zip is read at most once."
            );
            OutlookRecordedNameMatch damagedMatch = storage.OutlookRecordedSameName(
                    index,
                    Sha256(otherPdf),
                    damagedName
                ),
                plainMatch = storage.OutlookRecordedSameName(index, Sha256(otherPdf), plainName);
            Assert(
                damagedMatch != null
                    && !damagedMatch.Compared
                    && plainMatch != null
                    && plainMatch.Compared
                    && storage.OutlookRecordedSameName(index, Sha256(otherPdf), "Shaw_Vivian_(GOV)_Other_01JAN2026.pdf")
                        == null,
                "A damaged recorded zip cannot be compared; a plain PDF record compares by its recorded hash; an unrecorded name does not match."
            );
            Func<string, string, byte[], OutlookIntakeMessage> message = (id, filename, bytes) =>
                FakeOutlookMessage("<" + id + "@example.mil>", "vivian.shaw@example.mil", filename, bytes);
            var run =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "samename",
                            "RAPTOR Intake",
                            new List<OutlookIntakeMessage>
                            {
                                message("plain-changed", plainName, pdfFor("plain changed")),
                                message("zip-changed", zipPdfName, pdfFor("zip changed")),
                                message("zip-same", zipPdfName, zippedPdf),
                                message("offline", offlineName, pdfFor("offline resend")),
                                message("damaged", damagedName, pdfFor("damaged resend")),
                                message("scan", "scan002.pdf", pdfFor("scan")),
                            },
                            new[] { "vivian.shaw@example.mil" }
                        )
                    );
            object[] skipped = (object[])run["skipped"];
            Func<string, string> reasonFor = filename =>
                skipped
                    .Cast<Dictionary<string, object>>()
                    .Where(entry => Convert.ToString(entry["filename"]) == filename && entry.ContainsKey("held"))
                    .Select(entry => Convert.ToString(entry["reason"]))
                    .FirstOrDefault()
                ?? "";
            Assert(
                ((object[])run["saved"]).Length == 0
                    && Convert.ToInt32(run["alreadyRecorded"]) == 1
                    && skipped
                        .Cast<Dictionary<string, object>>()
                        .Any(entry =>
                            Convert.ToString(entry["filename"]) == zipPdfName
                            && entry.ContainsKey("recorded")
                            && Convert
                                .ToString(entry["reason"])
                                .Contains("Already recorded for Shaw, Vivian (DoD Cyber Cert)")
                        ),
                "The same bytes under a recorded name must still be reported as already recorded."
            );
            Assert(
                reasonFor(plainName)
                    .StartsWith(
                        "A different PDF with this name is already recorded for Shaw, Vivian (DTA Training). It was not copied."
                    )
                    && reasonFor(zipPdfName)
                        .StartsWith(
                            "A different PDF with this name is already recorded for Shaw, Vivian (DoD Cyber Cert)."
                        )
                    && reasonFor(offlineName).Contains("the recorded copy could not be read to compare them")
                    && reasonFor(damagedName).Contains("the recorded copy could not be read to compare them"),
                "A different PDF under a recorded .pdf or .pdf.zip name, or one that cannot be compared, must be held with its own explanation."
            );
            Assert(
                !File.Exists(Path.Combine(intake, plainName))
                    && !File.Exists(Path.Combine(intake, zipPdfName))
                    && !File.Exists(Path.Combine(intake, offlineName))
                    && !File.Exists(Path.Combine(intake, damagedName)),
                "A held same-name attachment must not be written to organization intake."
            );
            Func<Dictionary<string, object>> list = () =>
                (Dictionary<string, object>)Json.DeserializeObject(storage.OutlookIntakeHeld("samename", "GET", null));
            Func<string, Dictionary<string, object>> heldFor = filename =>
                ((object[])list()["held"])
                    .Cast<Dictionary<string, object>>()
                    .FirstOrDefault(entry => Convert.ToString(entry["filename"]) == filename);
            Assert(
                new[] { plainName, zipPdfName, offlineName, damagedName }.All(name =>
                    heldFor(name) != null && Convert.ToString(heldFor(name)["reason"]) == "same-name"
                )
                    && Convert.ToString(heldFor("scan002.pdf")["reason"]) == "filename",
                "Each same-name attachment must be held with the reason same-name."
            );
            Func<string, Type> refusal = requestJson =>
            {
                try
                {
                    storage.OutlookIntakeHeld("samename", "POST", Encoding.UTF8.GetBytes(requestJson));
                    return null;
                }
                catch (Exception error)
                {
                    return error.GetType();
                }
            };
            string plainId = Convert.ToString(heldFor(plainName)["id"]),
                scanId = Convert.ToString(heldFor("scan002.pdf")["id"]);
            Assert(
                refusal("{\"id\":\"" + plainId + "\",\"organization\":\"GOV\"}") == typeof(InvalidOperationException)
                    && refusal("{\"id\":\"" + scanId + "\",\"organization\":\"GOV\",\"override\":true}")
                        == typeof(InvalidOperationException)
                    && refusal(
                        "{\"id\":\""
                            + plainId
                            + "\",\"organization\":\"GOV\",\"override\":true,\"filename\":\"Shaw_Vivian_(GOV)_DTA_Training_02JAN2026.pdf\"}"
                    ) == typeof(InvalidOperationException),
                "Retrying a same-name hold under its own name, or overriding anything but a same-name hold under its own name, must be refused."
            );
            Assert(
                heldFor(plainName) != null
                    && heldFor("scan002.pdf") != null
                    && !File.Exists(Path.Combine(intake, plainName)),
                "A refused correction must leave the hold and organization intake unchanged."
            );
            var copied =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.OutlookIntakeHeld(
                            "samename",
                            "POST",
                            Encoding.UTF8.GetBytes(
                                "{\"id\":\"" + plainId + "\",\"organization\":\"GOV\",\"override\":true}"
                            )
                        )
                    );
            Assert(
                Convert.ToString(((Dictionary<string, object>)copied["assigned"])["filename"]) == plainName
                    && File.ReadAllBytes(Path.Combine(intake, plainName)).SequenceEqual(pdfFor("plain changed"))
                    && heldFor(plainName) == null,
                "Copy for Review must copy the held attachment to organization intake under its own name and release the hold."
            );
            storage.OutlookIntakeHeld(
                "samename",
                "POST",
                Encoding.UTF8.GetBytes(
                    "{\"id\":\""
                        + Convert.ToString(heldFor(offlineName)["id"])
                        + "\",\"organization\":\"GOV\",\"override\":true}"
                )
            );
            storage.OutlookIntakeHeld(
                "samename",
                "POST",
                Encoding.UTF8.GetBytes(
                    "{\"id\":\""
                        + Convert.ToString(heldFor(zipPdfName)["id"])
                        + "\",\"organization\":\"GOV\",\"filename\":\"Shaw_Vivian_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf\",\"forUser\":\"Shaw, Vivian\"}"
                )
            );
            storage.OutlookIntakeHeld(
                "samename",
                "POST",
                Encoding.UTF8.GetBytes(
                    "{\"id\":\"" + Convert.ToString(heldFor(damagedName)["id"]) + "\",\"dismiss\":true}"
                )
            );
            Assert(
                File.Exists(Path.Combine(intake, offlineName))
                    && File.Exists(Path.Combine(intake, "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf"))
                    && !File.Exists(Path.Combine(intake, zipPdfName))
                    && !File.Exists(Path.Combine(intake, damagedName))
                    && heldFor(damagedName) == null,
                "A same-name hold can also be corrected to a new name or dismissed."
            );
            string audit = storage.ReadAuditLogs("samename");
            Assert(
                audit.Contains(
                    "OUTLOOK INTAKE COPIED DESPITE RECORDED NAME: "
                        + plainName
                        + " from vivian.shaw@example.mil; content differs from the recorded version for Shaw, Vivian (DTA Training); copied to organization intake as "
                        + plainName
                        + " for Sync review; no user record changed"
                )
                    && audit.Contains(
                        "OUTLOOK INTAKE COPIED DESPITE RECORDED NAME: "
                            + offlineName
                            + " from vivian.shaw@example.mil; the recorded version could not be compared for Shaw, Vivian (SAAR)"
                    )
                    && audit.Contains(
                        "OUTLOOK INTAKE CORRECTED BY OPERATOR: "
                            + zipPdfName
                            + " from vivian.shaw@example.mil (same-name); accepted for Shaw, Vivian; organization GOV; copied to organization intake as Shaw_Vivian_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf"
                    )
                    && audit.Contains(
                        "OUTLOOK INTAKE HELD ATTACHMENT DISMISSED: "
                            + damagedName
                            + " from vivian.shaw@example.mil (same-name)"
                    ),
                "Copy for Review, correction, and dismissal of a same-name hold must each be audited."
            );
            // An unregistered sender's updated copy is held as sender first; correcting it to the recorded name
            // turns it into a same-name hold, so it can still reach Sync through Copy for Review.
            var strangerRun =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "samename",
                            "RAPTOR Intake",
                            new List<OutlookIntakeMessage>
                            {
                                FakeOutlookMessage(
                                    "<stranger-update@example.mil>",
                                    "supervisor@example.mil",
                                    damagedName,
                                    pdfFor("supervisor update")
                                ),
                            },
                            new[] { "vivian.shaw@example.mil" }
                        )
                    );
            Assert(
                ((object[])strangerRun["saved"]).Length == 0
                    && heldFor(damagedName) != null
                    && Convert.ToString(heldFor(damagedName)["reason"]) == "sender",
                "An unregistered sender's attachment is held as a sender hold before the recorded-name check."
            );
            string strangerId = Convert.ToString(heldFor(damagedName)["id"]);
            var moved =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.OutlookIntakeHeld(
                            "samename",
                            "POST",
                            Encoding.UTF8.GetBytes(
                                "{\"id\":\""
                                    + strangerId
                                    + "\",\"organization\":\"GOV\",\"filename\":\""
                                    + damagedName
                                    + "\",\"forUser\":\"Shaw, Vivian\"}"
                            )
                        )
                    );
            Dictionary<string, object> movedHold = heldFor(damagedName);
            Assert(
                !moved.ContainsKey("assigned")
                    && movedHold != null
                    && Convert.ToString(movedHold["id"]) == strangerId
                    && Convert.ToString(movedHold["reason"]) == "same-name"
                    && Convert.ToString(movedHold["organization"]) == "GOV"
                    && Convert
                        .ToString(movedHold["detail"])
                        .Contains("the recorded copy could not be read to compare them")
                    && Convert.ToString(movedHold["detail"]).EndsWith("Dismiss to keep the recorded version.")
                    && !File.Exists(Path.Combine(intake, damagedName)),
                "Correcting another hold to a recorded name must turn it into a same-name hold, not copy it or strand it."
            );
            Assert(
                storage
                    .ReadAuditLogs("samename")
                    .Contains(
                        "OUTLOOK INTAKE HELD ATTACHMENT MOVED TO SAME NAME: "
                            + damagedName
                            + " from supervisor@example.mil (sender); accepted for Shaw, Vivian; held as "
                            + damagedName
                            + " because a recorded document for Shaw, Vivian (User Agreement) has that name; not copied to organization intake; no user record changed"
                    ),
                "Moving a sender hold to a same-name hold must be audited with its first reason and the chosen user."
            );
            storage.OutlookIntakeHeld(
                "samename",
                "POST",
                Encoding.UTF8.GetBytes("{\"id\":\"" + strangerId + "\",\"organization\":\"GOV\",\"override\":true}")
            );
            Assert(
                File.ReadAllBytes(Path.Combine(intake, damagedName)).SequenceEqual(pdfFor("supervisor update"))
                    && heldFor(damagedName) == null
                    && storage
                        .ReadAuditLogs("samename")
                        .Contains(
                            "OUTLOOK INTAKE COPIED DESPITE RECORDED NAME: "
                                + damagedName
                                + " from supervisor@example.mil (originally sender); accepted for Shaw, Vivian; the recorded version could not be compared for Shaw, Vivian (User Agreement); copied to organization intake as "
                                + damagedName
                                + " for Sync review; no user record changed"
                        ),
                "A former sender hold must reach organization intake through Copy for Review, and the audit line must keep its first reason and chosen user."
            );
            // With no working database (never opened or synced here), no recorded name is known, so a correction
            // copies like a new attachment would instead of failing on every retry.
            storage.ProcessOutlookIntake(
                "samename",
                "RAPTOR Intake",
                new List<OutlookIntakeMessage>
                {
                    FakeOutlookMessage(
                        "<no-records@example.mil>",
                        "supervisor@example.mil",
                        zipPdfName,
                        pdfFor("no records")
                    ),
                },
                new[] { "vivian.shaw@example.mil" }
            );
            Assert(
                heldFor(zipPdfName) != null && Convert.ToString(heldFor(zipPdfName)["reason"]) == "sender",
                "The no-database case starts from a sender hold."
            );
            string localManifest = Path.Combine(workspace, "System", "information-system-user-tracker.local.json"),
                setAside = localManifest + ".test-aside";
            string[] manifestCaches = Directory
                .EnumerateFiles(
                    Path.Combine(Path.GetDirectoryName(cache), "performance-cache"),
                    "verified-manifest.cache",
                    SearchOption.AllDirectories
                )
                .ToArray();
            File.Move(localManifest, setAside);
            foreach (string manifestCache in manifestCaches)
                File.Move(manifestCache, manifestCache + ".test-aside");
            try
            {
                Assert(
                    storage.OutlookRecordedEvidence("samename").Unreadable,
                    "With the local workspace manifest set aside and no manifest cache, the records cannot be read."
                );
                storage.OutlookIntakeHeld(
                    "samename",
                    "POST",
                    Encoding.UTF8.GetBytes(
                        "{\"id\":\""
                            + Convert.ToString(heldFor(zipPdfName)["id"])
                            + "\",\"organization\":\"GOV\",\"filename\":\""
                            + zipPdfName
                            + "\",\"forUser\":\"Shaw, Vivian\"}"
                    )
                );
            }
            finally
            {
                File.Move(setAside, localManifest);
                foreach (string manifestCache in manifestCaches)
                    File.Move(manifestCache + ".test-aside", manifestCache);
            }
            Assert(
                File.ReadAllBytes(Path.Combine(intake, zipPdfName)).SequenceEqual(pdfFor("no records"))
                    && heldFor(zipPdfName) == null
                    && storage
                        .ReadAuditLogs("samename")
                        .Contains(
                            "OUTLOOK INTAKE CORRECTED BY OPERATOR: "
                                + zipPdfName
                                + " from supervisor@example.mil (sender); accepted for Shaw, Vivian; organization GOV; copied to organization intake as "
                                + zipPdfName
                        ),
                "Unreadable records must mean no recorded name when correcting a hold, as they do in Check Outlook."
            );
            OutlookRecordedNameMatch longLabel = new OutlookRecordedNameMatch
            {
                Label = new string('L', 300),
                Compared = false,
            };
            Assert(
                PortableStorage.OutlookSameNameDetail(longLabel).Length <= 400
                    && PortableStorage
                        .OutlookSameNameDetail(longLabel)
                        .EndsWith("or Dismiss to keep the recorded version."),
                "A long user or document label must not cut off the same-name instructions."
            );
            Assert(
                LauncherPolicy.StorageActionRequiresLease("outlook-held", "POST"),
                "Copy for Review writes to organization intake, so it must require Full Access."
            );
        }
    }

    private static void RunOutlookIntakeGroupSenders(string parent)
    {
        var groups = PortableStorage.OutlookIntakeGroupSenders(
            new object[]
            {
                new Dictionary<string, object> { { "email", "LM-Accounts@Example.test" }, { "organization", "LM" } },
                new Dictionary<string, object> { { "email", "lm-accounts@example.test" }, { "organization", "NGC" } },
            }
        );
        Assert(
            groups.Count == 1 && groups["lm-accounts@example.test"].SequenceEqual(new[] { "LM", "NGC" }),
            "A group email shared by two organizations may send for both."
        );
        foreach (
            object bad in new object[]
            {
                new Dictionary<string, object> { { "email", "not-an-address" }, { "organization", "LM" } },
                new Dictionary<string, object> { { "email", "lm@example.test" }, { "organization", " " } },
                new Dictionary<string, object> { { "email", "lm@example.test" } },
                "lm@example.test",
            }
        )
        {
            bool rejected = false;
            try
            {
                PortableStorage.OutlookIntakeGroupSenders(new[] { bad });
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            Assert(rejected, "Each Outlook intake group sender needs a real address and an organization.");
        }
        string shared = Path.Combine(parent, "outlook-group-share"),
            cache = Path.Combine(parent, "outlook-group", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\intake", cache))
        {
            Assert(
                storage.MapForFullSession("group", shared, "group-session"),
                "The group sender test requires its own isolated editor lease."
            );
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("vivian.shaw@example.mil"));
            storage.PublishWorkspace(
                "group",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "initial" } })
                )
            );
            string workspace = storage.LocalWorkspacePath("group");
            Directory.CreateDirectory(Path.Combine(workspace, "Organizations", "GOV"));
            Directory.CreateDirectory(Path.Combine(workspace, "Organizations", "LM"));
            Func<string, byte[]> pdfFor = tag =>
                Encoding.ASCII.GetBytes("%PDF-1.4\n% " + tag + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
            const string own = "Lindqvist_Sofia_(LM)_DTA_Training_26AUG2026.pdf",
                other = "Shaw_Vivian_(GOV)_DTA_Training_27AUG2026.pdf";
            var messages = new List<OutlookIntakeMessage>
            {
                FakeOutlookMessage("<own@example.test>", "lm-accounts@example.test", own, pdfFor("own")),
                FakeOutlookMessage("<other@example.test>", "lm-accounts@example.test", other, pdfFor("other")),
            };
            var result =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "group",
                            "RAPTOR Intake",
                            messages,
                            new string[0],
                            new Dictionary<string, string[]> { { "lm-accounts@example.test", new[] { "LM" } } }
                        )
                    );
            object[] saved = (object[])result["saved"],
                skipped = (object[])result["skipped"];
            Assert(
                saved.Length == 1
                    && Convert.ToString(((Dictionary<string, object>)saved[0])["filename"]) == own
                    && File.Exists(Path.Combine(workspace, "Organizations", "LM", own)),
                "A group email's file named for its own organization must be copied to that organization's intake."
            );
            Assert(
                skipped.Length == 1
                    && Convert.ToString(((Dictionary<string, object>)skipped[0])["filename"]) == other
                    && Convert
                        .ToString(((Dictionary<string, object>)skipped[0])["reason"])
                        .Contains("group email of LM")
                    && ((Dictionary<string, object>)skipped[0]).ContainsKey("held")
                    && !File.Exists(Path.Combine(workspace, "Organizations", "GOV", other)),
                "A group email's file named for another organization must be held in Needs Attention, not copied."
            );
        }
    }

    private static void RunOutlookIntake(string parent)
    {
        Assert(
            PortableStorage.OutlookIntakeOrganizationCode("Shaw_Vivian_(GOV)_DTA_Training_26AUG2026.pdf") == "GOV"
                && PortableStorage.OutlookIntakeOrganizationCode("scan001.pdf") == null
                && PortableStorage.OutlookIntakeOrganizationCode("Shaw_(GOV)_DTA.pdf") == null
                && PortableStorage.OutlookIntakeOrganizationCode("Shaw_Vivian_(GOV)_DTA.docx") == null,
            "Outlook intake must read the organization only from a Last_First_(ORG) PDF filename."
        );
        Assert(
            PortableStorage.OutlookIntakeAddress(" <Vivian.Shaw@Example.mil> ") == "vivian.shaw@example.mil"
                && PortableStorage.OutlookIntakeAddress("Vivian Shaw") == ""
                && PortableStorage.OutlookIntakeAddress("/O=EXCHANGE/OU=GROUP/CN=RECIPIENTS") == "",
            "Outlook intake must compare only real SMTP sender addresses."
        );
        Assert(
            LauncherPolicy.MinimumThreads(4) == 32 && LauncherPolicy.MinimumThreads(64) == 64,
            "The launcher must start at least 32 pool threads so shared-folder waits cannot hold up quick requests."
        );
        Assert(
            LauncherPolicy.BackupDue(TimeSpan.FromSeconds(5), 30, true, true)
                && !LauncherPolicy.BackupDue(TimeSpan.FromSeconds(29), 30, false, false)
                && LauncherPolicy.BackupDue(TimeSpan.FromSeconds(31), 30, false, false)
                && !LauncherPolicy.BackupDue(TimeSpan.FromSeconds(300), 30, false, true)
                && LauncherPolicy.BackupDue(TimeSpan.FromSeconds(600), 30, false, true),
            "A timer backup must wait while held, but never more than ten minutes, and a forced backup must never wait."
        );
        Assert(
            LauncherPolicy.BackupsShouldWait(TimeSpan.FromSeconds(30), 0)
                && LauncherPolicy.BackupsShouldWait(TimeSpan.FromMinutes(30), 1)
                && !LauncherPolicy.BackupsShouldWait(TimeSpan.FromMinutes(3), 0),
            "Timer backups must wait for two minutes after launch and while operator work is running."
        );
        Assert(
            LauncherPolicy.StorageActionRequiresLease("outlook-intake", "POST")
                && !LauncherPolicy.StorageActionRequiresSerialization("outlook-intake")
                && LauncherPolicy.StorageActionRequiresLease("outlook-folder", "POST")
                && !LauncherPolicy.StorageActionRequiresSerialization("outlook-folder")
                && LauncherPolicy.RequestBodyLimit("/api/storage/system/outlook-intake", "POST") == 2L * 1024 * 1024,
            "Outlook intake must require Full Access, and neither checking Outlook nor choosing its folder may hold the storage queue open while Outlook is read or shows a dialog; the check takes the queue itself only to file its copies."
        );
        string shared = Path.Combine(parent, "outlook-intake-share"),
            cache = Path.Combine(parent, "outlook-intake", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\intake", cache))
        {
            Assert(
                storage.MapForFullSession("intake", shared, "intake-session"),
                "The Outlook intake test requires its own isolated editor lease."
            );
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("vivian.shaw@example.mil"));
            storage.PublishWorkspace(
                "intake",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "initial" } })
                )
            );
            string workspace = storage.LocalWorkspacePath("intake");
            Directory.CreateDirectory(Path.Combine(workspace, "Organizations", "GOV"));
            Assert(
                storage.ReadOutlookIntakeFolder("intake") == null,
                "A new computer must ask the operator to choose the Outlook folder."
            );
            storage.SaveOutlookIntakeFolder(
                "intake",
                "store-1",
                "entry-1",
                "RAPTOR Intake",
                "\\\\Group Mailbox\\Inbox\\RAPTOR Intake"
            );
            string[] folder = storage.ReadOutlookIntakeFolder("intake");
            Assert(
                folder != null
                    && folder[0] == "store-1"
                    && folder[1] == "entry-1"
                    && folder[2] == "RAPTOR Intake"
                    && folder[3] == "\\\\Group Mailbox\\Inbox\\RAPTOR Intake",
                "The chosen Outlook folder and its path must be remembered on this computer."
            );
            var outlookSession = new FakeOutlookFolder(
                "session",
                new FakeOutlookFolder(
                    "Group Mailbox",
                    new FakeOutlookFolder("Inbox", new FakeOutlookFolder("RAPTOR Intake"))
                )
            );
            var foundByPath = TrackerContext.OutlookFolderByPath(outlookSession, folder[3]) as FakeOutlookFolder;
            Assert(
                foundByPath != null && foundByPath.Name == "RAPTOR Intake",
                "When Outlook no longer resolves the saved folder ID, the folder must still be found by its saved path."
            );
            Assert(
                TrackerContext.OutlookFolderByPath(outlookSession, "\\\\Group Mailbox\\Inbox\\Renamed") == null
                    && TrackerContext.OutlookFolderByPath(outlookSession, "") == null,
                "A folder path that no longer exists, or a folder saved before paths were kept, must ask the operator to choose the folder again."
            );
            int dialogAttempts = 0;
            object afterDialog = TrackerContext.OutlookWhenNoDialog(
                delegate
                {
                    if (++dialogAttempts < 3)
                        throw new System.Reflection.TargetInvocationException(
                            new System.Runtime.InteropServices.COMException(
                                "Outlook can't do this because a dialog box is open. Please close it and try again."
                            )
                        );
                    return "draft";
                },
                5,
                1
            );
            Assert(
                (string)afterDialog == "draft" && dialogAttempts == 3,
                "An Outlook draft must wait briefly for an open Outlook dialog and then continue."
            );
            int otherAttempts = 0;
            try
            {
                TrackerContext.OutlookWhenNoDialog(
                    delegate
                    {
                        otherAttempts++;
                        throw new System.Runtime.InteropServices.COMException("The operation failed.");
                    },
                    5,
                    1
                );
                Assert(false, "Other Outlook errors must not be swallowed.");
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Assert(otherAttempts == 1, "Only the open-dialog error may be retried.");
            }
            try
            {
                TrackerContext.OutlookWhenNoDialog(
                    delegate
                    {
                        throw new System.Runtime.InteropServices.COMException(
                            "Outlook can't do this because a dialog box is open."
                        );
                    },
                    2,
                    1
                );
                Assert(false, "A dialog that stays open must eventually fail.");
            }
            catch (Exception error)
            {
                Assert(
                    TrackerContext.OutlookDialogOpen(error),
                    "A dialog that stays open must be recognized so the operator sees the plain-language message."
                );
            }
            int startAttempts = 0;
            object started = TrackerContext.OutlookInstance(
                delegate
                {
                    if (++startAttempts < 3)
                        throw new System.Runtime.InteropServices.COMException(
                            "Server execution failed",
                            unchecked((int)0x80080005)
                        );
                    return "outlook";
                },
                3,
                1
            );
            Assert(
                (string)started == "outlook" && startAttempts == 3,
                "Starting Outlook must try again briefly while Outlook is still loading."
            );
            int deniedAttempts = 0;
            try
            {
                TrackerContext.OutlookInstance(
                    delegate
                    {
                        deniedAttempts++;
                        throw new System.Runtime.InteropServices.COMException(
                            "Access is denied.",
                            unchecked((int)0x80070005)
                        );
                    },
                    3,
                    1
                );
                Assert(false, "Other Outlook start errors must not be swallowed.");
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Assert(deniedAttempts == 1, "Only the start failure may be retried.");
            }
            try
            {
                TrackerContext.OutlookInstance(
                    delegate
                    {
                        throw new System.Runtime.InteropServices.COMException(
                            "Server execution failed",
                            unchecked((int)0x80080005)
                        );
                    },
                    2,
                    1
                );
                Assert(false, "An Outlook that never starts must eventually fail.");
            }
            catch (Exception error)
            {
                Assert(
                    TrackerContext.OutlookStartFailed(error) && !TrackerContext.OutlookDialogOpen(error),
                    "An Outlook that cannot be started must be recognized so the operator sees the start-failure message, not the security-settings one."
                );
            }
            byte[] pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"),
                notPdf = Encoding.ASCII.GetBytes("PK\u0003\u0004 not a pdf");
            Func<string, byte[]> pdfFor = tag =>
                Encoding.ASCII.GetBytes("%PDF-1.4\n% " + tag + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");
            byte[] xyzPdf = pdfFor("xyz"),
                qqPdf = pdfFor("qq"),
                hiddenPdf = pdfFor("hidden");
            const string good = "Shaw_Vivian_(GOV)_DTA_Training_26AUG2026.pdf";
            var messages = new List<OutlookIntakeMessage>
            {
                FakeOutlookMessage("<good@example.mil>", "<Vivian.Shaw@Example.mil>", good, pdf),
                FakeOutlookMessage(
                    "<stranger@example.com>",
                    "someone@example.com",
                    "Shaw_Vivian_(GOV)_DTA_Training_27AUG2026.pdf",
                    pdfFor("stranger")
                ),
                FakeOutlookMessage("<badname@example.mil>", "vivian.shaw@example.mil", "scan001.pdf", pdfFor("scan")),
                FakeOutlookMessage(
                    "<noorg@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(XYZ)_DTA_Training_26AUG2026.pdf",
                    xyzPdf
                ),
                FakeOutlookMessage(
                    "<fake@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_26AUG2026.pdf",
                    notPdf
                ),
                FakeOutlookMessage("<docx@example.mil>", "vivian.shaw@example.mil", "Shaw_Vivian_(GOV)_Form.docx", pdf),
                FakeOutlookMessage("<hidden@example.mil>", "", "Shaw_Vivian_(GOV)_SAAR_26AUG2026.pdf", hiddenPdf),
            };
            var first =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "intake",
                            "RAPTOR Intake",
                            messages,
                            new[] { "Vivian.Shaw@example.mil", "", "not-an-address" }
                        )
                    );
            object[] saved = (object[])first["saved"],
                skipped = (object[])first["skipped"];
            Func<object[], string, string> reasonFor = (entries, filename) =>
                entries
                    .Cast<Dictionary<string, object>>()
                    .Where(entry => Convert.ToString(entry["filename"]) == filename)
                    .Select(entry => entry.ContainsKey("reason") ? Convert.ToString(entry["reason"]) : "")
                    .FirstOrDefault()
                ?? "";
            Assert(
                saved.Length == 1
                    && Convert.ToString(((Dictionary<string, object>)saved[0])["filename"]) == good
                    && Convert.ToString(((Dictionary<string, object>)saved[0])["organization"]) == "GOV"
                    && Convert.ToString(((Dictionary<string, object>)saved[0])["sender"]) == "vivian.shaw@example.mil",
                "An approved sender's correctly named PDF must be copied to its organization intake."
            );
            Assert(
                File.Exists(Path.Combine(workspace, "Organizations", "GOV", good))
                    && File.ReadAllBytes(Path.Combine(workspace, "Organizations", "GOV", good)).SequenceEqual(pdf),
                "The intake copy must land at the organization root, where Daily Sync reviews new evidence."
            );
            Assert(
                reasonFor(skipped, "Shaw_Vivian_(GOV)_DTA_Training_27AUG2026.pdf").Contains("not the Official Email")
                    && reasonFor(skipped, "scan001.pdf").Contains("does not follow")
                    && reasonFor(skipped, "Shaw_Vivian_(XYZ)_DTA_Training_26AUG2026.pdf")
                        .Contains("No organization folder")
                    && reasonFor(skipped, "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_26AUG2026.pdf").Contains("not a PDF")
                    && reasonFor(skipped, "Shaw_Vivian_(GOV)_SAAR_26AUG2026.pdf").Contains("did not reveal")
                    && reasonFor(skipped, "Shaw_Vivian_(GOV)_Form.docx").Contains("DOCX file, not a PDF"),
                "Every skipped attachment must carry the reason it was not copied."
            );
            Assert(
                Convert.ToInt32(first["scanned"]) == 7
                    && Convert.ToInt32(first["withoutPdf"]) == 1
                    && skipped.Length == 6
                    && skipped.Cast<Dictionary<string, object>>().All(entry => entry.ContainsKey("held")),
                "Every attachment an operator can resolve must be held in Needs Attention."
            );
            const string unmatched = "Shaw_Vivian_(XYZ)_DTA_Training_26AUG2026.pdf";
            var heldList =
                (Dictionary<string, object>)Json.DeserializeObject(storage.OutlookIntakeHeld("intake", "GET", null));
            object[] heldEntries = (object[])heldList["held"];
            Func<string, Dictionary<string, object>> heldFor = filename =>
                heldEntries
                    .Cast<Dictionary<string, object>>()
                    .FirstOrDefault(entry => Convert.ToString(entry["filename"]) == filename);
            Func<string, string> heldIdFor = filename =>
            {
                var entry = heldFor(filename);
                return entry == null ? null : Convert.ToString(entry["id"]);
            };
            Func<string, string> reasonOf = filename =>
            {
                var entry = heldFor(filename);
                return entry == null ? null : Convert.ToString(entry["reason"]);
            };
            string heldId = heldIdFor(unmatched);
            Assert(
                heldEntries.Length == 6
                    && reasonOf(unmatched) == "organization"
                    && Convert.ToString(heldFor(unmatched)["code"]) == "XYZ"
                    && reasonOf("scan001.pdf") == "filename"
                    && reasonOf("Shaw_Vivian_(GOV)_DTA_Training_27AUG2026.pdf") == "sender"
                    && reasonOf("Shaw_Vivian_(GOV)_SAAR_26AUG2026.pdf") == "sender"
                    && reasonOf("Shaw_Vivian_(GOV)_DoD_Cyber_Cert_26AUG2026.pdf") == "invalid"
                    && reasonOf("Shaw_Vivian_(GOV)_Form.docx") == "invalid"
                    && ((object[])heldList["organizations"])
                        .Cast<object>()
                        .Any(value => Convert.ToString(value) == "GOV"),
                "Each held attachment must say why it needs attention and offer this system's organizations."
            );
            Assert(
                PortableStorage.OutlookIntakeCorrectedFilename(unmatched, "GOV")
                    == "Shaw_Vivian_(GOV)_DTA_Training_26AUG2026.pdf"
                    && PortableStorage.OutlookIntakeCorrectedFilename(unmatched, "Acme Corp")
                        == "Shaw_Vivian_(Acme_Corp)_DTA_Training_26AUG2026.pdf"
                    && PortableStorage.OutlookOrganizationMatches("acme_corp", "Acme Corp"),
                "Assigning an organization must correct the (ORG) in the filename the way the app writes organization names."
            );
            Func<string, Type> refusal = requestJson =>
            {
                try
                {
                    storage.OutlookIntakeHeld("intake", "POST", Encoding.UTF8.GetBytes(requestJson));
                    return null;
                }
                catch (Exception error)
                {
                    return error.GetType();
                }
            };
            Assert(
                refusal("{\"id\":\"" + heldId + "\",\"organization\":\"NOPE\"}") == typeof(InvalidDataException)
                    && refusal("{\"id\":\"..\\\\..\\\\x\",\"organization\":\"GOV\"}") == typeof(InvalidDataException),
                "A held attachment may be assigned only to an existing organization by its exact hold id."
            );
            Assert(
                !Directory
                    .EnumerateFiles(Path.Combine(workspace, "Organizations"), "*", SearchOption.AllDirectories)
                    .Any(path =>
                        path.IndexOf("Cyber_Cert", StringComparison.OrdinalIgnoreCase) >= 0
                        || path.IndexOf("XYZ", StringComparison.OrdinalIgnoreCase) >= 0
                        || path.IndexOf("User_Agreement", StringComparison.OrdinalIgnoreCase) >= 0
                        || path.IndexOf("scan001", StringComparison.OrdinalIgnoreCase) >= 0
                    ),
                "Held attachments must never reach the evidence workspace before the operator corrects them."
            );
            byte[] changedPdf = Encoding.ASCII.GetBytes("%PDF-1.7\nchanged\n%%EOF\n");
            messages.Add(FakeOutlookMessage("<resend@example.mil>", "vivian.shaw@example.mil", good, pdf));
            messages.Add(FakeOutlookMessage("<changed@example.mil>", "vivian.shaw@example.mil", good, changedPdf));
            messages.Add(
                FakeOutlookMessage("<noorg-resend@example.mil>", "vivian.shaw@example.mil", unmatched, xyzPdf)
            );
            messages.Add(
                FakeOutlookMessage(
                    "<noorg-qq@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(QQ)_User_Agreement_26AUG2026.pdf",
                    qqPdf
                )
            );
            messages.Add(
                FakeOutlookMessage(
                    "<noorg-zz@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(ZZ)_SAAR_26AUG2026.pdf",
                    pdfFor("zz")
                )
            );
            var second =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "intake",
                            "RAPTOR Intake",
                            messages,
                            new[] { "vivian.shaw@example.mil" }
                        )
                    );
            object[] secondSkipped = (object[])second["skipped"];
            Assert(
                ((object[])second["saved"]).Length == 0 && Convert.ToInt32(second["previouslyProcessed"]) == 7,
                "Messages fully handled or held on an earlier check must not be processed again."
            );
            Assert(
                secondSkipped
                    .Cast<Dictionary<string, object>>()
                    .Any(entry =>
                        entry.ContainsKey("duplicate")
                        && !entry.ContainsKey("held")
                        && Convert
                            .ToString(entry["reason"])
                            .Contains("Duplicate: this exact PDF is already waiting for Sync as " + good + " in GOV")
                    )
                    && secondSkipped
                        .Cast<Dictionary<string, object>>()
                        .Any(entry =>
                            entry.ContainsKey("duplicate")
                            && Convert.ToString(entry["reason"]).Contains("already in Needs Attention as " + unmatched)
                        )
                    && Convert.ToInt32(second["duplicates"]) == 2
                    && secondSkipped
                        .Cast<Dictionary<string, object>>()
                        .Any(entry =>
                            Convert.ToString(entry["reason"]).Contains("different file with this name")
                            && entry.ContainsKey("held")
                        ),
                "A resent or conflicting attachment must never overwrite evidence already waiting for Sync, and an exact resend is reported as a duplicate."
            );
            heldEntries = (object[])
                ((Dictionary<string, object>)Json.DeserializeObject(storage.OutlookIntakeHeld("intake", "GET", null)))[
                    "held"
                ];
            Assert(
                heldEntries.Length == 9
                    && heldIdFor(unmatched) == heldId
                    && heldEntries
                        .Cast<Dictionary<string, object>>()
                        .Count(entry =>
                            Convert.ToString(entry["reason"]) == "conflict"
                            && Convert.ToString(entry["organization"]) == "GOV"
                        ) == 1,
                "A resent copy of a held attachment must not be held twice, and a name conflict must be held with its organization."
            );
            Func<string, Dictionary<string, object>> post = requestJson =>
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.OutlookIntakeHeld("intake", "POST", Encoding.UTF8.GetBytes(requestJson))
                    );
            Exception nameCheckFailure = null;
            int nameCheckCalls = 0;
            PortableStorage.OutlookHeldNameCheckForTests = delegate(string ignored)
            {
                if (nameCheckCalls++ == 0)
                    throw new IOException("The shared folder for Doe_Jane test evidence is offline.");
            };
            try
            {
                post("{\"id\":\"" + heldId + "\",\"organization\":\"GOV\"}");
            }
            catch (Exception error)
            {
                nameCheckFailure = error;
            }
            finally
            {
                PortableStorage.OutlookHeldNameCheckForTests = null;
            }
            var stillHeld =
                (Dictionary<string, object>)Json.DeserializeObject(storage.OutlookIntakeHeld("intake", "GET", null));
            Assert(
                nameCheckFailure is IOException
                    && nameCheckFailure.Message == "The shared folder for Doe_Jane test evidence is offline."
                    && nameCheckCalls == 1
                    && ((object[])stillHeld["held"])
                        .Cast<Dictionary<string, object>>()
                        .Any(entry => Convert.ToString(entry["id"]) == heldId),
                "An unexpected failure while checking a correction against recorded names must be reported as itself, not as the attachment changing, and must leave the hold in place."
            );
            Exception notFoundFailure = null;
            PortableStorage.OutlookHeldNameCheckForTests = delegate(string ignored)
            {
                throw new FileNotFoundException("The organization list for Doe_Jane test evidence is missing.");
            };
            try
            {
                post("{\"id\":\"" + heldId + "\",\"organization\":\"GOV\"}");
            }
            catch (Exception error)
            {
                notFoundFailure = error;
            }
            finally
            {
                PortableStorage.OutlookHeldNameCheckForTests = null;
            }
            stillHeld =
                (Dictionary<string, object>)Json.DeserializeObject(storage.OutlookIntakeHeld("intake", "GET", null));
            Assert(
                notFoundFailure is FileNotFoundException
                    && notFoundFailure.Message == "The organization list for Doe_Jane test evidence is missing."
                    && ((object[])stillHeld["held"])
                        .Cast<Dictionary<string, object>>()
                        .Any(entry => Convert.ToString(entry["id"]) == heldId),
                "A not-found error while the hold's own files are still there must be reported as itself, not as the hold going away or the attachment changing."
            );
            File.WriteAllBytes(Path.Combine(workspace, "Organizations", "GOV", good), xyzPdf);
            var sameAssigned = post("{\"id\":\"" + heldId + "\",\"organization\":\"gov\"}");
            Assert(
                Convert.ToString(((Dictionary<string, object>)sameAssigned["assigned"])["filename"]) == good
                    && ((object[])sameAssigned["held"]).Length == 8
                    && File.ReadAllBytes(Path.Combine(workspace, "Organizations", "GOV", good)).SequenceEqual(xyzPdf),
                "Assigning a held attachment whose corrected file is already waiting must release the hold without a duplicate."
            );
            const string corrected = "Shaw_Vivian_(GOV)_User_Agreement_26AUG2026.pdf";
            var assigned = post(
                "{\"id\":\""
                    + heldIdFor("Shaw_Vivian_(QQ)_User_Agreement_26AUG2026.pdf")
                    + "\",\"organization\":\"GOV\"}"
            );
            Assert(
                Convert.ToString(((Dictionary<string, object>)assigned["assigned"])["organization"]) == "GOV"
                    && File.ReadAllBytes(Path.Combine(workspace, "Organizations", "GOV", corrected))
                        .SequenceEqual(qqPdf)
                    && ((object[])assigned["held"]).Length == 7,
                "Assigning an organization must copy the held PDF into that organization's intake with the corrected filename."
            );
            var dismissed = post(
                "{\"id\":\"" + heldIdFor("Shaw_Vivian_(ZZ)_SAAR_26AUG2026.pdf") + "\",\"dismiss\":true}"
            );
            Assert(
                ((object[])dismissed["held"]).Length == 6
                    && !Directory
                        .EnumerateFiles(Path.Combine(workspace, "Organizations"), "*SAAR*", SearchOption.AllDirectories)
                        .Any(),
                "Dismissing a held attachment must remove it without copying it to intake."
            );
            string scanId = heldIdFor("scan001.pdf");
            const string scanFixed = "Shaw_Vivian_(GOV)_8140_Cert_Memo_26AUG2026.pdf";
            Assert(
                refusal("{\"id\":\"" + scanId + "\",\"organization\":\"GOV\"}") == typeof(InvalidDataException)
                    && refusal(
                        "{\"id\":\""
                            + scanId
                            + "\",\"organization\":\"GOV\",\"filename\":\"Shaw_Vivian_(XYZ)_8140_Cert_Memo_26AUG2026.pdf\"}"
                    ) == typeof(InvalidDataException)
                    && refusal(
                        "{\"id\":\""
                            + scanId
                            + "\",\"organization\":\"GOV\",\"filename\":\"..\\\\Shaw_Vivian_(GOV)_x.pdf\"}"
                    ) == typeof(InvalidDataException),
                "A badly named attachment needs a corrected filename that is safe and uses the chosen organization."
            );
            var renamed = post(
                "{\"id\":\""
                    + scanId
                    + "\",\"organization\":\"GOV\",\"filename\":\""
                    + scanFixed
                    + "\",\"forUser\":\"Shaw, Vivian\"}"
            );
            Assert(
                Convert.ToString(((Dictionary<string, object>)renamed["assigned"])["filename"]) == scanFixed
                    && File.ReadAllBytes(Path.Combine(workspace, "Organizations", "GOV", scanFixed))
                        .SequenceEqual(pdfFor("scan")),
                "A corrected filename must be used for the intake copy."
            );
            post(
                "{\"id\":\""
                    + heldIdFor("Shaw_Vivian_(GOV)_DTA_Training_27AUG2026.pdf")
                    + "\",\"organization\":\"GOV\",\"forUser\":\"Shaw, Vivian\"}"
            );
            string conflictId = heldEntries
                .Cast<Dictionary<string, object>>()
                .Where(entry => Convert.ToString(entry["reason"]) == "conflict")
                .Select(entry => Convert.ToString(entry["id"]))
                .First();
            Assert(
                refusal("{\"id\":\"" + conflictId + "\",\"organization\":\"GOV\"}")
                    == typeof(InvalidOperationException),
                "Retrying a name conflict before Sync must not overwrite the waiting file."
            );
            File.Delete(Path.Combine(workspace, "Organizations", "GOV", good));
            post("{\"id\":\"" + conflictId + "\",\"organization\":\"GOV\"}");
            Assert(
                File.ReadAllBytes(Path.Combine(workspace, "Organizations", "GOV", good)).SequenceEqual(changedPdf),
                "After Sync moves the waiting file, Retry must copy the held version."
            );
            Assert(
                refusal(
                    "{\"id\":\""
                        + heldIdFor("Shaw_Vivian_(GOV)_DoD_Cyber_Cert_26AUG2026.pdf")
                        + "\",\"organization\":\"GOV\"}"
                ) == typeof(InvalidOperationException),
                "A file that is not a usable PDF can only be dismissed."
            );
            var cleared = post("{\"dismissAll\":true,\"reason\":\"invalid\"}");
            object[] remaining = (object[])cleared["held"];
            Assert(
                Convert.ToInt32(cleared["dismissedCount"]) == 2
                    && remaining.Length == 1
                    && Convert.ToString(((Dictionary<string, object>)remaining[0])["filename"])
                        == "Shaw_Vivian_(GOV)_SAAR_26AUG2026.pdf",
                "Dismiss All for one reason must leave the other held attachments."
            );
            Assert(
                refusal("{\"id\":\"" + heldId + "\",\"organization\":\"GOV\"}") == typeof(FileNotFoundException),
                "A released hold cannot be reused."
            );
            string heldAudit = storage.ReadAuditLogs("intake");
            Assert(
                heldAudit.Contains(
                    "OUTLOOK INTAKE CORRECTED BY OPERATOR: Shaw_Vivian_(QQ)_User_Agreement_26AUG2026.pdf from vivian.shaw@example.mil (organization); organization GOV; copied to organization intake as "
                        + corrected
                )
                    && heldAudit.Contains(
                        "OUTLOOK INTAKE CORRECTED BY OPERATOR: scan001.pdf from vivian.shaw@example.mil (filename); accepted for Shaw, Vivian; organization GOV; copied to organization intake as "
                            + scanFixed
                    )
                    && heldAudit.Contains("from someone@example.com (sender); accepted for Shaw, Vivian")
                    && heldAudit.Contains("the same file was already waiting for Sync")
                    && heldAudit.Contains(
                        "OUTLOOK INTAKE HELD ATTACHMENT DISMISSED: Shaw_Vivian_(ZZ)_SAAR_26AUG2026.pdf"
                    )
                    && heldAudit.Contains(
                        "OUTLOOK INTAKE NEEDS ATTENTION CLEARED: 2 held attachments dismissed (invalid)"
                    ),
                "Every correction and dismissal must be audited."
            );
            Assert(
                LauncherPolicy.StorageActionRequiresLease("outlook-held", "POST")
                    && LauncherPolicy.StorageActionRequiresSerialization("outlook-held")
                    && LauncherPolicy.RequestBodyLimit("/api/storage/system/outlook-held", "POST") == 4 * 1024,
                "Correcting held Outlook attachments must require Full Access and a small request."
            );
            bool rejected = false;
            try
            {
                storage.ProcessOutlookIntake("intake", "RAPTOR Intake", messages, new[] { "", "nobody" });
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            Assert(rejected, "Outlook intake must refuse to run without at least one approved sender.");
            Assert(
                storage
                    .ReadAuditLogs("intake")
                    .Contains("OUTLOOK INTAKE: folder RAPTOR Intake; 7 messages read; 1 PDF attachments copied"),
                "Every Outlook intake run must be recorded in the audit chain."
            );
            byte[] recordedPdf = Encoding.ASCII.GetBytes("%PDF-1.4\nrecorded plain\n%%EOF\n"),
                zippedPdf = Encoding.ASCII.GetBytes("%PDF-1.4\nrecorded zipped\n%%EOF\n"),
                freshPdf = Encoding.ASCII.GetBytes("%PDF-1.4\nnot recorded\n%%EOF\n");
            const string zipName = "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_01JAN2026.pdf.zip";
            byte[] recordedZip = TimestampedEvidenceZip(zipName.Substring(0, zipName.Length - 4), zippedPdf, 1);
            Assert(
                storage.StoreEvidence("intake", "GOV", "DoD Cyber Cert", zipName, recordedZip) == zipName,
                "The zipped recorded-evidence fixture must be stored locally."
            );
            var recordedDatabase =
                (Dictionary<string, object>)Json.DeserializeObject(Database("vivian.shaw@example.mil"));
            ((Dictionary<string, object>)((object[])recordedDatabase["users"])[0])["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "DTA Training" },
                    { "filename", "Shaw_Vivian_(GOV)_DTA_Training_01JAN2026.pdf" },
                    { "sha256", Sha256(recordedPdf) },
                },
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", zipName },
                    { "sha256", Sha256(recordedZip) },
                },
            };
            storage.SaveSystemState(
                "intake",
                Encoding.UTF8.GetBytes(
                    Json.Serialize(
                        new Dictionary<string, object> { { "database", recordedDatabase }, { "csv", "recorded" } }
                    )
                )
            );
            Func<string, List<OutlookIntakeMessage>> duplicates = suffix => new List<OutlookIntakeMessage>
            {
                FakeOutlookMessage(
                    "<dup-plain" + suffix + "@example.com>",
                    "someone.else@example.com",
                    "renamed copy.pdf",
                    recordedPdf
                ),
                FakeOutlookMessage(
                    "<dup-zip" + suffix + "@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_02FEB2026.pdf",
                    zippedPdf
                ),
                FakeOutlookMessage(
                    "<fresh" + suffix + "@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(GOV)_User_Agreement_03MAR2026.pdf",
                    freshPdf
                ),
            };
            int heldBefore = (
                (object[])
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(storage.OutlookIntakeHeld("intake", "GET", null))
                    )["held"]
            ).Length;
            var recordedRun =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "intake",
                            "RAPTOR Intake",
                            duplicates("-1"),
                            new[] { "vivian.shaw@example.mil" }
                        )
                    );
            object[] recordedSkipped = (object[])recordedRun["skipped"];
            Assert(
                Convert.ToInt32(recordedRun["alreadyRecorded"]) == 2
                    && ((object[])recordedRun["saved"]).Length == 1
                    && reasonFor(recordedSkipped, "renamed copy.pdf")
                        .Contains("Already recorded for Shaw, Vivian (DTA Training)")
                    && reasonFor(recordedSkipped, "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_02FEB2026.pdf")
                        .Contains("Already recorded for Shaw, Vivian (DoD Cyber Cert)"),
                "A PDF already recorded in the database, plain or zipped, must be skipped whoever sends it and however it is named."
            );
            Assert(
                recordedSkipped
                    .Cast<Dictionary<string, object>>()
                    .All(entry => entry.ContainsKey("recorded") && !entry.ContainsKey("held"))
                    && (
                        (object[])
                            (
                                (Dictionary<string, object>)
                                    Json.DeserializeObject(storage.OutlookIntakeHeld("intake", "GET", null))
                            )["held"]
                    ).Length == heldBefore,
                "An already-recorded copy must never be held for correction."
            );
            Assert(
                !Directory.EnumerateFiles(Path.Combine(workspace, "Organizations", "GOV"), "*02FEB2026*").Any()
                    && File.Exists(
                        Path.Combine(
                            workspace,
                            "Organizations",
                            "GOV",
                            "Shaw_Vivian_(GOV)_User_Agreement_03MAR2026.pdf"
                        )
                    ),
                "Only the attachment that is not already recorded may reach organization intake."
            );
            Assert(
                storage
                    .ReadAuditLogs("intake")
                    .Contains(
                        "1 PDF attachments copied to organization intake for Sync review; 2 attachments skipped; 2 already recorded"
                    ),
                "The intake audit entry must count already-recorded copies."
            );
            var cachedRun =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "intake",
                            "RAPTOR Intake",
                            duplicates("-2"),
                            new[] { "vivian.shaw@example.mil" }
                        )
                    );
            Assert(
                Convert.ToInt32(cachedRun["alreadyRecorded"]) == 2
                    && ((object[])cachedRun["saved"]).Length == 0
                    && File.Exists(Path.Combine(storage.OutlookIntakeDirectory("intake"), "recorded-pdf-hashes.json")),
                "The zipped-PDF hash cache must keep recognizing recorded evidence on later checks."
            );
            string recordedCachePath = Path.Combine(
                storage.OutlookIntakeDirectory("intake"),
                "recorded-pdf-hashes.json"
            );
            Assert(
                File.ReadAllText(recordedCachePath).Contains(Sha256(recordedZip)),
                "The zipped-PDF cache must be keyed by the recorded container hash, so later checks need no file access to use it."
            );
            File.WriteAllText(
                recordedCachePath,
                "{\"C:\\\\old\\\\path.pdf.zip|10|20\":\"" + Sha256(zippedPdf) + "\"}",
                Encoding.UTF8
            );
            storage.OutlookRecordedHashBudget = TimeSpan.Zero;
            var namedRun =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "intake",
                            "RAPTOR Intake",
                            new List<OutlookIntakeMessage>
                            {
                                FakeOutlookMessage(
                                    "<dup-named@example.mil>",
                                    "vivian.shaw@example.mil",
                                    zipName.Substring(0, zipName.Length - 4),
                                    zippedPdf
                                ),
                            },
                            new[] { "vivian.shaw@example.mil" }
                        )
                    );
            Assert(
                Convert.ToInt32(namedRun["alreadyRecorded"]) == 1 && ((object[])namedRun["saved"]).Length == 0,
                "With no time left for the full index, a re-sent file with the stored file's name must still be checked against that file and skipped."
            );
            Assert(
                File.ReadAllText(recordedCachePath).Contains(Sha256(recordedZip))
                    && !File.ReadAllText(recordedCachePath).Contains("old"),
                "A zip checked by name must be cached, and old path-keyed cache entries dropped."
            );
            var budgetIndex = storage.OutlookRecordedEvidence("intake");
            Assert(
                budgetIndex.Pending == 0
                    && budgetIndex.HashedThisCheck == 0
                    && budgetIndex.Hashes.ContainsKey(Sha256(zippedPdf)),
                "A cached zip must be recognized without reading it again."
            );
            File.Delete(recordedCachePath);
            var unbudgeted = storage.OutlookRecordedEvidence("intake");
            Assert(
                unbudgeted.Pending == 1
                    && unbudgeted.HashedThisCheck == 0
                    && !unbudgeted.Hashes.ContainsKey(Sha256(zippedPdf)),
                "With no time budget, the full index must not read any stored zip."
            );
            storage.OutlookRecordedHashBudget = TimeSpan.FromSeconds(30);
            var budgeted = storage.OutlookRecordedEvidence("intake");
            Assert(
                budgeted.HashedThisCheck == 1 && budgeted.Hashes.ContainsKey(Sha256(zippedPdf)),
                "Within its time budget, the index must read uncached zips."
            );
            string readingRoot = Path.Combine(parent, "outlook-reading");
            int saveCalls = 0;
            var toStage = new List<OutlookIntakeMessage>
            {
                FakeOutlookMessage(
                    "<dup-plain-1@example.com>",
                    "someone.else@example.com",
                    "renamed copy.pdf",
                    recordedPdf
                ),
                FakeOutlookMessage(
                    "<stage-new@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(GOV)_User_Agreement_04APR2026.pdf",
                    pdfFor("staged")
                ),
            };
            toStage[0].Attachments[0].SaveAs = path =>
            {
                saveCalls++;
                File.WriteAllBytes(path, recordedPdf);
            };
            toStage[1]
                .Attachments.Add(
                    new OutlookIntakeAttachment
                    {
                        Filename = "Shaw form.docx",
                        SaveAs = path =>
                        {
                            saveCalls++;
                        },
                    }
                );
            toStage[1]
                .Attachments.Add(
                    new OutlookIntakeAttachment
                    {
                        Filename = "broken.pdf",
                        SaveAs = path =>
                        {
                            throw new IOException("Outlook refused the attachment.");
                        },
                    }
                );
            List<OutlookIntakeMessage> stagedMessages = storage.StageOutlookIntakeMessages(
                "intake",
                toStage,
                readingRoot,
                CancellationToken.None
            );
            Assert(
                stagedMessages.Count == 2 && stagedMessages[0].Attachments.Count == 0 && saveCalls == 0,
                "A message filed on an earlier check must be counted without copying its attachments out of Outlook again."
            );
            Assert(
                stagedMessages[1].Attachments.Count == 3
                    && stagedMessages[1].Attachments[0].SaveAs != null
                    && stagedMessages[1].Attachments[1].SaveAs == null
                    && stagedMessages[1].Attachments[2].SaveAs == null
                    && Directory.EnumerateFiles(readingRoot).Count() == 1,
                "New PDFs must be copied to this computer before filing; other documents are kept by name only, and a PDF Outlook would not provide is left for a later check."
            );
            var stagedRun =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "intake",
                            "RAPTOR Intake",
                            stagedMessages,
                            new[] { "vivian.shaw@example.mil" }
                        )
                    );
            Assert(
                ((object[])stagedRun["saved"]).Length == 1
                    && Convert.ToInt32(stagedRun["previouslyProcessed"]) == 1
                    && File.Exists(
                        Path.Combine(
                            workspace,
                            "Organizations",
                            "GOV",
                            "Shaw_Vivian_(GOV)_User_Agreement_04APR2026.pdf"
                        )
                    ),
                "Filing staged copies must work exactly like filing directly from Outlook."
            );
            byte[] twinPdf = pdfFor("twin");
            var twins = new List<OutlookIntakeMessage>
            {
                FakeOutlookMessage(
                    "<twin-1@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(GOV)_DTA_Training_05MAY2026.pdf",
                    twinPdf
                ),
                FakeOutlookMessage(
                    "<twin-2@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(GOV)_DTA_Training_06MAY2026.pdf",
                    twinPdf
                ),
                FakeOutlookMessage("<twin-3@example.com>", "stranger@example.com", "scan777.pdf", twinPdf),
                FakeOutlookMessage(
                    "<waiting-copy@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(GOV)_User_Agreement_07JUL2026.pdf",
                    freshPdf
                ),
                FakeOutlookMessage(
                    "<held-copy@example.mil>",
                    "vivian.shaw@example.mil",
                    "Shaw_Vivian_(GOV)_SAAR_09SEP2026.pdf",
                    hiddenPdf
                ),
            };
            int heldBeforeTwins = (
                (object[])
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(storage.OutlookIntakeHeld("intake", "GET", null))
                    )["held"]
            ).Length;
            var twinRun =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ProcessOutlookIntake(
                            "intake",
                            "RAPTOR Intake",
                            twins,
                            new[] { "vivian.shaw@example.mil" }
                        )
                    );
            object[] twinSkipped = (object[])twinRun["skipped"];
            Assert(
                ((object[])twinRun["saved"]).Length == 1
                    && Convert.ToInt32(twinRun["duplicates"]) == 4
                    && twinSkipped
                        .Cast<Dictionary<string, object>>()
                        .All(entry => entry.ContainsKey("duplicate") && !entry.ContainsKey("held")),
                "Only the first copy of a PDF may be copied; every later copy in the same check, waiting for Sync, or held in Needs Attention is a duplicate."
            );
            Assert(
                reasonFor(twinSkipped, "Shaw_Vivian_(GOV)_DTA_Training_06MAY2026.pdf")
                    .Contains("copied earlier in this check as Shaw_Vivian_(GOV)_DTA_Training_05MAY2026.pdf in GOV")
                    && reasonFor(twinSkipped, "scan777.pdf").Contains("copied earlier in this check")
                    && reasonFor(twinSkipped, "Shaw_Vivian_(GOV)_User_Agreement_07JUL2026.pdf")
                        .Contains("already waiting for Sync as Shaw_Vivian_(GOV)_User_Agreement_03MAR2026.pdf in GOV")
                    && reasonFor(twinSkipped, "Shaw_Vivian_(GOV)_SAAR_09SEP2026.pdf")
                        .Contains("already in Needs Attention as Shaw_Vivian_(GOV)_SAAR_26AUG2026.pdf"),
                "Each duplicate must say where the same PDF already is, whatever name it was sent under."
            );
            string waitingAgreement = Path.Combine(
                workspace,
                "Organizations",
                "GOV",
                "Shaw_Vivian_(GOV)_User_Agreement_03MAR2026.pdf"
            );
            byte[] waitingBefore = File.ReadAllBytes(waitingAgreement),
                waitingChanged = waitingBefore.Concat(Encoding.ASCII.GetBytes("\n% changed\n")).ToArray();
            Func<byte[], string> waitingHash = bytes =>
            {
                using (var sha = SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            };
            bool listedBefore = storage.OutlookWaitingEvidence("intake").Hashes.ContainsKey(waitingHash(waitingBefore));
            File.WriteAllBytes(waitingAgreement, waitingChanged);
            OutlookWaitingIndex waitingAfter = storage.OutlookWaitingEvidence("intake");
            File.WriteAllBytes(waitingAgreement, waitingBefore);
            Assert(
                listedBefore
                    && waitingAfter.Hashes.ContainsKey(waitingHash(waitingChanged))
                    && !waitingAfter.Hashes.ContainsKey(waitingHash(waitingBefore)),
                "A waiting PDF changed since the last check must be hashed again, never matched by its old content."
            );
            Assert(
                !File.Exists(
                    Path.Combine(workspace, "Organizations", "GOV", "Shaw_Vivian_(GOV)_DTA_Training_06MAY2026.pdf")
                )
                    && !File.Exists(
                        Path.Combine(
                            workspace,
                            "Organizations",
                            "GOV",
                            "Shaw_Vivian_(GOV)_User_Agreement_07JUL2026.pdf"
                        )
                    )
                    && (
                        (object[])
                            (
                                (Dictionary<string, object>)
                                    Json.DeserializeObject(storage.OutlookIntakeHeld("intake", "GET", null))
                            )["held"]
                    ).Length == heldBeforeTwins,
                "A duplicate must not be copied to intake or held for correction."
            );
            Assert(
                storage
                    .ReadAuditLogs("intake")
                    .Contains(
                        "1 PDF attachments copied to organization intake for Sync review; 4 attachments skipped; 0 already recorded; 4 duplicates of PDFs already waiting"
                    ),
                "The intake audit entry must count duplicates."
            );
            var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            bool stopped = false;
            try
            {
                storage.StageOutlookIntakeMessages(
                    "intake",
                    new List<OutlookIntakeMessage>
                    {
                        FakeOutlookMessage("<late@example.mil>", "vivian.shaw@example.mil", "late.pdf", freshPdf),
                    },
                    Path.Combine(parent, "outlook-reading-late"),
                    cancelled.Token
                );
            }
            catch (OperationCanceledException)
            {
                stopped = true;
            }
            Assert(
                stopped && !Directory.EnumerateFiles(Path.Combine(parent, "outlook-reading-late")).Any(),
                "A check that has timed out must stop reading Outlook before copying anything more."
            );
            Assert(
                PortableStorage.ValidOutlookSendFrom(" Compliance@Example.mil ") == "compliance@example.mil"
                    && PortableStorage.ValidOutlookSendFrom("") == null,
                "The Send From mailbox must be stored as one plain lower-case address."
            );
            foreach (string invalid in new[] { "Compliance <compliance@example.mil>", "compliance", "a@b.mil;c@d.mil" })
            {
                bool refused = false;
                try
                {
                    PortableStorage.ValidOutlookSendFrom(invalid);
                }
                catch (InvalidDataException)
                {
                    refused = true;
                }
                Assert(refused, "The Send From mailbox must reject " + invalid + ".");
            }
            Assert(
                LauncherPolicy.StorageActionRequiresLease("outlook-sender", "POST")
                    && LauncherPolicy.RequestBodyLimit("/api/storage/system/outlook-sender", "POST") == 4 * 1024,
                "Changing the Send From mailbox must require Full Access and a small request."
            );
            Assert(
                storage.OutlookSendFromSetting("intake", "GET", null) == "{\"address\":\"\"}"
                    && storage.ReadOutlookSendFrom() == null,
                "A computer without a Send From mailbox must use the operator's default Outlook account."
            );
            Assert(
                storage.OutlookSendFromSetting(
                    "intake",
                    "POST",
                    Encoding.UTF8.GetBytes("{\"address\":\"Compliance@Example.mil\"}")
                ) == "{\"address\":\"compliance@example.mil\"}"
                    && storage.ReadOutlookSendFrom() == "compliance@example.mil",
                "The Send From mailbox must be saved on this computer."
            );
            Assert(
                storage
                    .ReadAuditLogs("intake")
                    .Contains(
                        "OUTLOOK SEND FROM CHANGED ON THIS COMPUTER: from default Outlook account to compliance@example.mil"
                    ),
                "Changing the Send From mailbox must be audited."
            );
            bool badSender = false;
            try
            {
                storage.OutlookSendFromSetting(
                    "intake",
                    "POST",
                    Encoding.UTF8.GetBytes("{\"address\":\"not an address\"}")
                );
            }
            catch (InvalidDataException)
            {
                badSender = true;
            }
            Assert(
                badSender && storage.ReadOutlookSendFrom() == "compliance@example.mil",
                "An invalid Send From entry must leave the saved mailbox unchanged."
            );
            Assert(
                storage.OutlookSendFromSetting("intake", "POST", Encoding.UTF8.GetBytes("{\"address\":\"\"}"))
                    == "{\"address\":\"\"}"
                    && storage.ReadOutlookSendFrom() == null,
                "Clearing the Send From mailbox must return drafts to the default Outlook account."
            );
        }
    }

    private static void RunLocalWorkflowLayout(string parent)
    {
        string shared = Path.Combine(parent, "workflow-layout-share"),
            cache = Path.Combine(parent, "workflow-layout", "mappings.json"),
            retainedPath = "",
            cachedPath = "";
        byte[] cachedBytes = null;
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\layout", cache))
        {
            Assert(
                storage.MapForFullSession("layout", shared, "layout-session"),
                "The local workflow test requires its own isolated editor lease."
            );
            var database = (Dictionary<string, object>)Json.DeserializeObject(Database("layout@example.mil"));
            byte[] initial = Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "initial" } })
            );
            var initialized =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("layout", initial));
            Assert(
                !Convert.ToBoolean(initialized["evidenceFastPath"]) && !Convert.ToBoolean(initialized["noChanges"]),
                "The first publication must retain one-time legacy evidence recovery instead of taking the routine fast path."
            );
            byte[] initialStatusRequest = Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "stateHash", initialized["stateHash"] } })
            );
            var initialStatus =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.WorkspaceStatus("layout", initialStatusRequest));
            Assert(
                Convert.ToBoolean(initialStatus["noChanges"])
                    && !Convert.ToBoolean(initialStatus["databaseChangePending"])
                    && Convert.ToInt32(initialStatus["pendingEvidenceCount"]) == 0
                    && !Convert.ToBoolean(initialStatus["interruptedRecovery"])
                    && !Convert.ToBoolean(initialStatus["evidenceWorkPending"]),
                "The local workspace status must answer a clean Session Commit from persisted constant-time metadata."
            );
            var noChanges =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("layout", initial));
            Assert(
                Convert.ToBoolean(noChanges["evidenceFastPath"])
                    && Convert.ToBoolean(noChanges["noChanges"])
                    && IsSha256(Convert.ToString(noChanges["stateHash"], CultureInfo.InvariantCulture))
                    && Convert.ToInt32(noChanges["publishedFiles"]) == 0
                    && Convert.ToInt32(noChanges["compressedForPublication"]) == 0,
                "A Session Commit with no database or evidence changes must return its verified state hash without evidence work or rewrites."
            );
            var databaseOnlyUser = (Dictionary<string, object>)((object[])database["users"])[0];
            databaseOnlyUser["email"] = "database-only@example.mil";
            byte[] databaseOnlyRequest = Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "database-only" } })
            );
            bool databaseMetadataInterrupted = false;
            PortableStorage.FailAfterStageForTests = "local-workspace-database-before-state";
            try
            {
                storage.SaveSystemState("layout", databaseOnlyRequest);
            }
            catch (IOException)
            {
                databaseMetadataInterrupted = true;
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            var interruptedDatabaseStatus =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.WorkspaceStatus("layout", initialStatusRequest));
            Assert(
                databaseMetadataInterrupted
                    && !Convert.ToBoolean(interruptedDatabaseStatus["metadataCurrent"])
                    && Convert.ToBoolean(interruptedDatabaseStatus["databaseChangePending"])
                    && !Convert.ToBoolean(interruptedDatabaseStatus["noChanges"]),
                "An interruption between the protected database and state metadata must remain dirty and force conservative recovery."
            );
            storage.SaveSystemState("layout", databaseOnlyRequest);
            var databaseOnly =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.PublishWorkspace("layout", databaseOnlyRequest));
            Assert(
                Convert.ToBoolean(databaseOnly["evidenceFastPath"])
                    && !Convert.ToBoolean(databaseOnly["noChanges"])
                    && IsSha256(Convert.ToString(databaseOnly["stateHash"], CultureInfo.InvariantCulture))
                    && Convert.ToInt32(databaseOnly["publishedFiles"]) == 0
                    && Convert.ToInt32(databaseOnly["compressedForPublication"]) == 0
                    && storage.ReadManifest("layout").Contains("database-only@example.mil"),
                "A JSON-only change must return its committed state hash and publish the database without scanning, compressing, hashing, or verifying evidence."
            );
            string workspace = storage.LocalWorkspacePath("layout"),
                incoming = Path.Combine(workspace, "Organizations", "GOV");
            string reviewMarker = Path.Combine(workspace, "System", "workspace-review-required.flag");
            File.WriteAllText(reviewMarker, "before-review");
            MethodInfo beginReview = typeof(PortableStorage).GetMethod(
                    "BeginLocalWorkspaceReview",
                    BindingFlags.Instance | BindingFlags.NonPublic
                ),
                completeReview = typeof(PortableStorage).GetMethod(
                    "CompleteLocalWorkspaceReview",
                    BindingFlags.Instance | BindingFlags.NonPublic
                );
            object staleReview = beginReview.Invoke(storage, new object[] { "layout", workspace });
            File.WriteAllText(reviewMarker, "changed-during-review");
            completeReview.Invoke(storage, new[] { staleReview });
            Assert(
                File.Exists(reviewMarker),
                "Completing an older workspace review must not erase a newer local-folder change marker."
            );
            object currentReview = beginReview.Invoke(storage, new object[] { "layout", workspace });
            completeReview.Invoke(storage, new[] { currentReview });
            Assert(
                !File.Exists(reviewMarker),
                "A successful current workspace review must clear its persistent marker and in-memory exposure."
            );
            var reviewedStatus =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.WorkspaceStatus(
                            "layout",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(
                                    new Dictionary<string, object> { { "stateHash", databaseOnly["stateHash"] } }
                                )
                            )
                        )
                    );
            Assert(
                Convert.ToBoolean(reviewedStatus["noChanges"]),
                "Clearing a successful review must restore the constant-time clean status instead of rescanning the exposed workspace forever."
            );
            string zipName = "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf.zip";
            byte[] zipBytes = EvidenceZip(zipName.Substring(0, zipName.Length - 4), PdfBytes());
            bool evidenceMetadataInterrupted = false;
            PortableStorage.FailAfterStageForTests = "local-evidence-map-before-count";
            try
            {
                storage.StoreEvidence("layout", "GOV", "DoD Cyber Cert", zipName, zipBytes);
            }
            catch (IOException)
            {
                evidenceMetadataInterrupted = true;
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
            }
            byte[] interruptedEvidenceStatusRequest = Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "stateHash", databaseOnly["stateHash"] } })
            );
            var interruptedEvidenceStatus =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.WorkspaceStatus("layout", interruptedEvidenceStatusRequest));
            Assert(
                evidenceMetadataInterrupted
                    && !Convert.ToBoolean(interruptedEvidenceStatus["metadataCurrent"])
                    && Convert.ToBoolean(interruptedEvidenceStatus["evidenceWorkPending"])
                    && !Convert.ToBoolean(interruptedEvidenceStatus["noChanges"]),
                "An interruption between the evidence map and pending-count update must invalidate constant-time metadata and force conservative recovery."
            );
            storage.StoreEvidence("layout", "GOV", "DoD Cyber Cert", zipName, zipBytes);
            byte[] pendingStatusRequest = Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "stateHash", databaseOnly["stateHash"] } })
            );
            var pendingStatus =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.WorkspaceStatus("layout", pendingStatusRequest));
            Assert(
                !Convert.ToBoolean(pendingStatus["noChanges"])
                    && !Convert.ToBoolean(pendingStatus["databaseChangePending"])
                    && Convert.ToInt32(pendingStatus["pendingEvidenceCount"]) == 1
                    && Convert.ToBoolean(pendingStatus["evidenceWorkPending"]),
                "Persisted evidence metadata must expose pending local publication work without enumerating workspace folders."
            );
            string transactionDirectory = Path.Combine(workspace, "System", "Storage Transactions"),
                transactionMarker = Path.Combine(transactionDirectory, "pending.flag");
            Directory.CreateDirectory(transactionDirectory);
            File.WriteAllText(transactionMarker, "1");
            var interruptedStatus =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.WorkspaceStatus("layout", pendingStatusRequest));
            File.Delete(transactionMarker);
            Assert(
                Convert.ToBoolean(interruptedStatus["interruptedRecovery"])
                    && Convert.ToBoolean(interruptedStatus["evidenceWorkPending"]),
                "The local workspace status must surface an interrupted file transaction from its constant-time marker."
            );
            string zipPath = "Organizations/GOV/GOV DoD Cyber Cert/" + zipName;
            var renamed =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.RelabelUserEvidence(
                            "layout",
                            zipPath,
                            "EDITORG",
                            "DoD Cyber Cert",
                            "Shaw_Vivian_(EDITORG)_DoD_Cyber_Cert_24AUG2026.pdf.zip"
                        )
                    );
            Assert(
                File.Exists(LocalEvidenceFile(storage, "layout", Convert.ToString(renamed["path"])))
                    && !Directory.Exists(Path.Combine(workspace, "Organizations", "EDITORG", "EDITORG DoD Cyber Cert")),
                "Identity edits must stage at the organization root without creating a local document-type folder."
            );
            string pdfUploadName = "Shaw_Vivian_(GOV)_User_Agreement_24AUG2026.pdf.zip";
            var pdfUpload =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.StoreEvidencePdf("layout", "GOV", "User Agreement", pdfUploadName, PdfBytes())
                    );
            Assert(
                File.Exists(Path.Combine(incoming, pdfUploadName))
                    && storage
                        .VerifyStoredEvidencePdf("layout", "GOV", "User Agreement", pdfUploadName, Sha256(PdfBytes()))
                        .Contains("\"stored\":true")
                    && Convert
                        .ToString(pdfUpload["path"])
                        .StartsWith("Organizations/GOV/GOV User Agreement/", StringComparison.Ordinal),
                "Manual PDF inputs must be accepted, verified, and zipped at the local organization root without creating document-type folders."
            );
            string originalSaar = "Shaw_Vivian_(GOV)_GEN_SAAR_24AUG2026.pdf",
                correctedSaar = "Shaw_Vivian_(GOV)_GEN_SAAR_25AUG2026.pdf";
            File.WriteAllBytes(Path.Combine(incoming, originalSaar), PdfBytes());
            var organized =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.OrganizeEvidence("layout", "Organizations/GOV/" + originalSaar, "SAAR")
                    );
            var normalized =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.NormalizeEvidenceFilename(
                            "layout",
                            Convert.ToString(organized["organized"]),
                            correctedSaar
                        )
                    );
            var compressed =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.CompressEvidence("layout", Convert.ToString(normalized["renamed"])));
            Assert(
                storage
                    .CompressEvidence("layout", Convert.ToString(normalized["renamed"]))
                    .Contains("\"alreadyCompleted\":true"),
                "Compression through a staged logical path must remain repeatable."
            );
            var archived =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ArchiveEvidence("layout", Convert.ToString(compressed["compressed"]))
                    );
            retainedPath = Convert.ToString(archived["archived"]);
            string pendingUpload = Path.Combine(workspace, "Organizations", "GOV", "GOV Complete", "Pending Upload");
            int retainedBeforeRetry = Directory.EnumerateFiles(pendingUpload).Count();
            var repeatedArchive =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ArchiveEvidence("layout", Convert.ToString(compressed["compressed"]))
                    );
            int retainedAfterRetry = Directory.EnumerateFiles(pendingUpload).Count();
            Assert(
                Convert.ToBoolean(repeatedArchive["alreadyCompleted"])
                    && Convert.ToString(repeatedArchive["archived"]) == retainedPath
                    && retainedBeforeRetry == retainedAfterRetry,
                "Retrying a completed local archive through its stale source path must resolve the pending upload without creating a second copy."
            );
            Assert(
                File.Exists(LocalEvidenceFile(storage, "layout", retainedPath))
                    && !Directory.Exists(Path.Combine(workspace, "Organizations", "GOV", "GOV SAAR Archive")),
                "Local archival must stage the ZIP in Pending Upload while tracking its shared archive destination in protected JSON."
            );
            string archiveOnlyPdf = "Archive_Only_(GOV)_GEN_SAAR_01JAN2025.pdf";
            File.WriteAllBytes(Path.Combine(incoming, archiveOnlyPdf), PdfBytes());
            var archiveOnly =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.ArchiveEvidence("layout", "Organizations/GOV/" + archiveOnlyPdf));
            string duplicateCommittedIntake = Path.Combine(incoming, archiveOnlyPdf + ".zip");
            File.WriteAllBytes(duplicateCommittedIntake, EvidenceZip(archiveOnlyPdf, PdfBytes()));
            string autoPdf = "Shaw_Vivian_(GOV)_GEN_SAAR_26AUG2026.pdf";
            File.WriteAllBytes(Path.Combine(incoming, autoPdf), PdfBytes());
            var autoOrganized =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.OrganizeEvidence("layout", "Organizations/GOV/" + autoPdf, "SAAR"));
            Assert(
                Convert
                    .ToString(autoOrganized["organized"])
                    .StartsWith("Organizations/GOV/GOV SAAR/", StringComparison.Ordinal),
                "Organization must return its tracked shared destination without making that directory locally."
            );
            string looseAssociatedPdf = "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_25AUG2026.pdf",
                looseAssociatedPath = Path.Combine(workspace, "Organizations", "GOV", looseAssociatedPdf),
                looseAssociatedDestination = "Organizations/GOV/GOV DoD Cyber Cert/" + looseAssociatedPdf;
            File.WriteAllBytes(looseAssociatedPath, PdfBytes());
            string directZipName = "Shaw_Vivian_(GOV)_Priv_User_Training_25AUG2026.pdf.zip",
                directZipPath = Path.Combine(incoming, directZipName),
                directZipDestination = "Organizations/GOV/GOV Privileged User Training/" + directZipName;
            byte[] directZipBytes = EvidenceZip(directZipName.Substring(0, directZipName.Length - 4), PdfBytes());
            File.WriteAllBytes(directZipPath, directZipBytes);
            string directLoosePdf = directZipPath.Substring(0, directZipPath.Length - 4);
            File.WriteAllBytes(directLoosePdf, PdfBytes());
            var user = (Dictionary<string, object>)((object[])database["users"])[0];
            user["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", autoPdf },
                    { "sha256", Sha256(PdfBytes()) },
                },
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", looseAssociatedPdf },
                    { "path", looseAssociatedDestination },
                    { "sha256", Sha256(PdfBytes()) },
                },
                new Dictionary<string, object>
                {
                    { "kind", "Privileged User Training" },
                    { "filename", directZipName },
                    { "path", directZipDestination },
                    { "sha256", Sha256(directZipBytes) },
                },
            };
            MethodInfo canonicalPublication = typeof(PortableStorage).GetMethod(
                "CanonicalPublicationRelative",
                BindingFlags.Static | BindingFlags.NonPublic
            );
            string staleActiveDestination = "Organizations/GOV/Legacy Upload/" + directZipName,
                reroutedActiveDestination = Convert.ToString(
                    canonicalPublication.Invoke(null, new object[] { database, staleActiveDestination, directZipName })
                );
            Assert(
                reroutedActiveDestination == directZipDestination,
                "Publication must route an associated active artifact to its canonical document-type folder even when a stale routing map names another organization subfolder."
            );
            string retainedArchiveDestination = "Organizations/GOV/GOV Archive/2026-08-25/" + directZipName;
            Assert(
                Convert.ToString(
                    canonicalPublication.Invoke(
                        null,
                        new object[] { database, retainedArchiveDestination, directZipName }
                    )
                ) == retainedArchiveDestination,
                "Publication must preserve an intentional Archive destination instead of promoting historical evidence back to an active folder."
            );
            string orphanPdf = Path.Combine(
                workspace,
                "Organizations",
                "GOV",
                "Gendell_Mark_(GOV)_PRIV_ADM_SAAR_06SEP2023.pdf"
            );
            File.WriteAllBytes(orphanPdf, PdfBytes());
            string csv = PublicationCsv("GOV", autoPdf);
            byte[] publication = Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", csv } })
            );
            var result =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("layout", publication));
            storage.FinalizeMappedBackups();
            Assert(
                Convert.ToInt32(result["compressedForPublication"]) == 3
                    && Convert.ToInt32(result["deferredLocalPdfs"]) == 0,
                "Publication must recover and ZIP associated PDFs from stale logical paths plus locally staged PDFs without walking unrelated local files; Daily Sync remains responsible for unassociated loose evidence."
            );
            var savedUser =
                (Dictionary<string, object>)((object[])((Dictionary<string, object>)result["manifest"])["users"])[0];
            var artifact = (Dictionary<string, object>)((object[])savedUser["artifacts"])[0];
            cachedPath = Convert.ToString(artifact["path"]);
            Assert(
                Convert.ToString(artifact["filename"]) == autoPdf + ".zip"
                    && File.Exists(Path.Combine(shared, cachedPath.Replace('/', Path.DirectorySeparatorChar)))
                    && File.Exists(Path.Combine(shared, retainedPath.Replace('/', Path.DirectorySeparatorChar))),
                "Shared publication must contain verified ZIPs in the authoritative document-type and SAAR Archive destinations."
            );
            var savedCyber = (Dictionary<string, object>)((object[])savedUser["artifacts"])[1];
            Assert(
                Convert.ToString(savedCyber["filename"]) == looseAssociatedPdf + ".zip"
                    && File.Exists(
                        Path.Combine(
                            shared,
                            Convert.ToString(savedCyber["path"]).Replace('/', Path.DirectorySeparatorChar)
                        )
                    ),
                "A locally associated loose PDF with a stale canonical path must be recovered, compressed, and published instead of blocking the session commit."
            );
            var savedTraining = (Dictionary<string, object>)((object[])savedUser["artifacts"])[2];
            Assert(
                Convert.ToString(savedTraining["filename"]) == directZipName
                    && File.Exists(
                        Path.Combine(
                            shared,
                            Convert.ToString(savedTraining["path"]).Replace('/', Path.DirectorySeparatorChar)
                        )
                    )
                    && !File.Exists(directZipPath)
                    && !File.Exists(Path.Combine(shared, "Organizations", "GOV", directZipName)),
                "A pre-zipped database artifact at the organization root must be registered, published directly to its canonical shared document-type folder, and moved to Complete during Session Commit."
            );
            Assert(
                File.Exists(
                    Path.Combine(
                        shared,
                        (Convert.ToString(archiveOnly["archived"]) + ".zip").Replace('/', Path.DirectorySeparatorChar)
                    )
                ),
                "A retained PDF must be zipped before its explicit archive destination is published, even without an active user association."
            );
            Assert(
                !File.Exists(duplicateCommittedIntake),
                "An evidence-equivalent intake copy must be moved out of the organization root after the verified item commits to Complete."
            );
            Assert(
                !File.Exists(directLoosePdf)
                    && !Directory
                        .EnumerateFiles(Path.Combine(workspace, "Organizations", "GOV", "GOV Complete"), "*.pdf")
                        .Any(),
                "The unzipped PDF beside a committed .pdf.zip must be removed from the organization root, not kept in Complete."
            );
            Assert(
                File.Exists(orphanPdf)
                    && !File.Exists(Path.Combine(shared, "Organizations", "GOV", Path.GetFileName(orphanPdf)))
                    && !File.Exists(Path.Combine(incoming, autoPdf)),
                "An unfinished unassociated PDF must stay local, while each successfully compressed associated PDF is removed."
            );
            string publishedEvidence = Path.Combine(workspace, "Organizations", "GOV", "GOV Complete");
            Assert(
                Directory.Exists(publishedEvidence)
                    && Directory.EnumerateFiles(publishedEvidence).Any()
                    && (!Directory.Exists(pendingUpload) || !Directory.EnumerateFileSystemEntries(pendingUpload).Any())
                    && !Directory.Exists(
                        Path.Combine(workspace, "Organizations", "GOV", "GOV Complete", "Retained Evidence")
                    )
                    && !Directory.Exists(Path.Combine(publishedEvidence, "Published Evidence")),
                "A successful Session Commit must drain Pending Upload directly into Complete and remove legacy publication folders."
            );
            Assert(
                Directory
                    .EnumerateFiles(incoming)
                    .Select(Path.GetFileName)
                    .SequenceEqual(new[] { Path.GetFileName(orphanPdf) }),
                "A successful Session Commit must move every published GOV item out of the organization intake root while preserving unrelated loose evidence for review."
            );
            var completedStatus =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.WorkspaceStatus(
                            "layout",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(new Dictionary<string, object> { { "stateHash", result["stateHash"] } })
                            )
                        )
                    );
            Assert(
                Convert.ToInt32(completedStatus["pendingEvidenceCount"]) == 0,
                "A successful Session Commit must persist the post-finalization evidence count after moving every published local copy to Complete."
            );
            string originals = Path.Combine(workspace, "Organizations", "GOV", "GOV Complete", "Original PDFs");
            int originalCount = Directory.Exists(originals) ? Directory.EnumerateFiles(originals).Count() : 0;
            Assert(originalCount == 0, "Successfully compressed source PDFs must not be retained in local Complete.");
            Assert(
                File.ReadAllText(
                    Path.Combine(
                        shared,
                        "System",
                        "backup",
                        "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                    )
                ) == PublicationCsv("GOV", autoPdf + ".zip"),
                "The CSV backup must update only its Filename field after automatic publication compression."
            );
            string unindexedZipName = "Unindexed_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf.zip",
                unindexedZipPath = Path.Combine(incoming, unindexedZipName),
                evidenceRecoveryMarker = Path.Combine(workspace, "System", "workspace-evidence-map.v2");
            File.WriteAllBytes(
                unindexedZipPath,
                EvidenceZip(unindexedZipName.Substring(0, unindexedZipName.Length - 4), PdfBytes())
            );
            File.Delete(evidenceRecoveryMarker);
            var guardedRecovery =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("layout", publication));
            string guardedWarnings = String.Join(
                " | ",
                ((object[])guardedRecovery["completionErrors"]).Select(Convert.ToString)
            );
            Assert(
                File.Exists(unindexedZipPath)
                    && !File.Exists(Path.Combine(shared, "Organizations", "GOV", unindexedZipName))
                    && guardedWarnings.Contains("not associated with a Document in the user records"),
                "One-time legacy recovery must keep an unassociated ZIP local for Sync review instead of publishing it at the shared organization root."
            );
            File.Delete(unindexedZipPath);
            string sharedCurrent = Path.Combine(shared, cachedPath.Replace('/', Path.DirectorySeparatorChar));
            byte[] originalSharedZip = File.ReadAllBytes(sharedCurrent),
                changedSharedZip = EvidenceZip(
                    autoPdf,
                    Encoding.ASCII.GetBytes(
                        "%PDF-1.4\n% changed evidence\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
                    )
                );
            File.WriteAllBytes(sharedCurrent, changedSharedZip);
            Assert(
                storage.ReadRelativeFile("layout", cachedPath).SequenceEqual(changedSharedZip),
                "A published Complete copy must not hide later changes to authoritative shared evidence."
            );
            File.WriteAllBytes(sharedCurrent, originalSharedZip);
            byte[] repackagedDuplicate = TimestampedEvidenceZip(
                directZipName.Substring(0, directZipName.Length - 4),
                PdfBytes(),
                26
            );
            Assert(
                Sha256(repackagedDuplicate) != Sha256(directZipBytes),
                "The duplicate-publication test requires differently packaged ZIP containers."
            );
            File.WriteAllBytes(directZipPath, repackagedDuplicate);
            storage.PublishWorkspace("layout", publication);
            Assert(
                (Directory.Exists(originals) ? Directory.EnumerateFiles(originals).Count() : 0) == originalCount,
                "Retrying an older PDF request must reuse its prepared ZIP without retaining an original PDF."
            );
            Assert(
                !File.Exists(directZipPath),
                "Retrying Session Commit must verify and drain a duplicate organization-root ZIP even when an older Complete receipt already exists and the duplicate ZIP packaging differs."
            );
            foreach (string orgDirectory in Directory.EnumerateDirectories(Path.Combine(workspace, "Organizations")))
            {
                string organization = Path.GetFileName(orgDirectory);
                string[] folders = Directory
                    .EnumerateDirectories(orgDirectory)
                    .Select(Path.GetFileName)
                    .OrderBy(value => value)
                    .ToArray();
                Assert(
                    folders.SequenceEqual(new[] { organization + " Complete" }),
                    "Upload, organization, normalization, compression, identity edit, archival, and publication must leave only Complete at each local organization root."
                );
                Assert(
                    !Directory
                        .EnumerateDirectories(orgDirectory, "*", SearchOption.AllDirectories)
                        .Any(path =>
                            Path.GetFileName(path).EndsWith(" SAAR Archive", StringComparison.OrdinalIgnoreCase)
                            || Path.GetFileName(path).EndsWith(" DoD Cyber Cert", StringComparison.OrdinalIgnoreCase)
                            || Path.GetFileName(path).EndsWith(" SAAR", StringComparison.OrdinalIgnoreCase)
                        ),
                    "No document-type or SAAR Archive folder may be created anywhere in the local organization tree."
                );
                string organizationPending = Path.Combine(orgDirectory, organization + " Complete", "Pending Upload");
                Assert(
                    Directory
                        .EnumerateFiles(orgDirectory)
                        .All(path =>
                            String.Equals(
                                Path.GetFileName(path),
                                Path.GetFileName(orphanPdf),
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        && (
                            !Directory.Exists(organizationPending)
                            || !Directory.EnumerateFileSystemEntries(organizationPending).Any()
                        ),
                    "A successful Session Commit must drain every published organization-root file and Pending Upload item while preserving unrelated loose evidence."
                );
            }
            string retryName = "Shaw_Vivian_(GOV)_GEN_SAAR_27AUG2026.pdf";
            File.WriteAllBytes(Path.Combine(incoming, retryName), PdfBytes());
            var retryOrganized =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.OrganizeEvidence("layout", "Organizations/GOV/" + retryName, "SAAR")
                    );
            user["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", retryName },
                    { "path", retryOrganized["organized"] },
                    { "sha256", Sha256(PdfBytes()) },
                },
            };
            byte[] retryRequest = Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "database", database },
                        { "csv", csv.Replace(autoPdf, retryName) },
                    }
                )
            );
            string retryDestination = Path.Combine(
                shared,
                (Convert.ToString(retryOrganized["organized"]) + ".zip").Replace('/', Path.DirectorySeparatorChar)
            );
            Directory.CreateDirectory(Path.GetDirectoryName(retryDestination));
            File.WriteAllBytes(retryDestination, new byte[] { 9, 8, 7 });
            string retryConflictName =
                    retryName.Substring(0, retryName.Length - 4)
                    + "_CONFLICT_"
                    + Sha256(PdfBytes()).Substring(0, 8).ToUpperInvariant()
                    + ".pdf.zip",
                retryConflictDestination = Path.Combine(Path.GetDirectoryName(retryDestination), retryConflictName);
            var collisionPublication =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("layout", retryRequest));
            Assert(
                Convert.ToInt32(collisionPublication["archivedConflicts"]) == 1
                    && File.ReadAllBytes(retryDestination).SequenceEqual(new byte[] { 9, 8, 7 })
                    && File.Exists(retryConflictDestination)
                    && storage.ReadWorkingManifest("layout").Contains(retryConflictName),
                "Publication after compression must preserve a conflicting shared copy and publish the verified local evidence under a deterministic review filename."
            );
            int originalsAfterPublication = Directory.Exists(originals)
                ? Directory.EnumerateFiles(originals).Count()
                : 0;
            Assert(
                !File.Exists(Path.Combine(incoming, retryName)) && originalsAfterPublication == originalCount,
                "A collision-preserving upload must still drain its verified local PDF into Complete without retaining an extra original."
            );
            string collisionManifestHash = Sha256(
                File.ReadAllBytes(Path.Combine(shared, "System", "information-system-user-tracker.json"))
            );
            storage.PublishWorkspace("layout", retryRequest);
            Assert(
                Sha256(File.ReadAllBytes(Path.Combine(shared, "System", "information-system-user-tracker.json")))
                    == collisionManifestHash
                    && Directory
                        .GetFiles(Path.GetDirectoryName(retryDestination), "*_CONFLICT_*.zip")
                        .Count(path =>
                            String.Equals(Path.GetFileName(path), retryConflictName, StringComparison.OrdinalIgnoreCase)
                        ) == 1,
                "Retry must reuse the protected collision receipt without creating another conflict copy."
            );
            cachedBytes = storage.ReadRelativeFile("layout", cachedPath);
            string mapText = File.ReadAllText(Path.Combine(workspace, "System", "workspace-evidence.json"));
            Assert(
                mapText.Contains("DPAPI-CurrentUser") && !mapText.Contains(autoPdf),
                "The local evidence routing map must be protected by Windows DPAPI."
            );
            string batchFirst = "Batch_One_(GOV)_GEN_SAAR_02SEP2026.pdf",
                batchSecond = "Batch_Two_(GOV)_GEN_SAAR_03SEP2026.pdf";
            File.WriteAllBytes(Path.Combine(incoming, batchFirst), PdfBytes());
            File.WriteAllBytes(Path.Combine(incoming, batchSecond), PdfBytes());
            Func<object[], byte[]> batchBody = items => Encoding.UTF8.GetBytes(Json.Serialize(items));
            Func<string, string, string, Dictionary<string, object>> batchItem = (path, key, value) =>
                new Dictionary<string, object> { { "path", path }, { key, value } };
            object[] organizedBatch = (object[])
                Json.DeserializeObject(
                    storage.OrganizeEvidenceBatch(
                        "layout",
                        batchBody(
                            new object[]
                            {
                                batchItem("Organizations/GOV/" + batchFirst, "folder", "SAAR"),
                                batchItem(
                                    "Organizations/GOV/Missing_File_(GOV)_GEN_SAAR_04SEP2026.pdf",
                                    "folder",
                                    "SAAR"
                                ),
                                batchItem("Organizations/GOV/" + batchSecond, "folder", "SAAR"),
                            }
                        ),
                        () => true
                    )
                );
            var batchFirstResult = (Dictionary<string, object>)organizedBatch[0];
            var batchMissingResult = (Dictionary<string, object>)organizedBatch[1];
            var batchSecondResult = (Dictionary<string, object>)organizedBatch[2];
            string batchFirstOrganized = Convert.ToBoolean(batchFirstResult["ok"])
                ? Convert.ToString(((Dictionary<string, object>)batchFirstResult["result"])["organized"])
                : "";
            Assert(
                organizedBatch.Length == 3
                    && batchFirstOrganized.StartsWith("Organizations/GOV/GOV SAAR/", StringComparison.Ordinal)
                    && !Convert.ToBoolean(batchMissingResult["ok"])
                    && !String.IsNullOrWhiteSpace(Convert.ToString(batchMissingResult["error"]))
                    && Convert.ToBoolean(batchSecondResult["ok"])
                    && Convert.ToString(((Dictionary<string, object>)batchSecondResult["result"])["organized"])
                        == "Organizations/GOV/GOV SAAR/" + batchSecond,
                "A batched organization must move every file in order and report a missing file as that file's own error without stopping the rest."
            );
            object[] renamedBatch = (object[])
                Json.DeserializeObject(
                    storage.NormalizeEvidenceFilenameBatch(
                        "layout",
                        batchBody(
                            new object[]
                            {
                                batchItem(batchFirstOrganized, "filename", "Batch_One_(GOV)_GEN_SAAR_05SEP2026.pdf"),
                            }
                        ),
                        () => true
                    )
                );
            Assert(
                renamedBatch.Length == 1
                    && Convert.ToBoolean(((Dictionary<string, object>)renamedBatch[0])["ok"])
                    && Convert
                        .ToString(
                            ((Dictionary<string, object>)((Dictionary<string, object>)renamedBatch[0])["result"])[
                                "renamed"
                            ]
                        )
                        .EndsWith("/Batch_One_(GOV)_GEN_SAAR_05SEP2026.pdf", StringComparison.Ordinal),
                "A batched rename must return the same per-file result as a single rename."
            );
            string batchLeaseFile = "Batch_Three_(GOV)_GEN_SAAR_06SEP2026.pdf";
            File.WriteAllBytes(Path.Combine(incoming, batchLeaseFile), PdfBytes());
            TimeSpan savedRecheck = PortableStorage.BatchLeaseRecheckInterval;
            object[] leaseLostBatch;
            try
            {
                PortableStorage.BatchLeaseRecheckInterval = TimeSpan.Zero;
                leaseLostBatch = (object[])
                    Json.DeserializeObject(
                        storage.OrganizeEvidenceBatch(
                            "layout",
                            batchBody(
                                new object[] { batchItem("Organizations/GOV/" + batchLeaseFile, "folder", "SAAR") }
                            ),
                            () => false
                        )
                    );
            }
            finally
            {
                PortableStorage.BatchLeaseRecheckInterval = savedRecheck;
            }
            Assert(
                leaseLostBatch.Length == 1
                    && Convert.ToBoolean(((Dictionary<string, object>)leaseLostBatch[0])["leaseLost"])
                    && File.Exists(Path.Combine(incoming, batchLeaseFile)),
                "Once the exclusive lease is lost, a batch must leave the remaining files untouched and say why."
            );
            File.Delete(Path.Combine(incoming, batchLeaseFile));
            string actionBatchFile = "Batch_Four_(GOV)_GEN_SAAR_07SEP2026.pdf";
            File.WriteAllBytes(Path.Combine(incoming, actionBatchFile), PdfBytes());
            object[] actionBatch = (object[])
                Json.DeserializeObject(
                    storage.EvidenceActionBatch(
                        "layout",
                        batchBody(
                            new object[]
                            {
                                new Dictionary<string, object>
                                {
                                    { "action", "compress" },
                                    { "path", "Organizations/GOV/" + actionBatchFile },
                                },
                                new Dictionary<string, object>
                                {
                                    { "action", "delete" },
                                    { "path", "Organizations/GOV/" + actionBatchFile },
                                },
                                new Dictionary<string, object>
                                {
                                    { "action", "rework" },
                                    { "path", "Organizations/GOV/Missing_File_(GOV)_GEN_SAAR_08SEP2026.pdf" },
                                },
                            }
                        ),
                        () => true
                    )
                );
            var actionCompressed = (Dictionary<string, object>)actionBatch[0];
            var actionUnsupported = (Dictionary<string, object>)actionBatch[1];
            var actionMissing = (Dictionary<string, object>)actionBatch[2];
            Assert(
                actionBatch.Length == 3
                    && Convert.ToBoolean(actionCompressed["ok"])
                    && Convert
                        .ToString(((Dictionary<string, object>)actionCompressed["result"])["compressed"])
                        .EndsWith(actionBatchFile + ".zip", StringComparison.Ordinal)
                    && !Convert.ToBoolean(actionUnsupported["ok"])
                    && Convert.ToString(actionUnsupported["error"]).Contains("not supported")
                    && !Convert.ToBoolean(actionMissing["ok"]),
                "An evidence action batch must run allowlisted single-file actions in order, reject any other action, and keep each file's own error."
            );
            bool rejectedOversizedBatch = false;
            try
            {
                storage.OrganizeEvidenceBatch(
                    "layout",
                    batchBody(
                        Enumerable
                            .Range(0, PortableStorage.EvidenceMoveBatchLimit + 1)
                            .Select(index =>
                                (object)batchItem("Organizations/GOV/file" + index + ".pdf", "folder", "SAAR")
                            )
                            .ToArray()
                    ),
                    () => true
                );
            }
            catch (InvalidDataException)
            {
                rejectedOversizedBatch = true;
            }
            Assert(
                rejectedOversizedBatch
                    && LauncherPolicy.RequestBodyLimit("/api/storage/system/organize-batch", "POST") == 256L * 1024
                    && LauncherPolicy.RequestBodyLimit("/api/storage/system/normalize-batch", "POST") == 256L * 1024
                    && LauncherPolicy.StorageActionRequiresLease("organize-batch", "POST")
                    && LauncherPolicy.StorageActionRequiresSerialization("normalize-batch")
                    && !LauncherPolicy.ReadOnlyStorageActionAllowed("organize-batch", "POST"),
                "Evidence batches must be bounded, lease-protected, serialized, and blocked in Read-Only access."
            );
            storage.ReleaseLease("layout", "layout-session");
            string remapA = Path.Combine(parent, "workspace-watcher-remap-a"),
                remapB = Path.Combine(parent, "workspace-watcher-remap-b");
            Directory.CreateDirectory(remapA);
            Directory.CreateDirectory(remapB);
            Assert(
                storage.MapForFullSession("workspace-watcher-remap", remapA, "workspace-watcher-remap-session"),
                "The workspace-watcher remap test must acquire its first isolated mapping."
            );
            string oldRemapWorkspace = storage.LocalWorkspacePath("workspace-watcher-remap");
            storage.ReleaseLease("workspace-watcher-remap", "workspace-watcher-remap-session");
            Assert(
                storage.MapForFullSession("workspace-watcher-remap", remapB, "workspace-watcher-remap-session"),
                "The workspace-watcher remap test must acquire its replacement mapping."
            );
            string currentRemapWorkspace = storage.LocalWorkspacePath("workspace-watcher-remap");
            FieldInfo watcherRootsField = typeof(PortableStorage).GetField(
                "workspaceStatusWatcherRoots",
                BindingFlags.Instance | BindingFlags.NonPublic
            );
            var watcherRoots = (Dictionary<string, string>)watcherRootsField.GetValue(storage);
            Assert(
                !String.Equals(oldRemapWorkspace, currentRemapWorkspace, StringComparison.OrdinalIgnoreCase)
                    && String.Equals(
                        watcherRoots["workspace-watcher-remap"],
                        currentRemapWorkspace,
                        StringComparison.OrdinalIgnoreCase
                    ),
                "Remapping a system must dispose its old local watcher and bind review tracking to the replacement workspace."
            );
            MethodInfo markWorkspaceChanged = typeof(PortableStorage).GetMethod(
                "MarkLocalWorkspaceChanged",
                BindingFlags.Instance | BindingFlags.NonPublic
            );
            markWorkspaceChanged.Invoke(storage, new object[] { "workspace-watcher-remap", oldRemapWorkspace });
            Assert(
                !File.Exists(Path.Combine(oldRemapWorkspace, "System", "workspace-review-required.flag")),
                "A callback from the disposed watcher must not mark the prior workspace after remapping."
            );
            storage.ReleaseLease("workspace-watcher-remap", "workspace-watcher-remap-session");
        }
        using (var reopened = new PortableStorage("DOMAIN\\layout", cache))
        {
            reopened.MapReadOnly("layout", shared);
            Assert(
                reopened.ReadRelativeFile("layout", cachedPath).SequenceEqual(cachedBytes)
                    && reopened.ReadRelativeFile("layout", retainedPath).Length > 0,
                "Staged and published evidence associations must remain readable after a launcher restart."
            );
        }
    }

    public static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == OnlyWaitArgument)
        {
            Console.In.ReadToEnd();
            return 0;
        }
        try
        {
            return RunTests(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            // The startup entry tests write only under this test key (PortableCommitJobSessionTests.cs).
            DeleteStartupEntryTestKey();
        }
    }

    private static int ErrorReportCopies(string text, string marker)
    {
        return text.Split(new[] { marker }, StringSplitOptions.None).Length - 1;
    }

    private static string LocalErrorReportText(string mappingCache, string sharedRoot, string dailyName)
    {
        string sharedPrefix =
            Path.GetFullPath(sharedRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return String.Concat(
            Directory
                .EnumerateFiles(Path.GetDirectoryName(mappingCache), dailyName, SearchOption.AllDirectories)
                .Where(path => !Path.GetFullPath(path).StartsWith(sharedPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(path => File.ReadAllText(path, Encoding.UTF8))
        );
    }

    private static int LocalErrorReportCopies(string mappingCache, string sharedRoot, string dailyName, string marker)
    {
        return ErrorReportCopies(LocalErrorReportText(mappingCache, sharedRoot, dailyName), marker);
    }

    // Stands in for a share that fails an error-report write. When forwardWrites is true the bytes reach the file
    // stream and only the flush fails, so the stream's own Dispose still writes them; otherwise nothing is written.
    private sealed class FailingErrorReportStream : Stream
    {
        private readonly Stream inner;
        private readonly bool forwardWrites;
        private readonly Action onFlush;

        public FailingErrorReportStream(Stream inner, bool forwardWrites, Action onFlush)
        {
            this.inner = inner;
            this.forwardWrites = forwardWrites;
            this.onFlush = onFlush;
        }

        public override bool CanRead
        {
            get { return false; }
        }
        public override bool CanSeek
        {
            get { return false; }
        }
        public override bool CanWrite
        {
            get { return true; }
        }
        public override long Length
        {
            get { throw new NotSupportedException(); }
        }
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (!forwardWrites)
                throw new IOException("Simulated lost write to the shared folder.");
            inner.Write(buffer, offset, count);
        }

        public override void Flush()
        {
            if (onFlush != null)
                onFlush();
            throw new IOException("Simulated flush failure after the entry was written.");
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }
    }

    private static int RunTests(string[] args)
    {
        if (args.Length != 2)
            throw new ArgumentException("A test directory and the launcher source directory are required.");
        MethodInfo networkRetryDelay = typeof(PortableStorage).GetMethod(
            "NetworkRetryDelay",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        Assert(
            networkRetryDelay != null
                && new[] { 0, 1, 2, 3, 4, 9 }
                    .Select(attempt => (int)networkRetryDelay.Invoke(null, new object[] { attempt }))
                    .SequenceEqual(new[] { 500, 1000, 2000, 4000, 8000, 8000 }),
            "Network retries must back off from half a second to at most eight seconds."
        );
        // Those pauses are sized for slow network shares. Every retry below still runs with the same backoff at a tenth
        // of the wait, which still outlasts the 100 ms file locks these tests hold, and each thread remembers the longest
        // pause it asked for.
        PortableStorage.NetworkRetryDelayForTests = delegate(int milliseconds)
        {
            if (milliseconds > longestRetryPause)
                longestRetryPause = milliseconds;
            return milliseconds / 10;
        };
        using (var auditTestKey = new RSACryptoServiceProvider(2048))
        {
            auditTestKey.PersistKeyInCsp = false;
            PortableStorage.AuditSigningKeyOverrideForTests = auditTestKey.ExportCspBlob(true);
        }
        MethodInfo optionalQueryValue = typeof(TrackerContext).GetMethod(
            "OptionalQueryValue",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        Assert(optionalQueryValue != null, "The launcher must expose its optional archive request-value parser.");
        Assert(
            Convert.ToString(
                optionalQueryValue.Invoke(
                    null,
                    new object[] { "/api/storage/system/archive?path=file.pdf&filename=", "filename" }
                )
            ) == "",
            "An explicitly empty optional archive filename should use the source filename."
        );
        Assert(
            optionalQueryValue.Invoke(null, new object[] { "/api/storage/system/archive?path=file.pdf", "filename" })
                == null,
            "A missing optional archive filename must not reject an otherwise valid archive request."
        );
        Assert(
            TrackerContext.ReadOnlyStorageActionAllowed("manifest", "GET")
                && TrackerContext.ReadOnlyStorageActionAllowed("operation-status", "GET")
                && TrackerContext.ReadOnlyStorageActionAllowed("file", "GET")
                && !TrackerContext.ReadOnlyStorageActionAllowed("file-location", "POST")
                && !TrackerContext.ReadOnlyStorageActionAllowed("performance", "GET")
                && !TrackerContext.ReadOnlyStorageActionAllowed("diagnostics", "GET")
                && TrackerContext.ReadOnlyStorageActionAllowed("audit-batch", "POST")
                && TrackerContext.ReadOnlyStorageActionAllowed("last-logon", "GET")
                && TrackerContext.ReadOnlyStorageActionAllowed("error-report", "POST")
                && TrackerContext.ReadOnlyStorageActionAllowed("backups", "GET")
                && TrackerContext.ReadOnlyStorageActionAllowed("restore-drill", "POST")
                && !TrackerContext.ReadOnlyStorageActionAllowed("restore", "POST")
                && !TrackerContext.ReadOnlyStorageActionAllowed("manifest", "POST")
                && !TrackerContext.ReadOnlyStorageActionAllowed("scan", "GET")
                && !TrackerContext.ReadOnlyStorageActionAllowed("evidence", "POST"),
            "Read-Only launcher enforcement should allow status lookup, prior-session review, verified backup inspection, non-destructive restore drills, operation reconciliation, sanitized diagnostics, local performance diagnostics, session/error logging, and auditing while rejecting restoration, File Explorer exposure, and every database, evidence, or Sync mutation."
        );
        Assert(
            !LauncherPolicy.StorageActionUsesOperationReceipt("select")
                && !LauncherPolicy.StorageActionUsesOperationReceipt("select-readonly")
                && LauncherPolicy.StorageActionUsesOperationReceipt("workspace-publish"),
            "First mapping must not depend on or replay a system-scoped operation receipt."
        );
        Assert(
            !LauncherPolicy.StorageActionUsesOperationReceipt("lease-renew")
                && LauncherPolicy.StorageActionUsesOperationReceipt("lease-acquire")
                && LauncherPolicy.StorageActionUsesOperationReceipt("lease-release"),
            "Lease renewal must not use an operation receipt, while lease acquisition and release keep theirs."
        );
        string[] mutationActions =
        {
            "manifest",
            "csv",
            "state-commit",
            "workspace-publish",
            "sync-pipeline",
            "scan",
            "archive",
            "rework",
            "compress",
            "organize",
            "evidence",
            "evidence-pdf",
            "report",
            "restore",
            "restore-active",
        };
        foreach (string action in mutationActions)
            Assert(
                !TrackerContext.ReadOnlyStorageActionAllowed(action, action == "scan" ? "GET" : "POST")
                    && TrackerContext.StorageActionRequiresLease(action, action == "scan" ? "GET" : "POST"),
                "Mutation policy drifted for " + action + "."
            );
        Assert(
            TrackerContext.StorageActionDisplayName("workspace-publish?ignored=1") == "workspace publish",
            "Busy-storage diagnostics should name the active operation without exposing query values."
        );
        string controlName = TrackerContext.StorageActionDisplayName(
            Uri.UnescapeDataString("state%09commit%00x%1F-sync?ignored=%09")
        );
        Assert(
            controlName == "statecommitx sync" && controlName.All(character => character >= ' '),
            "Busy-storage diagnostics should drop control characters from the active operation name."
        );
        LauncherJsonEscaperTests();
        Assert(
            !TrackerContext.ShutdownShouldExit("operator-logoff", TimeSpan.FromSeconds(30), true, false, false, false),
            "An active storage operation must receive its bounded graceful-shutdown window."
        );
        Assert(
            !TrackerContext.ShutdownShouldExit("operator-logoff", TimeSpan.FromHours(8), true, false, false, false),
            "An active background publication must never be terminated by the shutdown clock."
        );
        Assert(
            TrackerContext.ShutdownShouldExit("operator-logoff", TimeSpan.FromSeconds(1), false, true, true, true),
            "A fully finalized operator logoff should exit immediately after the browser confirms readiness."
        );
        Assert(
            TrackerContext.ShutdownShouldExit("operator-exit", TimeSpan.FromSeconds(2), false, true, true, false),
            "Tray Exit should close promptly after pending backups finish without waiting for a browser callback."
        );
        Assert(
            !TrackerContext.ShutdownShouldExit("idle", TimeSpan.FromHours(8), true, false, false, false)
                && TrackerContext.ShutdownShouldExit("idle", TimeSpan.FromMinutes(3), false, true, true, false),
            "Idle shutdown must preserve active work and exit only after finalization completes."
        );
        Assert(
            TrackerContext.RequestBodyLimit("/api/operator-profile", "POST") == 4L * 1024
                && TrackerContext.RequestBodyLimit("/api/storage/system/audit", "POST") == 8L * 1024
                && TrackerContext.RequestBodyLimit("/api/storage/system/audit-batch", "POST") == 5L * 1024 * 1024
                && TrackerContext.RequestBodyLimit("/api/storage/system/workspace-status", "POST") == 4L * 1024
                && TrackerContext.RequestBodyLimit("/api/storage/system/workspace-recovery-reset", "POST") == 4L * 1024
                && TrackerContext.RequestBodyLimit("/api/storage/system/evidence?ignored=1", "POST")
                    == 110L * 1024 * 1024
                && TrackerContext.RequestBodyLimit("/api/storage/system/scan", "POST") == 0
                && TrackerContext.RequestBodyLimit("/api/storage/system/evidence", "GET") == 0,
            "Every launcher endpoint should have an explicit least-privilege request-body limit, independent of its query string."
        );
        Assert(
            PortableStorage.ValidApplicationVersion(PortableStorage.CurrentApplicationVersion)
                && PortableStorage.CompareApplicationVersions("1.3.17", "1.3.16") > 0
                && PortableStorage.CompareApplicationVersions("1.9.10", "1.9.9") > 0
                && PortableStorage.CompareApplicationVersions("1.9.9", "1.9.10") < 0,
            "The launcher must enforce a deterministic semantic client-version policy before allowing an older editor to overwrite a newer database."
        );
        string root = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(root);
        MethodInfo fileIsAbsent = typeof(PortableStorage).GetMethod(
            "FileIsAbsent",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        string absenceFolder = Path.Combine(Path.GetDirectoryName(root), "absence-check"),
            presentFile = Path.Combine(absenceFolder, "present.json");
        Directory.CreateDirectory(absenceFolder);
        File.WriteAllText(presentFile, "{}", Encoding.UTF8);
        Assert(
            fileIsAbsent != null
                && (bool)fileIsAbsent.Invoke(null, new object[] { Path.Combine(absenceFolder, "missing.json") })
                && !(bool)fileIsAbsent.Invoke(null, new object[] { presentFile })
                && !(bool)
                    fileIsAbsent.Invoke(
                        null,
                        new object[] { Path.Combine(absenceFolder, "no-such-folder", "missing.json") }
                    ),
            "A file counts as absent only when its folder can be listed and does not hold it; a folder that cannot be read is not proof."
        );
        if (
            Environment.GetEnvironmentVariable("RAPTOR_MOVE_SWEEP") != null
            && RunShareMoveSweep(Path.GetDirectoryName(root), args[1])
        )
            return 0;
        string cleanInstallCache = Path.Combine(root, "clean-install-cache", "mappings.json"),
            cleanInstallShare = Path.Combine(root, "clean-install-share");
        Directory.CreateDirectory(cleanInstallShare);
        Directory.CreateDirectory(Path.GetDirectoryName(cleanInstallCache));
        using (var cleanInstallStorage = new PortableStorage("DOMAIN\\clean-install", cleanInstallCache))
        {
            string cleanReplayResponse;
            Assert(
                !cleanInstallStorage.TryReplayOperation(
                    "clean-install",
                    "11111111-1111-4111-8111-111111111111",
                    "select",
                    Sha256(Encoding.UTF8.GetBytes("clean-install")),
                    out cleanReplayResponse
                ),
                "A first folder mapping must not require an existing local operation-receipt directory."
            );
            Assert(
                cleanInstallStorage.MapForFullSession("clean-install", cleanInstallShare, "clean-install-session")
                    && cleanInstallStorage.FolderName("clean-install") == "clean-install-share",
                "A clean installation with no local workspace or mapping cache must bootstrap its first Full Access mapping."
            );
            cleanInstallStorage.ReleaseLease("clean-install", "clean-install-session");
            cleanInstallStorage.ForgetMapping("clean-install");
        }
        string reparseRoot = Path.Combine(root, "reparse-path-test"),
            reparseChild = Path.Combine(reparseRoot, "junction"),
            reparseTarget = Path.Combine(reparseChild, "evidence.pdf");
        Directory.CreateDirectory(reparseChild);
        File.WriteAllBytes(reparseTarget, PdfBytes());
        bool reparseRejected = false;
        try
        {
            PortableStorage.ReparseTagOverrideForTests = path =>
                String.Equals(path, reparseChild, StringComparison.OrdinalIgnoreCase) ? (uint?)0xA000000C : null;
            PortableStorage.EnsureReparseSafePath(reparseRoot, reparseTarget);
        }
        catch (UnauthorizedAccessException)
        {
            reparseRejected = true;
        }
        finally
        {
            PortableStorage.ReparseTagOverrideForTests = null;
        }
        Assert(
            reparseRejected,
            "Direct path operations must reject a symbolic-link or junction component even when lexical containment passes."
        );
        try
        {
            PortableStorage.ReparseTagOverrideForTests = path =>
                String.Equals(path, reparseChild, StringComparison.OrdinalIgnoreCase) ? (uint?)0x9000001A : null;
            PortableStorage.EnsureReparseSafePath(reparseRoot, reparseTarget);
        }
        finally
        {
            PortableStorage.ReparseTagOverrideForTests = null;
        }
        RunStorageEnumerationFuzz(Path.GetDirectoryName(root));
        RunLocalDatabaseScanBoundary(Path.GetDirectoryName(root));
        RunLegacyWorkspaceRecovery(Path.GetDirectoryName(root));
        RunLocalWorkflowLayout(Path.GetDirectoryName(root));
        RunChangedRecordedEvidenceCommit(Path.GetDirectoryName(root));
        RunResubmittedCompletedEvidence(Path.GetDirectoryName(root));
        RunArchivedAfterCommitCompression(Path.GetDirectoryName(root));
        RunCommitCompletionReceipt(Path.GetDirectoryName(root));
        RunSaarCleanupAfterCommit(Path.GetDirectoryName(root));
        RunSaarCopiesLocal(Path.GetDirectoryName(root));
        RunCommitCompletionReceiptTwoItems(Path.GetDirectoryName(root));
        RunCommittedEvidenceLocalRead(Path.GetDirectoryName(root));
        RunCommittedEvidenceReceiptChecksLocalBytes(Path.GetDirectoryName(root));
        RunShareMoveLedger(Path.GetDirectoryName(root));
        RunShareMoveCommit(Path.GetDirectoryName(root));
        RunShareMoveRecovery(Path.GetDirectoryName(root));
        RunShareMoveSafety(Path.GetDirectoryName(root));
        RunShareMoveAuditLines(Path.GetDirectoryName(root));
        RunWaitingAudit(Path.GetDirectoryName(root));
        RunLocalUploads(Path.GetDirectoryName(root));
        RunShareMoveParity(Path.GetDirectoryName(root));
        RunShareMoveNames(Path.GetDirectoryName(root));
        RunShareMoveReviewNames(Path.GetDirectoryName(root));
        RunShareMoveArchive(Path.GetDirectoryName(root));
        RunShareMoveRelabel(Path.GetDirectoryName(root));
        RunShareMoveOrganize(Path.GetDirectoryName(root));
        RunShareMoveOrganizeCases(Path.GetDirectoryName(root));
        RunShareMoveListing(Path.GetDirectoryName(root));
        RunSyncRun(Path.GetDirectoryName(root));
        RunRetentionQueue(Path.GetDirectoryName(root));
        RunShareMoveRun(Path.GetDirectoryName(root));
        RunUnarchiveLocal(Path.GetDirectoryName(root));
        RunUnarchiveCases(Path.GetDirectoryName(root));
        RunOlderCommits(Path.GetDirectoryName(root));
        RunReworkLocal(Path.GetDirectoryName(root));
        RunRecordReferences(Path.GetDirectoryName(root));
        RunRecordReferenceCases(Path.GetDirectoryName(root));
        RunRecordLocalFiles(Path.GetDirectoryName(root));
        RunMergedRecordHashes(Path.GetDirectoryName(root));
        RunMergedFileHashes(Path.GetDirectoryName(root));
        RunPathLength(Path.GetDirectoryName(root), args[1]);
        RunLongNames(Path.GetDirectoryName(root));
        RunLocalCopyPlace(Path.GetDirectoryName(root));
        RunShareMoveSweep(Path.GetDirectoryName(root), args[1]);
        RunOutlookIntake(Path.GetDirectoryName(root));
        RunOutlookIntakeGroupSenders(Path.GetDirectoryName(root));
        RunOutlookIntakeSameName(Path.GetDirectoryName(root));
        RunPublicationRecovery(Path.GetDirectoryName(root));
        RunSingleSystemMappingCache(Path.GetDirectoryName(root));
        RunCommitJobRecord(Path.GetDirectoryName(root));
        RunCommitJobBounds(Path.GetDirectoryName(root));
        RunCommitJobDeniedAndHeld(Path.GetDirectoryName(root));
        RunCommitJobRetrySchedule();
        RunCommitJobHandOff(Path.GetDirectoryName(root));
        RunCommitJobHandOver(Path.GetDirectoryName(root));
        RunCommitJobResumeEachPhase(Path.GetDirectoryName(root));
        RunCommitJobLeaseLostMidCopy(Path.GetDirectoryName(root));
        RunCommitJobFenceMovedWhilePaused(Path.GetDirectoryName(root));
        RunCommitJobPausesAndResumes(Path.GetDirectoryName(root));
        RunCommitJobKeepsStoredResult(Path.GetDirectoryName(root));
        RunCommitJobResumeMidCopy(Path.GetDirectoryName(root));
        RunCommitJobResumesAfterManifestError(Path.GetDirectoryName(root));
        RunCommitJobEvidenceFailures(Path.GetDirectoryName(root));
        RunCommitJobTerminalOutcomes(Path.GetDirectoryName(root));
        RunCommitJobGatePolicy();
        RunCommitJobShutdownTables();
        RunCommitJobTrayText();
        RunCommitJobRoutes(Path.GetDirectoryName(root));
        RunCommitJobResumeForeignLease(Path.GetDirectoryName(root));
        RunCommitJobLifecycleAndDowngrade(Path.GetDirectoryName(root));
        RunCommitJobAuditLineFormat();
        RunCommitJobAuditIfAbsent(Path.GetDirectoryName(root));
        RunCommitJobAuditAfterManifestCrash(Path.GetDirectoryName(root));
        RunCommitJobAuditCrashPoints(Path.GetDirectoryName(root));
        RunCommitJobAuditNoChanges(Path.GetDirectoryName(root));
        RunCommitJobAuditDays(Path.GetDirectoryName(root));
        RunPendingPublicationRefusal(Path.GetDirectoryName(root));
        RunPendingPublicationOverrideAndStale(Path.GetDirectoryName(root));
        RunPendingPublicationSelfClear(Path.GetDirectoryName(root));
        RunPendingPublicationHeartbeat(Path.GetDirectoryName(root));
        RunPendingPublicationClearRetry(Path.GetDirectoryName(root));
        RunPendingPublicationUnreadable(Path.GetDirectoryName(root));
        RunPendingPublicationHeartbeatRace(Path.GetDirectoryName(root));
        RunPendingPublicationShareDrop(Path.GetDirectoryName(root));
        RunPendingPublicationEndedClear(Path.GetDirectoryName(root));
        RunBackgroundCommitVersionGate(Path.GetDirectoryName(root));
        RunCommitJobStartupEntry(Path.GetDirectoryName(root));
        RunLauncherSingleInstance();
        RunCommitJobSessionWindow();
        RunCommitJobSignOutPause(Path.GetDirectoryName(root));
        RunCommitJobResumeAfterSleep(Path.GetDirectoryName(root));
        RunCommitJobUncResume(Path.GetDirectoryName(root));
        RunCommitJobOfflineFiles(Path.GetDirectoryName(root));
        RunPendingPublicationClock(Path.GetDirectoryName(root));
        RunPendingPublicationUnreadableWhileHeld(Path.GetDirectoryName(root));
        RunExpireLeasesSkipsBusyLease(Path.GetDirectoryName(root));
        RunPendingPublicationStaleAtFolderChoice(Path.GetDirectoryName(root));
        RunAuditNewestFileCheckpoint(Path.GetDirectoryName(root));
        RunStartupAuditCheckpoint(Path.GetDirectoryName(root));
        RunLeaseTimes(Path.GetDirectoryName(root));
        RunCommitTimes(Path.GetDirectoryName(root));
        RunCommitRecovery(Path.GetDirectoryName(root));
        RunCommitWrites(Path.GetDirectoryName(root));
        RunLeaseFenceRename(Path.GetDirectoryName(root));
        RunSaferReplace(Path.GetDirectoryName(root));
        RunAuditChainContinue(Path.GetDirectoryName(root));
        RunAuditTailRead(Path.GetDirectoryName(root));
        RunAuditAppendRetry(Path.GetDirectoryName(root));
        RunCommitRecordsGate(Path.GetDirectoryName(root));
        RunStartChecks(Path.GetDirectoryName(root));
        RunStartChecksBackground(Path.GetDirectoryName(root));
        RunPublicationCollisions(Path.GetDirectoryName(root));
        RunNewSaarsFolder(Path.GetDirectoryName(root));
        RunNewSaarRoutes(Path.GetDirectoryName(root));
        RunOutlookSaarRequests(Path.GetDirectoryName(root));
        string compatibilityRoot = Path.Combine(root, "write-compatibility"),
            compatibilityCache = Path.Combine(root, "write-compatibility-mappings.json");
        Directory.CreateDirectory(compatibilityRoot);
        using (var compatibilityStorage = new PortableStorage("DOMAIN\\compatibility-operator", compatibilityCache))
        {
            Assert(
                compatibilityStorage.MapForFullSession("compatibility-key", compatibilityRoot, "compatibility-session"),
                "Full Access mapping should acquire its exclusive lease before initializing the selected folder, including on filesystems that require compatible buffered I/O."
            );
            var compatibilityDatabase =
                (Dictionary<string, object>)Json.DeserializeObject(Database("compatibility@example.mil"));
            ((Dictionary<string, object>)((object[])compatibilityDatabase["systems"])[0])["organization"] =
                "SYSTEM-METADATA-ONLY";
            byte[] compatibilityState = Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object> { { "database", compatibilityDatabase }, { "csv", "header\nvalue" } }
                )
            );
            longestRetryPause = 0;
            compatibilityStorage.PublishWorkspace("compatibility-key", compatibilityState);
            Assert(
                longestRetryPause < 8000,
                "The first save into a new system folder must not wait out the network retry budget for a database that does not exist yet."
            );
            string protectedWorkspace = compatibilityStorage.LocalWorkspacePath("compatibility-key"),
                protectedDatabasePath = Path.Combine(
                    protectedWorkspace,
                    "System",
                    "information-system-user-tracker.local.json"
                ),
                protectedDatabaseText = File.ReadAllText(protectedDatabasePath, Encoding.UTF8);
            Assert(
                protectedDatabaseText.Contains("DPAPI-CurrentUser")
                    && !protectedDatabaseText.Contains("compatibility@example.mil"),
                "The local working database must be protected with Windows DPAPI and must not expose user data as plaintext."
            );
            Assert(
                Directory.Exists(Path.Combine(protectedWorkspace, "Organizations", "GOV"))
                    && !Directory.Exists(Path.Combine(protectedWorkspace, "Organizations", "SYSTEM-METADATA-ONLY"))
                    && !Directory.Exists(Path.Combine(compatibilityRoot, "Organizations", "SYSTEM-METADATA-ONLY")),
                "The information-system Organization field must not create a local or shared organization folder; only actual user organizations or operator-created folders do."
            );
            Assert(
                !File.Exists(Path.Combine(protectedWorkspace, "System", "workspace-publication.json")),
                "A successful publication must remove its protected recovery journal."
            );
            var invalidEnvelope =
                (Dictionary<string, object>)Json.DeserializeObject(Encoding.UTF8.GetString(compatibilityState));
            var invalidDatabase = (Dictionary<string, object>)invalidEnvelope["database"];
            var invalidUsers = (object[])invalidDatabase["users"];
            ((Dictionary<string, object>)invalidUsers[0])["roles"] = new object[] { "Administrator" };
            bool invalidSchemaRejected = false;
            try
            {
                compatibilityStorage.SaveSystemState(
                    "compatibility-key",
                    Encoding.UTF8.GetBytes(Json.Serialize(invalidEnvelope))
                );
            }
            catch (InvalidDataException)
            {
                invalidSchemaRejected = true;
            }
            Assert(
                invalidSchemaRejected,
                "The storage boundary must reject an unsupported user role before changing the protected local database."
            );
            var unsafePathEnvelope =
                (Dictionary<string, object>)Json.DeserializeObject(Encoding.UTF8.GetString(compatibilityState));
            var unsafePathUser =
                (Dictionary<string, object>)
                    ((object[])((Dictionary<string, object>)unsafePathEnvelope["database"])["users"])[0];
            unsafePathUser["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", "Shaw_Vivian_(GOV)_GEN_SAAR_24AUG2026.pdf.zip" },
                    { "path", "../outside.pdf.zip" },
                    { "source", "Sync" },
                },
            };
            bool unsafePathRejected = false;
            try
            {
                compatibilityStorage.SaveSystemState(
                    "compatibility-key",
                    Encoding.UTF8.GetBytes(Json.Serialize(unsafePathEnvelope))
                );
            }
            catch (InvalidDataException)
            {
                unsafePathRejected = true;
            }
            Assert(
                unsafePathRejected,
                "The storage boundary must reject artifact traversal paths before changing the protected local database."
            );
            string publishedName = "Published_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf.zip",
                publishedExpectedRelative = "Organizations/GOV/GOV DoD Cyber Cert/" + publishedName;
            byte[] publishedBytes = EvidenceZip(publishedName.Substring(0, publishedName.Length - 4), PdfBytes());
            compatibilityStorage.StoreEvidence(
                "compatibility-key",
                "GOV",
                "DoD Cyber Cert",
                publishedName,
                publishedBytes
            );
            Dictionary<string, object> compatibilityUser =
                (Dictionary<string, object>)((object[])compatibilityDatabase["users"])[0];
            compatibilityUser["artifacts"] = new object[]
            {
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", publishedName },
                    { "path", publishedExpectedRelative },
                    { "sha256", Sha256(publishedBytes) },
                },
            };
            compatibilityState = Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "database", compatibilityDatabase },
                        { "csv", PublicationCsv("GOV", publishedName) },
                    }
                )
            );
            compatibilityStorage.PublishWorkspace("compatibility-key", compatibilityState);
            Dictionary<string, object> publishedScan =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        compatibilityStorage.ScanWithJournal(
                            "compatibility-key",
                            "publication-rules",
                            true,
                            "GOV",
                            true
                        )
                    );
            Dictionary<string, object> publishedItem = ((object[])publishedScan["items"])
                .Cast<Dictionary<string, object>>()
                .Single(item => String.Equals(Convert.ToString(item["name"]), publishedName, StringComparison.Ordinal));
            string publishedRelative = Convert.ToString(publishedItem["path"], CultureInfo.InvariantCulture),
                publicationCatalog = Path.Combine(
                    compatibilityRoot,
                    "System",
                    "Publication Receipts",
                    "published-evidence.json"
                ),
                publicationShardDirectory = Path.Combine(
                    compatibilityRoot,
                    "System",
                    "Publication Receipts",
                    "Organization Shards"
                );
            Assert(
                publishedItem.ContainsKey("externalSharedAddition")
                    && !Convert.ToBoolean(publishedItem["externalSharedAddition"], CultureInfo.InvariantCulture)
                    && File.Exists(publicationCatalog)
                    && File.ReadAllText(publicationCatalog).Contains("organization-sharded-v1")
                    && Directory.EnumerateFiles(publicationShardDirectory, "published-*.json").Count() == 1,
                "Evidence copied and verified by local-workspace publication should retain an organization-sharded receipt and must not be flagged as a direct shared-drive addition."
            );
            string publicationShard = Directory.EnumerateFiles(publicationShardDirectory, "published-*.json").Single();
            File.AppendAllText(publicationShard, "tampered");
            string recoveredName = "Published_User_(GOV)_User_Agreement_24AUG2026.pdf.zip",
                recoveredRelative = "Organizations/GOV/GOV User Agreement/" + recoveredName;
            byte[] recoveredBytes = EvidenceZip(recoveredName.Substring(0, recoveredName.Length - 4), PdfBytes());
            compatibilityStorage.StoreEvidence(
                "compatibility-key",
                "GOV",
                "User Agreement",
                recoveredName,
                recoveredBytes
            );
            compatibilityUser["artifacts"] = ((object[])compatibilityUser["artifacts"])
                .Concat(
                    new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "kind", "User Agreement" },
                            { "filename", recoveredName },
                            { "path", recoveredRelative },
                            { "sha256", Sha256(recoveredBytes) },
                        },
                    }
                )
                .ToArray();
            compatibilityState = Encoding.UTF8.GetBytes(
                Json.Serialize(
                    new Dictionary<string, object>
                    {
                        { "database", compatibilityDatabase },
                        { "csv", PublicationCsv("GOV", recoveredName) },
                    }
                )
            );
            Dictionary<string, object> repairedPublication =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        compatibilityStorage.PublishWorkspace("compatibility-key", compatibilityState)
                    );
            string repairWarnings = String.Join(
                " | ",
                ((object[])repairedPublication["completionErrors"]).Select(Convert.ToString)
            );
            Dictionary<string, object> repairedCatalog =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(File.ReadAllText(publicationCatalog, Encoding.UTF8)),
                repairedReference = (Dictionary<string, object>)((object[])repairedCatalog["shards"])[0];
            string repairedShard = Path.Combine(
                publicationShardDirectory,
                Convert.ToString(repairedReference["file"], CultureInfo.InvariantCulture)
            );
            Assert(
                repairWarnings.Contains("was damaged or out of date for GOV. It was made again from ")
                    && String.Equals(
                        Sha256(File.ReadAllBytes(repairedShard)),
                        Convert.ToString(repairedReference["sha256"], CultureInfo.InvariantCulture),
                        StringComparison.OrdinalIgnoreCase
                    )
                    && File.ReadAllText(repairedShard, Encoding.UTF8).Contains(publishedName)
                    && File.ReadAllText(repairedShard, Encoding.UTF8).Contains(recoveredName),
                "A corrupt organization publication-receipt shard must be rebuilt from verified database references and the current staged publication without blocking Session Commit."
            );
            string openedLocation = compatibilityStorage.EvidenceLocation("compatibility-key", publishedRelative),
                openedWorkspace = compatibilityStorage.LocalWorkspacePath("compatibility-key");
            Assert(
                File.Exists(openedLocation)
                    && (
                        openedLocation.StartsWith(
                            compatibilityRoot + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase
                        )
                        || openedLocation.StartsWith(
                            openedWorkspace + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase
                        )
                    ),
                "Opening an evidence location should resolve the verified current file beneath the mapped or protected local root without reading it into the browser."
            );
            bool unsafeLocationRejected = false;
            try
            {
                compatibilityStorage.EvidenceLocation("compatibility-key", "../outside.pdf");
            }
            catch (Exception error)
            {
                unsafeLocationRejected = error is UnauthorizedAccessException || error is InvalidDataException;
            }
            Assert(
                unsafeLocationRejected,
                "Opening an evidence location must reject traversal outside the mapped system folder."
            );
            compatibilityStorage.FinalizeMappedBackups();
            string compatibilityManifest = Path.Combine(
                    compatibilityRoot,
                    "System",
                    "information-system-user-tracker.json"
                ),
                compatibilityCsv = Path.Combine(
                    compatibilityRoot,
                    "System",
                    "backup",
                    "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                ),
                compatibilityLocalManifest = Path.Combine(
                    protectedWorkspace,
                    "System",
                    "information-system-user-tracker.local.json"
                );
            DateTime manifestWrite = File.GetLastWriteTimeUtc(compatibilityManifest),
                csvWrite = File.GetLastWriteTimeUtc(compatibilityCsv);
            string localManifestHash = Sha256(File.ReadAllBytes(compatibilityLocalManifest)),
                unchangedCommit = compatibilityStorage.SaveSystemState("compatibility-key", compatibilityState);
            Assert(
                unchangedCommit.Contains("\"unchanged\":true")
                    && unchangedCommit.Contains("\"sharedCommitPending\":false")
                    && File.GetLastWriteTimeUtc(compatibilityManifest) == manifestWrite
                    && File.GetLastWriteTimeUtc(compatibilityCsv) == csvWrite
                    && Sha256(File.ReadAllBytes(compatibilityLocalManifest)) == localManifestHash,
                "An unchanged database commit should not rewrite the protected local database, shared manifest, snapshot, or daily CSV backup."
            );
            compatibilityStorage.AppendAudit("compatibility-key", "COMPATIBILITY WRITE TEST");
            compatibilityStorage.ReleaseLease("compatibility-key", "compatibility-session");
        }
        Assert(
            File.Exists(Path.Combine(compatibilityRoot, "System", "information-system-user-tracker.json"))
                && File.Exists(Path.Combine(compatibilityRoot, "System", "information-system-user-tracker.json.sha256"))
                && !File.Exists(Path.Combine(compatibilityRoot, "information-system-user-tracker.json"))
                && File.Exists(
                    Path.Combine(
                        compatibilityRoot,
                        "System",
                        "backup",
                        "user-tracker-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".csv"
                    )
                )
                && Directory
                    .EnumerateFiles(Path.Combine(compatibilityRoot, "System", "Audit Logs"), "audit-*.jsonl")
                    .Any(),
            "Compatible buffered I/O should preserve the manifest, live checksum, backup, and audit writes beneath the System support folder."
        );
        string readOnlyRoot = Path.Combine(root, "read-only-mapping"),
            readOnlySystem = Path.Combine(readOnlyRoot, "System"),
            readOnlyCache = Path.Combine(root, "read-only-mappings.json");
        Directory.CreateDirectory(readOnlySystem);
        File.WriteAllText(
            Path.Combine(readOnlySystem, "information-system-user-tracker.json"),
            Database("reader@example.mil"),
            Encoding.UTF8
        );
        using (var readOnlyStorage = new PortableStorage("DOMAIN\\reader", readOnlyCache))
        {
            readOnlyStorage.MapReadOnly("read-only-key", readOnlyRoot);
            Assert(
                readOnlyStorage.ReadManifest("read-only-key").Contains("reader@example.mil"),
                "Read-Only mapping should expose the existing validated manifest."
            );
        }
        Assert(
            !Directory.Exists(Path.Combine(readOnlyRoot, "Organizations"))
                && !Directory.Exists(Path.Combine(readOnlyRoot, "Template"))
                && !Directory.Exists(Path.Combine(readOnlyRoot, "System", "backup"))
                && !File.Exists(Path.Combine(readOnlySystem, "information-system-user-tracker.json.sha256")),
            "Read-Only mapping must not initialize, migrate, repair, checksum, or reorganize the selected shared folder."
        );
        string legacyCache = Path.Combine(root, "legacy-folder-mappings.json");
        File.WriteAllText(
            legacyCache,
            "{\"version\":1,\"lastSystemId\":\"legacy\",\"mappings\":[{\"systemId\":\"legacy\",\"path\":\""
                + compatibilityRoot.Replace("\\", "\\\\")
                + "\"}]}",
            Encoding.UTF8
        );
        using (var legacyStorage = new PortableStorage("DOMAIN\\operator", legacyCache))
            Assert(
                !legacyStorage.CachedMappings().Contains("legacy"),
                "Version-1 development mapping caches should be ignored so a clean update cannot restore stale test systems."
            );
        string localCacheRoot = Path.Combine(Path.GetDirectoryName(root), Path.GetFileName(root) + "-local-cache"),
            mappingCache = Path.Combine(localCacheRoot, "local-folder-mappings.json"),
            performanceCacheRoot = Path.Combine(localCacheRoot, "performance-cache");
        string legacyAuditDirectory = Path.Combine(root, "Audit Logs");
        Directory.CreateDirectory(legacyAuditDirectory);
        File.WriteAllText(
            Path.Combine(legacyAuditDirectory, "audit-2020-01-01.txt"),
            "legacy audit record",
            Encoding.UTF8
        );
        string legacyErrorDirectory = Path.Combine(root, "Error Reports");
        Directory.CreateDirectory(legacyErrorDirectory);
        File.WriteAllText(Path.Combine(legacyErrorDirectory, "legacy-error.txt"), "legacy error record", Encoding.UTF8);
        File.WriteAllText(
            Path.Combine(root, "information-system-user-tracker.json"),
            Database("legacy-layout@example.mil"),
            Encoding.UTF8
        );
        File.WriteAllText(
            Path.Combine(root, "tracker-document-renamer-queue.json"),
            "{\"version\":1,\"items\":[]}",
            Encoding.UTF8
        );
        File.WriteAllText(Path.Combine(root, "tracker-active-session.json"), "{\"active\":true}", Encoding.UTF8);
        var storage = new PortableStorage("DOMAIN\\operator", mappingCache);
        storage.Map("mapping-key", root);
        // The records file above was written by hand, so this launcher run has made no start-up check of it, and the
        // backup writers below would skip their work until one passed (PortableStartChecks.cs). This test drives the
        // storage below the launcher's complete check, so it states that the checks have passed.
        InvokePrivate(storage, "MarkStartChecksForNewRecords", "mapping-key");
        string syncCheckpoint = Json.Serialize(
            new Dictionary<string, object>
            {
                { "version", 1 },
                { "systemId", "mapping-key" },
                { "runId", "11111111-1111-4111-8111-111111111111" },
                { "mode", "Daily Sync" },
                { "scope", "Entire System" },
                { "stage", "Discovery" },
                { "startedAtUtc", "2026-10-21T12:00:00.000Z" },
                { "updatedAtUtc", "2026-10-21T12:01:00.000Z" },
                { "processed", 10 },
                { "total", 20 },
                { "message", "Discovery in progress." },
                { "recoverable", true },
            }
        );
        Assert(
            storage.SaveSyncJob("mapping-key", Encoding.UTF8.GetBytes(syncCheckpoint)).Contains("\"saved\":true")
                && storage.ReadSyncJob("mapping-key").Contains("\"stage\":\"Discovery\""),
            "The DPAPI-protected Sync checkpoint should round-trip through strict validation."
        );
        storage.ClearSyncJob("mapping-key");
        Assert(
            storage.ReadSyncJob("mapping-key").Contains("\"checkpoint\":null"),
            "Clearing a completed Sync checkpoint should be idempotent."
        );
        RunLastResultsStore(storage, root);
        RunSaarFormSetting(storage, root);
        RunSaarCopies(storage, root);
        RunSaarTemplates(storage, root);
        RunSaarTemplateCache(storage, root);
        Assert(
            !File.Exists(Path.Combine(root, "information-system-user-tracker.json"))
                && File.Exists(Path.Combine(root, "System", "information-system-user-tracker.json"))
                && !File.Exists(Path.Combine(root, "tracker-document-renamer-queue.json"))
                && File.Exists(Path.Combine(root, "System", "tracker-document-renamer-queue.json"))
                && !File.Exists(Path.Combine(root, "tracker-active-session.json"))
                && File.Exists(Path.Combine(root, "System", "tracker-active-session.json")),
            "Mapping should migrate legacy operational JSON files into System without losing them."
        );
        Assert(
            Directory.Exists(Path.Combine(root, "Organizations")),
            "Mapping should create the top-level Organizations folder."
        );
        string templateDirectory = Path.Combine(root, "Template"),
            agreementTemplate = Path.Combine(templateDirectory, "Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf"),
            placeholderQualificationMemo = Path.Combine(
                templateDirectory,
                "Last_First_(Org)_8140_Qualification_Memo_DDMMMYYYY.pdf"
            ),
            olderQualificationMemo = Path.Combine(
                templateDirectory,
                "Last_First_(Org)_8140_Qualification_Memo_01JAN2026.pdf"
            ),
            currentQualificationMemo = Path.Combine(
                templateDirectory,
                "Last_First_(ORG)_8140_Qualification_Memo_26AUG2026.pdf"
            );
        Assert(Directory.Exists(templateDirectory), "Mapping should create the top-level Template folder.");
        File.WriteAllBytes(Path.Combine(templateDirectory, "Ignore_Me.pdf"), PdfBytes());
        bool missingAgreementTemplate = false;
        try
        {
            storage.ResolveUserAgreementTemplate("mapping-key");
        }
        catch (FileNotFoundException)
        {
            missingAgreementTemplate = true;
        }
        Assert(
            missingAgreementTemplate,
            "Unrelated Template-folder files must not be selected as the User Agreement attachment."
        );
        File.WriteAllBytes(agreementTemplate, PdfBytes());
        Assert(
            String.Equals(
                storage.ResolveUserAgreementTemplate("mapping-key"),
                agreementTemplate,
                StringComparison.OrdinalIgnoreCase
            ),
            "Only the exact User Agreement template filename should resolve for Outlook attachment."
        );
        File.WriteAllBytes(Path.Combine(templateDirectory, "8140_Qualification_Memo 06OCT2026.pdf"), PdfBytes());
        bool missingQualificationMemo = false;
        try
        {
            storage.Resolve8140QualificationMemoTemplate("mapping-key");
        }
        catch (FileNotFoundException)
        {
            missingQualificationMemo = true;
        }
        Assert(
            missingQualificationMemo,
            "Unrelated and superseded Template-folder filenames must not be selected as the 8140 Qualification Memo attachment."
        );
        File.WriteAllBytes(placeholderQualificationMemo, PdfBytes());
        Assert(
            String.Equals(
                storage.Resolve8140QualificationMemoTemplate("mapping-key"),
                placeholderQualificationMemo,
                StringComparison.OrdinalIgnoreCase
            ),
            "The displayed literal 8140 template placeholder filename should remain a usable fallback."
        );
        File.WriteAllBytes(olderQualificationMemo, PdfBytes());
        File.WriteAllBytes(currentQualificationMemo, PdfBytes());
        Assert(
            String.Equals(
                storage.Resolve8140QualificationMemoTemplate("mapping-key"),
                currentQualificationMemo,
                StringComparison.OrdinalIgnoreCase
            ),
            "The newest dated 8140 Qualification Memo template should resolve across accepted date separators and take precedence over the literal placeholder."
        );
        string stagedQualificationMemo = storage.StageOutlookTemplateAttachment(
            "mapping-key",
            "8140-qualification-memo"
        );
        Assert(
            File.Exists(stagedQualificationMemo)
                && !stagedQualificationMemo.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && String.Equals(
                    Path.GetFileName(stagedQualificationMemo),
                    Path.GetFileName(currentQualificationMemo),
                    StringComparison.OrdinalIgnoreCase
                )
                && File.ReadAllBytes(stagedQualificationMemo)
                    .SequenceEqual(File.ReadAllBytes(currentQualificationMemo)),
            "Outlook template attachments should be copied to a verified local temporary path while preserving the visible filename."
        );
        string stagedQualificationDirectory = Path.GetDirectoryName(stagedQualificationMemo);
        File.Delete(stagedQualificationMemo);
        Directory.Delete(stagedQualificationDirectory, false);
        string invalidQualificationMemo = Path.Combine(
            templateDirectory,
            "Last_First_(Org)_8140_Qualification_Memo-27AUG2026.pdf"
        );
        File.WriteAllText(invalidQualificationMemo, "not a pdf", Encoding.UTF8);
        bool rejectedInvalidQualificationMemo = false;
        try
        {
            storage.Resolve8140QualificationMemoTemplate("mapping-key");
        }
        catch (InvalidDataException error)
        {
            rejectedInvalidQualificationMemo = error.Message.IndexOf("PDF", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        Assert(
            rejectedInvalidQualificationMemo,
            "A newer but unreadable 8140 template must fail with actionable PDF validation detail instead of silently attaching an older memo."
        );
        File.Delete(invalidQualificationMemo);
        Assert(
            storage.CreateOrganization("mapping-key", "GOV").Contains("\"organization\":\"GOV\"")
                && storage.ListOrganizations("mapping-key").Contains("GOV"),
            "The launcher should create and list organization folders beneath Organizations."
        );
        string localOrganizationDirectory = Path.Combine(
            storage.LocalWorkspacePath("mapping-key"),
            "Organizations",
            "GOV"
        );
        Assert(
            Directory.Exists(Path.Combine(localOrganizationDirectory, "GOV Complete"))
                && !Directory.Exists(Path.Combine(localOrganizationDirectory, "GOV Rework")),
            "Creating an organization should create its local organization-prefixed Complete folder and no Rework folder."
        );
        Assert(
            !Directory.Exists(Path.Combine(root, "Organizations", "GOV", "GOV Complete")),
            "The Complete folder must exist only in the protected local workspace and must never be created on the shared drive."
        );
        string recoveryName = "Shaw_Vivian_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf.zip",
            recoveryArchive = Path.Combine(root, "Organizations", "GOV", "GOV Archive", "2026-09-10"),
            recoverySource = Path.Combine(recoveryArchive, recoveryName);
        Directory.CreateDirectory(recoveryArchive);
        File.WriteAllBytes(recoverySource, EvidenceZip(recoveryName.Substring(0, recoveryName.Length - 4), PdfBytes()));
        string recoveryRequest = Json.Serialize(
            new Dictionary<string, object>
            {
                {
                    "items",
                    new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "userId", "user-1" },
                            { "organization", "GOV" },
                            { "kind", "DoD Cyber Cert" },
                            { "filename", recoveryName },
                            { "path", "Organizations/GOV/GOV DoD Cyber Cert/" + recoveryName },
                        },
                    }
                },
            }
        );
        var recoveryResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.RestoreActiveEvidence("mapping-key", Encoding.UTF8.GetBytes(recoveryRequest))
                );
        object[] recoveredEvidence = (object[])recoveryResponse["restored"];
        Assert(
            recoveredEvidence.Length == 1
                && !File.Exists(recoverySource)
                && File.Exists(Path.Combine(root, "Organizations", "GOV", "GOV DoD Cyber Cert", recoveryName)),
            "Evidence still associated with an active user should be restored from Archive to its organization-prefixed canonical document-type folder."
        );
        bool rejectedReservedOrganization = false;
        try
        {
            storage.CreateOrganization("mapping-key", "SAAR");
        }
        catch (InvalidDataException)
        {
            rejectedReservedOrganization = true;
        }
        Assert(
            rejectedReservedOrganization && !Directory.Exists(Path.Combine(root, "Organizations", "SAAR")),
            "Document-type folders must not be accepted as organizations."
        );
        bool rejectedDeviceOrganization = false;
        try
        {
            storage.CreateOrganization("mapping-key", "CON");
        }
        catch (InvalidDataException)
        {
            rejectedDeviceOrganization = true;
        }
        Assert(rejectedDeviceOrganization, "Reserved Windows device names must not be accepted as organizations.");
        Assert(
            !Directory.Exists(legacyAuditDirectory)
                && File.Exists(Path.Combine(root, "System", "Audit Logs", "audit-2020-01-01.txt")),
            "Mapping should migrate legacy support folders beneath the top-level System folder without losing their contents."
        );
        Assert(
            !Directory.Exists(legacyErrorDirectory)
                && File.Exists(Path.Combine(root, "System", "Error Reports", "legacy-error.txt")),
            "Mapping should migrate legacy error reports beneath the top-level System folder without losing them."
        );
        Assert(
            !Directory.EnumerateFiles(root, ".isut-map-probe-*", SearchOption.TopDirectoryOnly).Any(),
            "A successful mapping compatibility probe should remove its temporary file."
        );
        var competingStorage = new PortableStorage("DOMAIN\\second-operator", mappingCache);
        competingStorage.Map("mapping-key", root);

        storage.SaveManifest("mapping-key", DatabaseWithLegacyChangeArrays("first@example.mil"));
        string repairedLegacyHistory = storage.ReadManifest("mapping-key");
        Assert(
            repairedLegacyHistory.Contains("\"files\":[]")
                && repairedLegacyHistory.Contains("\"rolesBefore\":[]")
                && repairedLegacyHistory.Contains("\"rolesAfter\":[]"),
            "Storage verification must repair historical change entries that predate the non-identity array fields instead of blocking Sync."
        );
        storage.SaveManifest("mapping-key", DatabaseWithTimeZone("first@example.mil", "America/Denver"));
        string zonedManifest = storage.ReadManifest("mapping-key"),
            zonedCatalog = File.ReadAllText(
                Path.Combine(root, "System", "information-system-user-tracker.json"),
                Encoding.UTF8
            );
        Assert(
            zonedManifest.Contains("\"timeZone\":\"America/Denver\"")
                && zonedManifest.Contains("\"version\":14")
                && zonedCatalog.Contains("\"version\":7"),
            "A system time zone must survive the sharded catalog round trip as manifest v9 in catalog v7."
        );
        // Manifest v14: the shared catalog is always stored as catalog v7, so the manifest version cannot keep 1.9.7 away
        // from an In Progress user. The guard is the minimum application version: a records file with an In Progress
        // user must require MinimumApplicationVersionForAccountStatus, which 1.9.7 refuses. A build older than that floor
        // therefore cannot save an In Progress user at all; a build at or past it saves one only with that minimum.
        string accountStatusFloor = PortableStorage.MinimumApplicationVersionForAccountStatus,
            verifiedBeforeAccountStatus = storage.ReadManifest("mapping-key");
        bool buildSupportsAccountStatus =
            PortableStorage.CompareApplicationVersions(PortableStorage.CurrentApplicationVersion, accountStatusFloor)
            >= 0;
        Assert(
            PortableStorage.CompareApplicationVersions(accountStatusFloor, "1.9.7") > 0,
            "The In Progress minimum application version must be newer than 1.9.7, the last release that predates manifest v14."
        );
        var refusedAccountStatusDatabases = new List<string>
        {
            DatabaseWithAccountStatus("jane.doe@example.test", "inProgress", true, 14, accountStatusFloor),
            DatabaseWithAccountStatus("jane.doe@example.test", "active", false, 14, accountStatusFloor),
            DatabaseWithAccountStatus("jane.doe@example.test", "inProgress", false, 15, accountStatusFloor),
            // An In Progress user whose records file a 1.9.7 workstation would still open.
            DatabaseWithAccountStatus("jane.doe@example.test", "inProgress", false, 14, "1.9.7"),
        };
        if (buildSupportsAccountStatus)
        {
            storage.SaveManifest(
                "mapping-key",
                DatabaseWithAccountStatus("jane.doe@example.test", "inProgress", false, 14, accountStatusFloor)
            );
            verifiedBeforeAccountStatus = storage.ReadManifest("mapping-key");
            var savedCatalog =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        File.ReadAllText(
                            Path.Combine(root, "System", "information-system-user-tracker.json"),
                            Encoding.UTF8
                        )
                    );
            Assert(
                verifiedBeforeAccountStatus.Contains("\"accountStatus\":\"inProgress\"")
                    && verifiedBeforeAccountStatus.Contains("\"version\":14")
                    && PortableStorage.CompareApplicationVersions(
                        (string)savedCatalog["minimumApplicationVersion"],
                        "1.9.7"
                    ) > 0,
                "Manifest v14 must keep an In Progress user's accountStatus in a catalog that a 1.9.7 workstation refuses."
            );
        }
        else
            refusedAccountStatusDatabases.Add(
                DatabaseWithAccountStatus("jane.doe@example.test", "inProgress", false, 14, accountStatusFloor)
            );
        foreach (string bad in refusedAccountStatusDatabases)
        {
            bool refusedAccountStatus = false;
            try
            {
                storage.SaveManifest("mapping-key", bad);
            }
            catch (InvalidDataException)
            {
                refusedAccountStatus = true;
            }
            Assert(
                refusedAccountStatus && storage.ReadManifest("mapping-key") == verifiedBeforeAccountStatus,
                "A disabled In Progress user, an unknown accountStatus, manifest v15, an In Progress user an older release would open, or (before the version bump) any In Progress user must be refused without replacing the verified database."
            );
        }
        storage.SaveManifest("mapping-key", DatabaseWithTimeZone("first@example.mil", "America/Denver"));
        // A shared catalog in a newer format than this release reads is refused for both reading and saving, and nothing on the share changes.
        string catalogPath = Path.Combine(root, "System", "information-system-user-tracker.json"),
            catalogChecksumPath = catalogPath + ".sha256";
        byte[] v7Catalog = File.ReadAllBytes(catalogPath),
            v7Checksum = File.ReadAllBytes(catalogChecksumPath);
        byte[] newerCatalog = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(v7Catalog).Replace("\"version\":7", "\"version\":8")
        );
        File.WriteAllBytes(catalogPath, newerCatalog);
        using (var sha = System.Security.Cryptography.SHA256.Create())
            File.WriteAllText(
                catalogChecksumPath,
                BitConverter.ToString(sha.ComputeHash(newerCatalog)).Replace("-", "").ToLowerInvariant()
                    + "  information-system-user-tracker.json",
                Encoding.ASCII
            );
        string newerRefusal = null;
        try
        {
            storage.ReadManifest("mapping-key");
        }
        catch (InvalidDataException error)
        {
            newerRefusal = error.Message;
        }
        bool newerWriteRefused = false;
        try
        {
            storage.SaveManifest("mapping-key", DatabaseWithTimeZone("first@example.mil", "America/Denver"));
        }
        catch (InvalidDataException)
        {
            newerWriteRefused = true;
        }
        Assert(
            newerRefusal == "The records catalog uses an unsupported version."
                && newerWriteRefused
                && File.ReadAllBytes(catalogPath).SequenceEqual(newerCatalog),
            "A shared database in a newer format must be refused, never opened and overwritten."
        );
        Assert(
            !storage.CachedMappings(false).Contains("\"storageId\":\"mapping-key\""),
            "Startup does not offer a folder it cannot read."
        );
        File.WriteAllBytes(catalogPath, v7Catalog);
        File.WriteAllBytes(catalogChecksumPath, v7Checksum);
        Assert(
            storage.ReadManifest("mapping-key").Contains("\"timeZone\":\"America/Denver\""),
            "Restoring the current catalog must make the system readable again."
        );
        bool rejectedTimeZone = false;
        try
        {
            storage.SaveManifest("mapping-key", DatabaseWithTimeZone("first@example.mil", "Denver time; DROP"));
        }
        catch (InvalidDataException)
        {
            rejectedTimeZone = true;
        }
        Assert(
            rejectedTimeZone && storage.ReadManifest("mapping-key").Contains("\"timeZone\":\"America/Denver\""),
            "A malformed system time zone must be rejected without replacing the verified database."
        );
        var contact = new Dictionary<string, object>
        {
            { "id", "c1" },
            { "organization", "GOV" },
            { "position", "ISSM" },
            { "name", "Jordan Lee" },
            {
                "methods",
                new object[]
                {
                    new Dictionary<string, object> { { "type", "Email" }, { "value", "jordan.lee@example.mil" } },
                    new Dictionary<string, object> { { "type", "Phone" }, { "value", "(555) 555-0100 x12" } },
                }
            },
        };
        storage.SaveManifest("mapping-key", DatabaseWithContacts("first@example.mil", new object[] { contact }));
        Assert(
            storage.ReadManifest("mapping-key").Contains("\"name\":\"Jordan Lee\"")
                && storage.ReadManifest("mapping-key").Contains("\"position\":\"ISSM\""),
            "Organization contacts must survive the sharded catalog round trip as manifest v8."
        );
        Func<string, object, Dictionary<string, object>> changedContact = (key, value) =>
        {
            var copy = new Dictionary<string, object>(contact);
            copy[key] = value;
            return copy;
        };
        foreach (
            object bad in new object[]
            {
                new object[] { changedContact("methods", new object[0]) },
                new object[]
                {
                    changedContact(
                        "methods",
                        new object[]
                        {
                            new Dictionary<string, object> { { "type", "Fax" }, { "value", "555" } },
                        }
                    ),
                },
                new object[]
                {
                    changedContact(
                        "methods",
                        new object[]
                        {
                            new Dictionary<string, object> { { "type", "Email" }, { "value", "not an email" } },
                        }
                    ),
                },
                new object[] { contact, contact },
                new object[] { changedContact("name", "") },
            }
        )
        {
            bool rejectedContact = false;
            try
            {
                storage.SaveManifest("mapping-key", DatabaseWithContacts("first@example.mil", (object[])bad));
            }
            catch (InvalidDataException)
            {
                rejectedContact = true;
            }
            Assert(
                rejectedContact && storage.ReadManifest("mapping-key").Contains("\"name\":\"Jordan Lee\""),
                "An invalid organization contact must be rejected without replacing the verified database."
            );
        }
        // Manifest v9: file moves queued by record changes for the next Session Commit (synthetic data only).
        var queuedMove = new Dictionary<string, object>
        {
            { "id", "m1" },
            { "work", "archive-file" },
            { "userId", "u9" },
            { "userLabel", "Prior, Owner" },
            { "requestedAt", "2026-11-25T12:00:00.000Z" },
            { "requestedBy", "Operator" },
            {
                "file",
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", "Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip" },
                    { "path", "Organizations/GOV/GOV SAAR/Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip" },
                }
            },
        };
        storage.SaveManifest("mapping-key", DatabaseWithPendingMoves("first@example.mil", new object[] { queuedMove }));
        Assert(
            storage.ReadManifest("mapping-key").Contains("\"work\":\"archive-file\"")
                && storage.ReadManifest("mapping-key").Contains("\"userLabel\":\"Prior, Owner\""),
            "Pending evidence moves must survive the sharded catalog round trip as manifest v9."
        );
        Func<string, object, Dictionary<string, object>> changedMove = (key, value) =>
        {
            var copy = new Dictionary<string, object>(queuedMove);
            if (value == null)
                copy.Remove(key);
            else
                copy[key] = value;
            return copy;
        };
        foreach (
            object bad in new object[]
            {
                new object[] { changedMove("work", "shred") },
                new object[] { changedMove("file", null) },
                new object[]
                {
                    changedMove(
                        "file",
                        new Dictionary<string, object>
                        {
                            { "kind", "SAAR" },
                            { "filename", "x.pdf.zip" },
                            { "path", "../outside.pdf.zip" },
                        }
                    ),
                },
                new object[] { changedMove("requestedAt", "not a date") },
                new object[] { queuedMove, queuedMove },
            }
        )
        {
            bool rejectedMove = false;
            try
            {
                storage.SaveManifest("mapping-key", DatabaseWithPendingMoves("first@example.mil", (object[])bad));
            }
            catch (InvalidDataException)
            {
                rejectedMove = true;
            }
            Assert(
                rejectedMove && storage.ReadManifest("mapping-key").Contains("\"userLabel\":\"Prior, Owner\""),
                "An invalid pending evidence move must be rejected without replacing the verified database."
            );
        }
        storage.SaveManifest("mapping-key", Database("first@example.mil"));
        string protectedLocalMappings = storage.CachedMappings(false, true);
        Assert(
            protectedLocalMappings.Contains("\"source\":\"local-cache\"")
                && protectedLocalMappings.Contains("first@example.mil")
                && Directory
                    .EnumerateFiles(performanceCacheRoot, "verified-manifest.cache", SearchOption.AllDirectories)
                    .Any(),
            "A verified manifest save should refresh the Windows-user-protected local read cache without requiring shared-folder initialization."
        );
        string manifestPathForLockTest = Path.Combine(root, "System", "information-system-user-tracker.json");
        string manifestChecksumPath = manifestPathForLockTest + ".sha256",
            manifestHash = Sha256(File.ReadAllBytes(manifestPathForLockTest));
        string manifestCatalog = File.ReadAllText(manifestPathForLockTest, Encoding.UTF8),
            databaseShardDirectory = Path.Combine(root, "System", "Database Shards");
        Assert(
            manifestCatalog.Contains("\"storageFormat\":\"organization-sharded-v1\"")
                && manifestCatalog.Contains("\"userShards\"")
                && !manifestCatalog.Contains("first@example.mil")
                && Directory
                    .EnumerateFiles(databaseShardDirectory, "org-*.json", SearchOption.AllDirectories)
                    .Any(path => File.ReadAllText(path, Encoding.UTF8).Contains("first@example.mil")),
            "The authoritative database should use a compact catalog and organization-scoped record shards while preserving the logical read contract."
        );
        storage.SaveManifest("mapping-key", MultiOrganizationDatabase());
        Dictionary<string, object> orderedDatabase =
            (Dictionary<string, object>)Json.DeserializeObject(storage.ReadManifest("mapping-key"));
        object[] orderedUsers = (object[])orderedDatabase["users"];
        Assert(
            String.Join(
                ",",
                orderedUsers
                    .Cast<Dictionary<string, object>>()
                    .Select(user => Convert.ToString(user["email"], CultureInfo.InvariantCulture))
            )
                == "ordered0@example.mil,ordered1@example.mil,ordered2@example.mil,ordered3@example.mil,ordered4@example.mil"
                && Directory.EnumerateFiles(databaseShardDirectory, "org-*.json", SearchOption.AllDirectories).Count()
                    >= 3,
            "Organization sharding must preserve the original logical user order across interleaved organizations."
        );
        Dictionary<string, object> firstMultiCatalog =
            (Dictionary<string, object>)
                Json.DeserializeObject(File.ReadAllText(manifestPathForLockTest, Encoding.UTF8));
        var firstShardPaths = ((object[])firstMultiCatalog["userShards"])
            .Cast<Dictionary<string, object>>()
            .ToDictionary(
                reference => Convert.ToString(reference["organization"], CultureInfo.InvariantCulture),
                reference => Convert.ToString(reference["file"], CultureInfo.InvariantCulture),
                StringComparer.OrdinalIgnoreCase
            );
        storage.SaveManifest("mapping-key", MultiOrganizationDatabase("ordered1-updated@example.mil"));
        Dictionary<string, object> secondMultiCatalog =
            (Dictionary<string, object>)
                Json.DeserializeObject(File.ReadAllText(manifestPathForLockTest, Encoding.UTF8));
        var secondShardPaths = ((object[])secondMultiCatalog["userShards"])
            .Cast<Dictionary<string, object>>()
            .ToDictionary(
                reference => Convert.ToString(reference["organization"], CultureInfo.InvariantCulture),
                reference => Convert.ToString(reference["file"], CultureInfo.InvariantCulture),
                StringComparer.OrdinalIgnoreCase
            );
        Assert(
            firstShardPaths["GOV"] == secondShardPaths["GOV"]
                && firstShardPaths["NGC"] == secondShardPaths["NGC"]
                && firstShardPaths["LM"] != secondShardPaths["LM"]
                && Directory.EnumerateFiles(databaseShardDirectory, "org-*.json", SearchOption.TopDirectoryOnly).Count()
                    >= 3
                && Directory.EnumerateFiles(databaseShardDirectory, "org-*.json", SearchOption.TopDirectoryOnly).Count()
                    <= 6,
            "A record change in one organization should transfer only that content-addressed organization shard, reuse the others, and retain only the bounded previous-catalog shards for recovery."
        );
        string catalogRecovery = storage.ReadCatalogRecoveryStatus("mapping-key");
        Assert(
            catalogRecovery.Contains("\"available\":true")
                && catalogRecovery.Contains("\"previous\"")
                && Directory
                    .EnumerateFiles(
                        Path.Combine(root, "System", "Database Catalogs"),
                        "catalog-*.json",
                        SearchOption.TopDirectoryOnly
                    )
                    .Count(path =>
                        !String.Equals(Path.GetFileName(path), "catalog-heads.json", StringComparison.OrdinalIgnoreCase)
                    ) == 2,
            "A committed database update must retain verified current and previous catalog heads without unbounded catalog copies."
        );
        storage.SaveManifest("mapping-key", Database("first@example.mil"));
        manifestHash = Sha256(File.ReadAllBytes(manifestPathForLockTest));
        Assert(
            File.Exists(manifestChecksumPath)
                && File.ReadAllText(manifestChecksumPath, Encoding.ASCII).Trim()
                    == manifestHash + "  information-system-user-tracker.json",
            "Every live database save should create a matching SHA-256 sidecar."
        );
        bool manifestChecksumInterruptionObserved = false;
        try
        {
            PortableStorage.FailAfterStageForTests = "manifest-write-before-checksum";
            storage.SaveManifest("mapping-key", Database("interrupted@example.mil"));
        }
        catch (IOException)
        {
            manifestChecksumInterruptionObserved = true;
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
        }
        Assert(
            manifestChecksumInterruptionObserved,
            "The manifest integrity recovery test must interrupt after the database write and before its checksum write."
        );
        string[] interruptedJournals = Directory
            .EnumerateFiles(Path.Combine(root, "System", "Storage Transactions"), "transaction-*.json")
            .ToArray();
        Assert(
            interruptedJournals.Length == 1
                && String.Equals(
                    Convert.ToString(
                        (
                            (Dictionary<string, object>)
                                Json.DeserializeObject(File.ReadAllText(interruptedJournals[0], Encoding.UTF8))
                        )["sourceHash"],
                        CultureInfo.InvariantCulture
                    ),
                    manifestHash,
                    StringComparison.OrdinalIgnoreCase
                ),
            "A save over an existing database must record that database's SHA-256 in its transaction so an interrupted write can be reconciled."
        );
        storage.Map("mapping-key", root);
        manifestHash = Sha256(File.ReadAllBytes(manifestPathForLockTest));
        Assert(
            File.ReadAllText(manifestChecksumPath, Encoding.ASCII).Trim()
                == manifestHash + "  information-system-user-tracker.json"
                && !Directory
                    .EnumerateFiles(Path.Combine(root, "System", "Storage Transactions"), "transaction-*.json")
                    .Any(),
            "Mapping should recover an interrupted database save by rebuilding the checksum for the verified transaction destination."
        );
        var manifestBlocker = new FileStream(
            manifestPathForLockTest,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None
        );
        var releaseManifestBlocker = new Thread(
            new ThreadStart(
                delegate
                {
                    Thread.Sleep(100);
                    manifestBlocker.Dispose();
                }
            )
        );
        releaseManifestBlocker.Start();
        storage.SaveManifest("mapping-key", Database("first@example.mil"));
        releaseManifestBlocker.Join();
        Assert(
            storage.ReadManifest("mapping-key").Contains("first@example.mil")
                && !Directory.EnumerateFiles(root, ".isut-*", SearchOption.TopDirectoryOnly).Any(),
            "A brief SMB-style replacement lock should be retried without changing or stranding the sharded manifest."
        );
        string cachedFile = File.ReadAllText(mappingCache, Encoding.UTF8);
        Assert(
            cachedFile.Contains("\"version\":2")
                && cachedFile.Contains("mapping-key")
                && cachedFile.Contains(root.Replace("\\", "\\\\"))
                && !cachedFile.Contains("first@example.mil"),
            "The local cache should contain only current-version mapping metadata, not operational user records."
        );
        var restoredStorage = new PortableStorage("DOMAIN\\operator", mappingCache);
        string restoredMappings = restoredStorage.CachedMappings();
        Assert(
            restoredMappings.Contains("\"storageId\":\"mapping-key\"")
                && restoredMappings.Contains("\"systemId\":\"system-1\"")
                && restoredMappings.Contains("first@example.mil"),
            "A new launcher should reload the current manifest through its cached folder mapping."
        );
        restoredStorage.Dispose();
        storage.SaveCsv("mapping-key", Encoding.UTF8.GetBytes("header\nvalue"));
        storage.FinalizeMappedBackups();
        string firstList = storage.ListBackups("mapping-key", "system-1");
        object[] firstItems = (object[])Json.DeserializeObject(firstList);
        Assert(firstItems.Length == 1, "The first database save should create one snapshot.");
        string firstFilename = Convert.ToString(((Dictionary<string, object>)firstItems[0])["filename"]);
        Assert(
            firstFilename.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)
                && Convert.ToBoolean(((Dictionary<string, object>)firstItems[0])["valid"]),
            "The first compressed snapshot should verify."
        );
        string drill = storage.RestoreDrill("mapping-key", "system-1", firstFilename);
        Assert(
            drill.Contains("\"healthy\":true")
                && drill.Contains("\"nonDestructive\":true")
                && drill.Contains("\"userCount\":1")
                && storage.ReadManifest("mapping-key").Contains("first@example.mil"),
            "The restore drill should verify and reconstruct a snapshot without changing the live manifest."
        );
        RunRenamerQueueLocal(storage, root);

        storage.SaveManifest("mapping-key", Database("second@example.mil"));
        storage.FinalizeMappedBackups();
        object[] secondItems = (object[])Json.DeserializeObject(storage.ListBackups("mapping-key", "system-1"));
        Assert(secondItems.Length == 2, "A distinct database state should create a second snapshot.");
        string restored = storage.Restore("mapping-key", "system-1", firstFilename);
        Assert(
            restored.Contains("first@example.mil")
                && !restored.Contains("second@example.mil")
                && File.ReadAllText(manifestChecksumPath, Encoding.ASCII).Trim()
                    == Sha256(File.ReadAllBytes(manifestPathForLockTest)) + "  information-system-user-tracker.json",
            "Restore should replace the manifest with the selected snapshot and its matching live checksum."
        );

        byte[] storedEvidenceBytes = EvidenceZip("Shaw_Vivian_SAAR_24AUG2026.pdf", PdfBytes());
        string evidence = storage.StoreEvidence(
            "mapping-key",
            "GOV",
            "SAAR",
            "Shaw_Vivian_SAAR_24AUG2026.pdf.zip",
            storedEvidenceBytes
        );
        Assert(evidence.EndsWith(".zip", StringComparison.OrdinalIgnoreCase), "Evidence should retain a ZIP filename.");
        string evidenceReceipt = storage.VerifyStoredEvidence(
            "mapping-key",
            "GOV",
            "SAAR",
            evidence,
            Sha256(storedEvidenceBytes)
        );
        Assert(
            evidenceReceipt.Contains("\"stored\":true")
                && evidenceReceipt.Contains("Organizations/GOV/GOV SAAR/")
                && evidenceReceipt.Contains(Sha256(storedEvidenceBytes)),
            "A completed manual evidence write should expose an exact organization-prefixed path and SHA-256 receipt for late-response reconciliation."
        );
        Assert(
            storage
                .VerifyStoredEvidence("mapping-key", "GOV", "SAAR", evidence, new string('0', 64))
                .Contains("\"stored\":false"),
            "A receipt must not accept different content at the same evidence path."
        );
        string evidenceRelativePath = Path.Combine("Organizations", "GOV", "GOV SAAR", evidence)
            .Replace(Path.DirectorySeparatorChar, '/');
        var evidenceExists =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.EvidenceExists("mapping-key", evidenceRelativePath));
        Assert(
            Convert.ToBoolean(evidenceExists["exists"], CultureInfo.InvariantCulture)
                && Convert.ToInt64(evidenceExists["size"], CultureInfo.InvariantCulture)
                    == storedEvidenceBytes.LongLength,
            "Metadata-only evidence verification should resolve staged aliases without reading the file payload."
        );
        var evidenceMissing =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.EvidenceExists("mapping-key", "Organizations/GOV/GOV Archive/2000-01-01/missing.pdf.zip")
                );
        Assert(
            !Convert.ToBoolean(evidenceMissing["exists"], CultureInfo.InvariantCulture),
            "Metadata-only evidence verification should report a previously moved or absent Archive file without throwing."
        );
        string localEvidenceRoot = storage.LocalWorkspacePath("mapping-key");
        string identityEditSourceName = "Oldname_Alex_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf.zip",
            identityEditTargetName = "Newname_Alex_(EDITORG)_DoD_Cyber_Cert_24AUG2026.pdf.zip";
        byte[] identityEditBytes = EvidenceZip("Oldname_Alex_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf", PdfBytes());
        storage.StoreEvidence("mapping-key", "GOV", "DoD Cyber Cert", identityEditSourceName, identityEditBytes);
        string identityEditSourceRelative = Path.Combine(
                "Organizations",
                "GOV",
                "GOV DoD Cyber Cert",
                identityEditSourceName
            ),
            identityEditTargetRelative = Path.Combine(
                "Organizations",
                "EDITORG",
                "EDITORG DoD Cyber Cert",
                identityEditTargetName
            );
        string identityEditSourcePhysical = Path.Combine(
                localEvidenceRoot,
                "Organizations",
                "GOV",
                identityEditSourceName
            ),
            identityEditTargetPhysical = Path.Combine(
                localEvidenceRoot,
                "Organizations",
                "EDITORG",
                identityEditTargetName
            );
        var identityEditResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.RelabelUserEvidence(
                        "mapping-key",
                        identityEditSourceRelative,
                        "EDITORG",
                        "DoD Cyber Cert",
                        identityEditTargetName
                    )
                );
        Assert(
            !File.Exists(identityEditSourcePhysical)
                && File.Exists(identityEditTargetPhysical)
                && identityEditBytes.SequenceEqual(File.ReadAllBytes(identityEditTargetPhysical))
                && Convert.ToString(identityEditResponse["path"]).Replace('\\', '/')
                    == identityEditTargetRelative.Replace('\\', '/'),
            "Editing a user identity should transactionally preserve and move active evidence into the new organization and canonical filename."
        );
        Assert(
            !Directory
                .EnumerateFiles(Path.Combine(localEvidenceRoot, "System", "Storage Transactions"), "transaction-*.json")
                .Any(),
            "A completed local-workspace relabel must close its short-path recovery journal."
        );
        string staleSourceName = "Stale_Avery_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf.zip",
            staleMovedName = "Manually_Moved_Cyber_Record.pdf.zip",
            staleTargetName = "Current_Avery_(EDITORG)_DoD_Cyber_Cert_24AUG2026.pdf.zip";
        byte[] staleBytes = EvidenceZip("Stale_Avery_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf", PdfBytes());
        storage.StoreEvidence("mapping-key", "GOV", "DoD Cyber Cert", staleSourceName, staleBytes);
        string staleRelative = Path.Combine("Organizations", "GOV", "GOV DoD Cyber Cert", staleSourceName),
            stalePhysical = Path.Combine(localEvidenceRoot, "Organizations", "GOV", staleSourceName),
            movedPhysical = Path.Combine(localEvidenceRoot, "Organizations", "GOV", staleMovedName),
            staleTargetPhysical = Path.Combine(localEvidenceRoot, "Organizations", "EDITORG", staleTargetName);
        File.Move(stalePhysical, movedPhysical);
        var staleRelabel =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.RelabelUserEvidence(
                        "mapping-key",
                        staleRelative,
                        "EDITORG",
                        "DoD Cyber Cert",
                        staleTargetName,
                        Sha256(staleBytes)
                    )
                );
        Assert(
            !File.Exists(movedPhysical)
                && File.Exists(staleTargetPhysical)
                && staleBytes.SequenceEqual(File.ReadAllBytes(staleTargetPhysical))
                && Convert.ToString(staleRelabel["filename"]) == staleTargetName,
            "A user-information edit should recover a moved stale evidence reference by its verified SHA-256 value before relabeling it."
        );
        string identityEditCollisionName = "Collision_User_(EDITORG)_DoD_Cyber_Cert_24AUG2026.pdf.zip",
            identityEditCollisionRelative = Path.Combine(
                "Organizations",
                "EDITORG",
                "EDITORG DoD Cyber Cert",
                identityEditCollisionName
            );
        storage.StoreEvidence(
            "mapping-key",
            "EDITORG",
            "DoD Cyber Cert",
            identityEditCollisionName,
            EvidenceZip("Collision_User_(EDITORG)_DoD_Cyber_Cert_24AUG2026.pdf", PdfBytes())
        );
        var identityEditCollision =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.RelabelUserEvidence(
                        "mapping-key",
                        identityEditTargetRelative,
                        "EDITORG",
                        "DoD Cyber Cert",
                        identityEditCollisionName
                    )
                );
        Assert(
            Convert.ToBoolean(identityEditCollision["collision"])
                && File.Exists(LocalEvidenceFile(storage, "mapping-key", identityEditTargetRelative))
                && File.Exists(LocalEvidenceFile(storage, "mapping-key", identityEditCollisionRelative)),
            "A user-information edit collision must preserve both files and stop before overwriting evidence."
        );
        string archivedEditName = "Oldarchive_Alex_(GOV)_DoD_Cyber_Cert_24AUG2025.pdf.zip",
            archivedEditTargetName = "Newarchive_Alex_(EDITORG)_DoD_Cyber_Cert_24AUG2025.pdf.zip",
            archivedEditRelative = Path.Combine("Organizations", "GOV", "GOV Archive", "2026-01-15", archivedEditName),
            archivedEditPhysical = Path.Combine(root, archivedEditRelative),
            archivedEditTargetRelative = Path.Combine(
                "Organizations",
                "EDITORG",
                "EDITORG Archive",
                "2026-01-15",
                archivedEditTargetName
            ),
            archivedEditTargetPhysical = Path.Combine(root, archivedEditTargetRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(archivedEditPhysical));
        File.WriteAllBytes(
            archivedEditPhysical,
            EvidenceZip(archivedEditName.Substring(0, archivedEditName.Length - 4), PdfBytes())
        );
        // In a Full Rescan run too, the relabel is queued for Commit (PortableShareMovesRelabelTests.cs).
        var archivedEdit =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.RelabelUserEvidence(
                        "mapping-key",
                        archivedEditRelative,
                        "EDITORG",
                        "DoD Cyber Cert",
                        archivedEditTargetName,
                        null,
                        true
                    )
                );
        Assert(
            File.Exists(archivedEditPhysical)
                && !File.Exists(archivedEditTargetPhysical)
                && Convert.ToBoolean(archivedEdit["queued"])
                && Convert.ToString(archivedEdit["path"]).Replace('\\', '/')
                    == archivedEditTargetRelative.Replace('\\', '/'),
            "Editing user information should queue the relabel of Archive evidence while preserving its Archive bucket and user association."
        );
        TakeBackMove(storage, archivedEditTargetRelative, archivedEditRelative, "relabel");
        string reworkEditName = "Oldrework_Alex_(GOV)_User_Agreement_24AUG2026.pdf.zip",
            reworkEditTargetName = "Newrework_Alex_(EDITORG)_User_Agreement_24AUG2026.pdf.zip",
            reworkEditRelative = Path.Combine("Organizations", "GOV", "GOV Rework", reworkEditName),
            reworkEditPhysical = Path.Combine(root, reworkEditRelative),
            reworkEditTargetRelative = Path.Combine("Organizations", "EDITORG", "EDITORG Rework", reworkEditTargetName),
            reworkEditTargetPhysical = Path.Combine(root, reworkEditTargetRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(reworkEditPhysical));
        File.WriteAllBytes(
            reworkEditPhysical,
            EvidenceZip(reworkEditName.Substring(0, reworkEditName.Length - 4), PdfBytes())
        );
        var reworkEdit =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.RelabelUserEvidence(
                        "mapping-key",
                        reworkEditRelative,
                        "EDITORG",
                        "User Agreement",
                        reworkEditTargetName,
                        null,
                        true
                    )
                );
        var missingRelabel =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.RelabelUserEvidence(
                        "mapping-key",
                        Path.Combine(
                            "Organizations",
                            "GOV",
                            "GOV DoD Cyber Cert",
                            "Gone_Person_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf.zip"
                        ),
                        "EDITORG",
                        "DoD Cyber Cert",
                        "Gone_Person_(EDITORG)_DoD_Cyber_Cert_24AUG2026.pdf.zip",
                        new string('a', 64)
                    )
                );
        Assert(
            missingRelabel.ContainsKey("missing")
                && Convert.ToBoolean(missingRelabel["missing"])
                && !File.Exists(
                    Path.Combine(
                        localEvidenceRoot,
                        "Organizations",
                        "EDITORG",
                        "Gone_Person_(EDITORG)_DoD_Cyber_Cert_24AUG2026.pdf.zip"
                    )
                ),
            "Evidence missing from its recorded path must be reported as a result for Reconciliation, not as a launcher error on every save."
        );
        Assert(
            File.Exists(reworkEditPhysical)
                && !File.Exists(reworkEditTargetPhysical)
                && Convert.ToBoolean(reworkEdit["queued"])
                && Convert.ToString(reworkEdit["path"]).Replace('\\', '/')
                    == reworkEditTargetRelative.Replace('\\', '/'),
            "Editing user information should queue the relabel of Rework evidence while preserving its Rework status and user association."
        );
        TakeBackMove(storage, reworkEditTargetRelative, reworkEditRelative, "relabel");
        string localGovIncoming = Path.Combine(localEvidenceRoot, "Organizations", "GOV");
        File.WriteAllText(
            Path.Combine(localGovIncoming, "operator-notes.txt"),
            "This non-evidence file must not require metadata validation.",
            Encoding.UTF8
        );
        string encryptedEvidenceName = "Encrypted_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf",
            encryptedEvidencePath = Path.Combine(localGovIncoming, encryptedEvidenceName);
        File.WriteAllBytes(encryptedEvidencePath, EncryptedPdfBytes());
        var dailyScanEnvelope =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.ScanWithJournal("mapping-key", "rules-1", false, null, false));
        string scan = Json.Serialize((object[])dailyScanEnvelope["items"]);
        Assert(
            scan.Contains("Shaw_Vivian_SAAR_24AUG2026.pdf.zip")
                && scan.Contains(encryptedEvidenceName)
                && scan.Contains("\"accepted\":true")
                && scan.Contains("\"unchanged\":false"),
            "Daily Sync should validate new local organization-root or Rework evidence without rescanning manually stored canonical evidence. Result: "
                + scan
        );
        Dictionary<string, object> encryptedEvidenceItem = ((object[])Json.DeserializeObject(scan))
            .Cast<Dictionary<string, object>>()
            .First(item => Convert.ToString(item["name"]) == encryptedEvidenceName);
        Assert(
            Convert.ToBoolean(encryptedEvidenceItem["accepted"])
                && Convert.ToBoolean(encryptedEvidenceItem["encryptedPdf"]),
            "The launcher should structurally validate and explicitly identify an encrypted PDF in one pass."
        );
        string excludedArchiveDirectory = Path.Combine(root, "Organizations", "GOV", "GOV Archive");
        Directory.CreateDirectory(excludedArchiveDirectory);
        File.WriteAllBytes(
            Path.Combine(excludedArchiveDirectory, "Archived_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf.zip"),
            EvidenceZip("Archived_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf", PdfBytes())
        );
        var locationPayload =
            (Dictionary<string, object>)Json.DeserializeObject(storage.ListEvidenceLocations("mapping-key"));
        object[] locationItems = (object[])locationPayload["items"];
        var archivedLocationPayload =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.ListArchivedEvidenceLocations("mapping-key", "GOV"));
        object[] archivedLocationItems = (object[])archivedLocationPayload["items"];
        Assert(
            archivedLocationItems.Length == 0,
            "Routine Archive locations must not enumerate shared archives to reconstruct disabled-user associations."
        );
        Assert(
            locationItems
                .Cast<Dictionary<string, object>>()
                .Any(item =>
                    Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip"
                    && Convert.ToInt64(item["size"]) > 0
                    && Convert.ToInt64(item["lastModifiedUnixMs"]) > 0
                ),
            "Metadata-only location refresh should return evidence paths, sizes, and modified times without content validation."
        );
        Assert(
            !locationItems
                .Cast<Dictionary<string, object>>()
                .Any(item => Convert.ToString(item["name"]) == "operator-notes.txt"),
            "Metadata-only location refresh should omit non-evidence files."
        );
        Assert(
            Convert.ToInt32(locationPayload["skippedZips"]) >= 1,
            "Metadata-only location refresh should report skipped ZIP files and excluded archive trees for Document Renamer transparency."
        );
        storage.CreateOrganization("mapping-key", "NGC");
        string ngcTargetName = "Target_User_(NGC)_DoD_Cyber_Cert_24AUG2026.pdf",
            sharedNgcDirectory = Path.Combine(root, "Organizations", "NGC"),
            ngcTargetPath = Path.Combine(sharedNgcDirectory, ngcTargetName);
        Directory.CreateDirectory(sharedNgcDirectory);
        File.WriteAllBytes(ngcTargetPath, PdfBytes());
        string fullScanSaarName = "Fullscan_User_(GOV)_GEN_SAAR_24AUG2026.pdf",
            fullScanSaarPath = Path.Combine(root, "Organizations", "GOV", fullScanSaarName);
        File.WriteAllBytes(fullScanSaarPath, PdfBytes());
        var fullScopeScan =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.ScanWithJournal("mapping-key", "scope-parity-rules", true, null));
        object[] fullScopeItems = (object[])fullScopeScan["items"];
        var targetedScopeScan =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.ScanWithJournal("mapping-key", "scope-parity-rules", true, "GOV"));
        object[] targetedScopeItems = (object[])targetedScopeScan["items"];
        Assert(
            fullScopeItems
                .Cast<Dictionary<string, object>>()
                .Any(item => Convert.ToString(item["name"]) == fullScanSaarName && Convert.ToBoolean(item["accepted"]))
                && targetedScopeItems
                    .Cast<Dictionary<string, object>>()
                    .Any(item =>
                        Convert.ToString(item["name"]) == fullScanSaarName && Convert.ToBoolean(item["accepted"])
                    ),
            "Full-system and targeted organization scans must both discover a valid loose SAAR placed at the top level of Organizations/GOV on their first pass."
        );
        Assert(
            !PortableStorage.ReparseTagMayEscapeMappedTree(0x9000001A)
                && PortableStorage.ReparseTagMayEscapeMappedTree(0xA000000C)
                && PortableStorage.ReparseTagMayEscapeMappedTree(0xA0000003),
            "Cloud placeholder reparse tags must remain scannable while symbolic-link and mount-point name surrogates remain blocked."
        );
        var govScopedScan =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.ScanWithJournal("mapping-key", "targeted-rules", false, "GOV", false));
        object[] govScopedItems = (object[])govScopedScan["items"];
        Assert(
            govScopedItems
                .Cast<Dictionary<string, object>>()
                .Any(item => Convert.ToString(item["name"]) == encryptedEvidenceName)
                && !govScopedItems
                    .Cast<Dictionary<string, object>>()
                    .Any(item => Convert.ToString(item["name"]) == ngcTargetName),
            "An organization-targeted Daily Sync should enumerate only the selected local organization root and Rework folder."
        );
        var ngcScopedLocations =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.ListEvidenceLocations("mapping-key", "NGC", true));
        object[] ngcLocationItems = (object[])ngcScopedLocations["items"];
        Assert(
            ngcLocationItems.Length == 1
                && Convert.ToString(((Dictionary<string, object>)ngcLocationItems[0])["name"]) == ngcTargetName,
            "An organization-targeted location refresh should not enumerate a sibling organization."
        );
        bool rejectedUnsafeScope = false;
        try
        {
            storage.ScanWithJournal("mapping-key", "targeted-rules", false, "NGC/DoD Cyber Cert");
        }
        catch (InvalidDataException)
        {
            rejectedUnsafeScope = true;
        }
        Assert(
            rejectedUnsafeScope,
            "Targeted Sync must reject document-type subfolders and arbitrary paths as organization scope values."
        );
        Dictionary<string, object> ignoredNonEvidence = ((object[])Json.DeserializeObject(scan))
            .Cast<Dictionary<string, object>>()
            .First(item => Convert.ToString(item["name"]) == "operator-notes.txt");
        Assert(
            Convert.ToInt64(ignoredNonEvidence["size"]) == 0 && !Convert.ToBoolean(ignoredNonEvidence["accepted"]),
            "Sync should classify irrelevant extensions without requesting provider metadata for them."
        );
        try
        {
            PortableStorage.ForceNativeEnumerationForTests = true;
            var nativeScanEnvelope =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.ScanWithJournal("mapping-key", "rules-native", false, null, false));
            object[] nativeScanItems = (object[])nativeScanEnvelope["items"];
            Assert(
                nativeScanItems
                    .Cast<Dictionary<string, object>>()
                    .Any(item =>
                        Convert.ToString(item["name"]) == encryptedEvidenceName && Convert.ToBoolean(item["accepted"])
                    ),
                "The native Windows fallback should enumerate and validate local organization-root or Rework evidence files."
            );
            Assert(
                nativeScanItems
                    .Cast<Dictionary<string, object>>()
                    .Any(item =>
                        Convert.ToString(item["name"]) == "operator-notes.txt" && !Convert.ToBoolean(item["accepted"])
                    ),
                "The native Windows fallback should enumerate non-evidence files for review without accepting them."
            );
        }
        finally
        {
            PortableStorage.ForceNativeEnumerationForTests = false;
        }
        string sharedSyncIndexDirectory = Path.Combine(root, "System", "Sync Index"),
            localSyncIndexDirectory = Path.Combine(localEvidenceRoot, "System", "Sync Index");
        Assert(
            Directory.Exists(localSyncIndexDirectory)
                && Directory
                    .EnumerateFiles(localSyncIndexDirectory, "index-*.json", SearchOption.TopDirectoryOnly)
                    .Any()
                && Directory
                    .EnumerateFiles(localSyncIndexDirectory, "index-*.json.sha256", SearchOption.TopDirectoryOnly)
                    .Any()
                && !File.Exists(Path.Combine(root, "tracker-sync-index.json")),
            "A successful scan should store checksum-protected organization-sharded Sync indexes beneath the local System folder."
        );
        RunFullRescanScratchLocal(storage, root, performanceCacheRoot);
        Assert(
            Directory.EnumerateFiles(performanceCacheRoot, "index-*.json", SearchOption.AllDirectories).Any(),
            "A successful scan should mirror verified Sync-index shards into the per-Windows-user local performance cache."
        );
        string evidencePath = LocalEvidenceFile(
                storage,
                "mapping-key",
                Path.Combine("Organizations", "GOV", "GOV SAAR", evidence)
            ),
            sharedEvidencePath = Path.Combine(root, "Organizations", "GOV", "GOV SAAR", evidence);
        Directory.CreateDirectory(Path.GetDirectoryName(sharedEvidencePath));
        File.WriteAllBytes(sharedEvidencePath, storedEvidenceBytes);
        File.WriteAllBytes(evidencePath, storedEvidenceBytes);
        storage.Scan("mapping-key", "rules-1", false);
        object[] cachedScanItems = (object[])Json.DeserializeObject(storage.Scan("mapping-key", "rules-1", false));
        Dictionary<string, object> cachedEvidenceItem = cachedScanItems
            .Cast<Dictionary<string, object>>()
            .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip");
        Assert(
            Convert.ToBoolean(cachedEvidenceItem["unchanged"]),
            "A later scan should skip unchanged evidence content validation."
        );
        Func<Dictionary<string, string>> syncIndexState = () =>
            new[] { sharedSyncIndexDirectory, Path.Combine(localEvidenceRoot, "System", "Sync Index") }
                .Where(Directory.Exists)
                .SelectMany(directory =>
                    Directory.EnumerateFiles(directory, "index-*.json*", SearchOption.TopDirectoryOnly)
                )
                .Concat(Directory.EnumerateFiles(performanceCacheRoot, "index-*.json", SearchOption.AllDirectories))
                .ToDictionary(
                    path => path,
                    path =>
                        File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture)
                        + ":"
                        + Sha256(File.ReadAllBytes(path))
                );
        Dictionary<string, string> indexBefore = syncIndexState();
        storage.Scan("mapping-key", "rules-1", false);
        Dictionary<string, string> indexAfter = syncIndexState();
        Assert(
            indexBefore.Count >= 3
                && indexAfter.Count == indexBefore.Count
                && indexBefore.All(pair => indexAfter.ContainsKey(pair.Key) && indexAfter[pair.Key] == pair.Value),
            "A Sync that finds nothing changed should leave the shared Sync index, its checksum and the local copy unwritten."
        );
        File.SetLastWriteTimeUtc(evidencePath, File.GetLastWriteTimeUtc(evidencePath).AddSeconds(2));
        object[] changedScanItems = (object[])Json.DeserializeObject(storage.Scan("mapping-key", "rules-1", false));
        Dictionary<string, string> indexChanged = syncIndexState();
        Assert(
            indexChanged.Any(pair =>
                pair.Key.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)
                && indexBefore.ContainsKey(pair.Key)
                && indexBefore[pair.Key] != pair.Value
            ),
            "A Sync that finds a changed file should rewrite the shared Sync index and its checksum."
        );
        Dictionary<string, object> changedEvidenceItem = changedScanItems
            .Cast<Dictionary<string, object>>()
            .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip");
        Assert(
            !Convert.ToBoolean(changedEvidenceItem["unchanged"]),
            "A changed modification timestamp should force evidence revalidation."
        );
        var crossComputerStorage = new PortableStorage("DOMAIN\\other-computer", mappingCache);
        crossComputerStorage.Map("mapping-key", root);
        object[] crossComputerItems = (object[])
            Json.DeserializeObject(crossComputerStorage.Scan("mapping-key", "rules-1", false));
        Dictionary<string, object> crossComputerEvidence = crossComputerItems
            .Cast<Dictionary<string, object>>()
            .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip");
        Assert(
            Convert.ToBoolean(crossComputerEvidence["unchanged"]),
            "The local Sync index should accelerate another launcher using the same protected workspace."
        );
        crossComputerStorage.Dispose();
        using (var evidenceBlocker = new FileStream(evidencePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (
            var sharedEvidenceBlocker = new FileStream(
                sharedEvidencePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            Dictionary<string, object> cachedWhileLocked = (
                (object[])Json.DeserializeObject(storage.Scan("mapping-key", "rules-1", false))
            )
                .Cast<Dictionary<string, object>>()
                .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip");
            Assert(
                Convert.ToBoolean(cachedWhileLocked["accepted"]) && Convert.ToBoolean(cachedWhileLocked["unchanged"]),
                "An unchanged cached file should not be reopened during incremental Sync."
            );
            Dictionary<string, object> forcedWhileLocked = (
                (object[])Json.DeserializeObject(storage.Scan("mapping-key", "rules-1", true))
            )
                .Cast<Dictionary<string, object>>()
                .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip");
            Assert(
                !Convert.ToBoolean(forcedWhileLocked["accepted"]) && !Convert.ToBoolean(forcedWhileLocked["unchanged"]),
                "Full Rescan should reopen evidence and report a transient exclusive file lock."
            );
        }
        File.SetLastWriteTimeUtc(evidencePath, File.GetLastWriteTimeUtc(evidencePath).AddSeconds(2));
        Dictionary<string, object> recoveredAfterLock = (
            (object[])Json.DeserializeObject(storage.Scan("mapping-key", "rules-1", false))
        )
            .Cast<Dictionary<string, object>>()
            .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip");
        Assert(
            Convert.ToBoolean(recoveredAfterLock["accepted"]) && !Convert.ToBoolean(recoveredAfterLock["unchanged"]),
            "A transient read failure must not be cached after the file becomes available."
        );
        object[] fullScanItems = (object[])Json.DeserializeObject(storage.Scan("mapping-key", "rules-1", true));
        Assert(
            !Convert.ToBoolean(
                fullScanItems
                    .Cast<Dictionary<string, object>>()
                    .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip")["unchanged"]
            ),
            "Full Rescan should ignore the shared Sync index."
        );
        object[] changedRuleItems = (object[])Json.DeserializeObject(storage.Scan("mapping-key", "rules-2", false));
        Assert(
            !Convert.ToBoolean(
                changedRuleItems
                    .Cast<Dictionary<string, object>>()
                    .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip")["unchanged"]
            ),
            "A rule-set change should invalidate the shared Sync index."
        );
        foreach (
            string checksumPath in Directory.EnumerateFiles(
                Path.Combine(localEvidenceRoot, "System", "Sync Index"),
                "index-*.json.sha256",
                SearchOption.TopDirectoryOnly
            )
        )
            File.WriteAllText(
                checksumPath,
                new string('0', 64) + "  " + Path.GetFileNameWithoutExtension(checksumPath) + "\n",
                Encoding.ASCII
            );
        object[] damagedIndexItems = (object[])Json.DeserializeObject(storage.Scan("mapping-key", "rules-2", false));
        Assert(
            !Convert.ToBoolean(
                damagedIndexItems
                    .Cast<Dictionary<string, object>>()
                    .First(item => Convert.ToString(item["name"]) == "Shaw_Vivian_SAAR_24AUG2026.pdf.zip")["unchanged"]
            ),
            "A damaged Sync-index checksum should fall back to full validation."
        );
        Assert(
            !cachedScanItems
                .Cast<Dictionary<string, object>>()
                .Any(item =>
                    Convert.ToString(item["path"]).IndexOf("Sync Index", StringComparison.OrdinalIgnoreCase) >= 0
                ),
            "Sync-index shards must be excluded from evidence results. Paths: "
                + String.Join(
                    " | ",
                    cachedScanItems
                        .Cast<Dictionary<string, object>>()
                        .Select(item => Convert.ToString(item["path"]))
                        .Where(path => path.IndexOf("Sync Index", StringComparison.OrdinalIgnoreCase) >= 0)
                        .Take(10)
                )
        );
        string alternateDateEvidence = storage.StoreEvidence(
            "mapping-key",
            "GOV",
            "User Agreement",
            "Shaw_Vivian_GEN_User_Agreement_20260826.pdf.zip",
            EvidenceZip("Shaw_Vivian_GEN_User_Agreement_20260826.pdf", PdfBytes())
        );
        string alternateDateRelative = Path.Combine(
                "Organizations",
                "GOV",
                "GOV User Agreement",
                alternateDateEvidence
            ),
            alternateDatePath = LocalEvidenceFile(storage, "mapping-key", alternateDateRelative),
            normalizedDateName = "Shaw_Vivian_(GOV)_GEN_User_Agreement_26AUG2026.pdf.zip";
        byte[] alternateDateBytes = File.ReadAllBytes(alternateDatePath);
        var normalizedDateResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.NormalizeEvidenceFilename("mapping-key", alternateDateRelative, normalizedDateName)
                );
        string normalizedDatePath = LocalEvidenceFile(
            storage,
            "mapping-key",
            Path.Combine("Organizations", "GOV", "GOV User Agreement", normalizedDateName)
        );
        Assert(
            !File.Exists(alternateDatePath)
                && File.Exists(normalizedDatePath)
                && alternateDateBytes.SequenceEqual(File.ReadAllBytes(normalizedDatePath))
                && Convert.ToString(normalizedDateResponse["renamed"]).EndsWith(normalizedDateName),
            "Filename normalization should apply the folder organization and standard date without changing any file bytes."
        );
        storage.StoreEvidence("mapping-key", "GOV", "User Agreement", alternateDateEvidence, alternateDateBytes);
        var collisionResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.NormalizeEvidenceFilename("mapping-key", alternateDateRelative, normalizedDateName)
                );
        Assert(
            Convert.ToBoolean(collisionResponse["collision"])
                && File.Exists(alternateDatePath)
                && File.Exists(normalizedDatePath),
            "A normalization collision should preserve both files and return it for duplicate review instead of aborting Sync."
        );
        string conflictArchiveName = "Shaw_Vivian_(GOV)_GEN_User_Agreement_26AUG2026_CONFLICT_ABCDEF12.pdf.zip",
            conflictArchiveResult = storage.ArchiveEvidence("mapping-key", alternateDateRelative, conflictArchiveName),
            conflictArchiveRelative = Convert.ToString(
                ((Dictionary<string, object>)Json.DeserializeObject(conflictArchiveResult))["archived"]
            );
        Assert(
            Path.GetFileName(conflictArchiveRelative).IndexOf("CONFLICT_ABCDEF12", StringComparison.OrdinalIgnoreCase)
                >= 0
                && File.Exists(LocalEvidenceFile(storage, "mapping-key", conflictArchiveRelative)),
            "A non-authoritative same-name conflict should retain its traceable conflict identifier in the organization Archive even when the path must be shortened safely: "
                + conflictArchiveRelative
        );
        bool rejectedArchiveExtension = false;
        try
        {
            storage.ArchiveEvidence(
                "mapping-key",
                Path.Combine("Organizations", "GOV", "GOV User Agreement", normalizedDateName),
                "unsafe-conflict.exe"
            );
        }
        catch (InvalidDataException)
        {
            rejectedArchiveExtension = true;
        }
        Assert(
            rejectedArchiveExtension && File.Exists(normalizedDatePath),
            "A requested collision archive name must preserve the PDF or ZIP evidence extension and leave the source unchanged when rejected."
        );
        string reworkCollisionDirectory = Path.Combine(root, "Organizations", "GOV");
        Directory.CreateDirectory(reworkCollisionDirectory);
        string reworkCollisionName = "REWORK_Shaw_Vivian_(GOV)_GEN_User_Agreement_27AUG2026.pdf.zip",
            reworkCollisionPath = Path.Combine(reworkCollisionDirectory, reworkCollisionName),
            reworkCollisionRelative = Path.Combine("Organizations", "GOV", reworkCollisionName);
        File.WriteAllBytes(
            reworkCollisionPath,
            EvidenceZip(reworkCollisionName.Substring(0, reworkCollisionName.Length - 4), PdfBytes())
        );
        bool ordinaryReworkArchiveRejected = false;
        try
        {
            storage.ArchiveEvidence("mapping-key", reworkCollisionRelative);
        }
        catch (InvalidDataException)
        {
            ordinaryReworkArchiveRejected = true;
        }
        Assert(
            ordinaryReworkArchiveRejected && File.Exists(reworkCollisionPath),
            "Ordinary archive requests must not archive a REWORK-marked file."
        );
        // Inside a Full Rescan run as outside one, a file on the system folder waits for Commit.
        var reworkCollisionArchive =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.ArchiveEvidence("mapping-key", reworkCollisionRelative, null, true, fullRescanRun: true)
                );
        string reworkCollisionArchivedRelative = Convert.ToString(reworkCollisionArchive["archived"]);
        Assert(
            File.Exists(reworkCollisionPath)
                && Convert.ToBoolean(reworkCollisionArchive["queued"])
                && reworkCollisionArchivedRelative.StartsWith(
                    "Organizations/GOV/GOV Archive/",
                    StringComparison.OrdinalIgnoreCase
                )
                && !File.Exists(
                    Path.Combine(root, reworkCollisionArchivedRelative.Replace('/', Path.DirectorySeparatorChar))
                ),
            "Operator-approved collision cleanup should queue the archive of a REWORK-marked loser for Commit."
        );
        TakeBackMove(storage, reworkCollisionArchivedRelative, reworkCollisionRelative, "archive");
        string protectedSupportDirectory = Path.Combine(root, "System", "Reports");
        Directory.CreateDirectory(protectedSupportDirectory);
        string protectedSupportName = "support.pdf",
            protectedSupportPath = Path.Combine(protectedSupportDirectory, protectedSupportName);
        File.WriteAllBytes(protectedSupportPath, PdfBytes());
        bool protectedSupportRejected = false;
        try
        {
            storage.ArchiveEvidence("mapping-key", Path.Combine("System", "Reports", protectedSupportName), null, true);
        }
        catch (InvalidDataException)
        {
            protectedSupportRejected = true;
        }
        Assert(
            protectedSupportRejected && File.Exists(protectedSupportPath),
            "The collision-cleanup exception must remain limited to organization Rework evidence and reject protected System files."
        );
        bool rejectedUnsafeRename = false;
        try
        {
            storage.NormalizeEvidenceFilename(
                "mapping-key",
                Path.Combine("Organizations", "GOV", "GOV User Agreement", normalizedDateName),
                "..\\escape.zip"
            );
        }
        catch (InvalidDataException)
        {
            rejectedUnsafeRename = true;
        }
        Assert(rejectedUnsafeRename, "Date normalization should reject an unsafe target filename.");
        string olderEvidence = storage.StoreEvidence(
            "mapping-key",
            "GOV",
            "SAAR",
            "Shaw_Vivian_SAAR_24AUG2025.pdf.zip",
            EvidenceZip("Shaw_Vivian_SAAR_24AUG2025.pdf", PdfBytes())
        );
        string olderRelative = Path.Combine("Organizations", "GOV", "GOV SAAR", olderEvidence),
            archiveResult = storage.ArchiveEvidence("mapping-key", olderRelative);
        var archiveResponse = (Dictionary<string, object>)Json.DeserializeObject(archiveResult);
        string archivedRelative = Convert.ToString(archiveResponse["archived"]),
            archivedPath = LocalEvidenceFile(storage, "mapping-key", archivedRelative),
            olderPhysical = Path.Combine(localEvidenceRoot, "Organizations", "GOV", olderEvidence);
        Assert(
            !File.Exists(olderPhysical)
                && File.Exists(archivedPath)
                && archivedRelative.StartsWith(
                    "Organizations/GOV/GOV SAAR Archive/",
                    StringComparison.OrdinalIgnoreCase
                ),
            "Approved SAAR cleanup should move the local access-request record into the permanent organization SAAR Archive without deleting it."
        );
        string nestedOrganizationDirectory = Path.Combine(root, "GDMS", "General", "Brown_Jacob");
        Directory.CreateDirectory(nestedOrganizationDirectory);
        string nestedArchiveName = "Brown_Jacob_(GDMS)_GEN_User_Agreement_24AUG2025.pdf.zip",
            nestedArchivePath = Path.Combine(nestedOrganizationDirectory, nestedArchiveName);
        File.WriteAllBytes(
            nestedArchivePath,
            EvidenceZip("Brown_Jacob_(GDMS)_GEN_User_Agreement_24AUG2025.pdf", PdfBytes())
        );
        var nestedArchiveResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.ArchiveEvidence(
                        "mapping-key",
                        Path.Combine("GDMS", "General", "Brown_Jacob", nestedArchiveName)
                    )
                );
        string nestedArchivedRelative = Convert.ToString(nestedArchiveResponse["archived"]);
        Assert(
            nestedArchivedRelative.StartsWith("GDMS/GDMS Archive/", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(root, nestedArchivedRelative.Replace('/', Path.DirectorySeparatorChar))),
            "A nested organization should receive its own organization-named Archive folder."
        );
        string retainedEvidenceName = "Brown_Jacob_(GDMS)_PRIV_Training_Cert_24AUG2019.pdf.zip",
            retainedEvidencePath = Path.Combine(nestedOrganizationDirectory, retainedEvidenceName);
        File.WriteAllBytes(
            retainedEvidencePath,
            EvidenceZip("Brown_Jacob_(GDMS)_PRIV_Training_Cert_24AUG2019.pdf", PdfBytes())
        );
        var retainedArchiveResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.ArchiveEvidence(
                        "mapping-key",
                        Path.Combine("GDMS", "General", "Brown_Jacob", retainedEvidenceName)
                    )
                );
        string retainedArchivedRelative = Convert.ToString(retainedArchiveResponse["archived"]);
        Assert(
            retainedArchivedRelative.StartsWith("GDMS/GDMS Archive/Superseded/", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(root, retainedArchivedRelative.Replace('/', Path.DirectorySeparatorChar))),
            "Archived training evidence older than five years should be retained in the organization's Superseded folder."
        );
        string looseRelative = Path.Combine(
                "Organizations",
                "GOV",
                "GOV User Agreement",
                "Shaw_Vivian_GEN_User_Agreement_24AUG2026.pdf"
            ),
            loosePath = Path.Combine(localEvidenceRoot, looseRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(loosePath));
        File.WriteAllBytes(loosePath, PdfBytes());
        var compressionResponse =
            (Dictionary<string, object>)Json.DeserializeObject(storage.CompressEvidence("mapping-key", looseRelative));
        string compressedRelative = Convert.ToString(compressionResponse["compressed"]),
            compressedPath = LocalEvidenceFile(storage, "mapping-key", compressedRelative);
        Assert(
            !File.Exists(loosePath)
                && File.Exists(compressedPath)
                && Convert.ToBoolean(compressionResponse["sourceRemoved"])
                && !Convert.ToBoolean(compressionResponse["sourcePreserved"]),
            "Validated local compression should create and verify the ZIP before deleting its source PDF."
        );
        string repeatedCompression = storage.CompressEvidence("mapping-key", looseRelative);
        Assert(
            repeatedCompression.Contains("\"alreadyCompleted\":true")
                && repeatedCompression.Contains("Shaw_Vivian_GEN_User_Agreement_24AUG2026.pdf.zip"),
            "A repeated cleanup request should recognize the validated ZIP instead of reporting its removed PDF as missing."
        );
        using (var compressedStream = File.OpenRead(compressedPath))
        using (var compressedArchive = new ZipArchive(compressedStream, ZipArchiveMode.Read))
            Assert(
                compressedArchive.Entries.Count == 1
                    && compressedArchive.Entries[0].FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase),
                "Cleanup compression should create a ZIP containing exactly one PDF."
            );
        Assert(
            storage.ListEvidenceLocations("mapping-key").Contains("Shaw_Vivian_GEN_User_Agreement_24AUG2026.pdf.zip"),
            "The compressed local evidence should remain available to metadata refresh and publication without requiring a shared-drive rescan."
        );
        string exactCoexistRelative = Path.Combine(
                "Organizations",
                "GOV",
                "GOV DoD Cyber Cert",
                "Exact_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf"
            ),
            exactCoexistPath = Path.Combine(localEvidenceRoot, exactCoexistRelative),
            exactZipPath = exactCoexistPath + ".zip",
            completeOriginalDirectory = Path.Combine(
                localEvidenceRoot,
                "Organizations",
                "GOV",
                "GOV Complete",
                "Original PDFs"
            );
        int completeOriginalCount = Directory.Exists(completeOriginalDirectory)
            ? Directory.EnumerateFiles(completeOriginalDirectory, "*.pdf", SearchOption.TopDirectoryOnly).Count()
            : 0;
        Directory.CreateDirectory(Path.GetDirectoryName(exactCoexistPath));
        File.WriteAllBytes(exactCoexistPath, PdfBytes());
        File.WriteAllBytes(exactZipPath, EvidenceZip(Path.GetFileName(exactCoexistPath), PdfBytes()));
        string exactCoexistResult = storage.CompressEvidence("mapping-key", exactCoexistRelative);
        Assert(
            exactCoexistResult.Contains("\"alreadyCompleted\":true")
                && exactCoexistResult.Contains("\"sourceRemoved\":true")
                && !File.Exists(exactCoexistPath)
                && File.Exists(exactZipPath)
                && (
                    Directory.Exists(completeOriginalDirectory)
                        ? Directory
                            .EnumerateFiles(completeOriginalDirectory, "*.pdf", SearchOption.TopDirectoryOnly)
                            .Count()
                        : 0
                ) == completeOriginalCount,
            "A matching loose PDF and existing verified ZIP should complete idempotently while deleting the redundant source PDF."
        );
        string conflictRelative = Path.Combine(
                "Organizations",
                "GOV",
                "GOV DoD Cyber Cert",
                "Conflict_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf"
            ),
            conflictPath = Path.Combine(localEvidenceRoot, conflictRelative),
            conflictZipPath = conflictPath + ".zip";
        byte[] alternatePdf = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n% alternate evidence\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
        );
        File.WriteAllBytes(conflictPath, PdfBytes());
        File.WriteAllBytes(conflictZipPath, EvidenceZip(Path.GetFileName(conflictPath), alternatePdf));
        bool compressionCollisionObserved = false;
        try
        {
            storage.CompressEvidence("mapping-key", conflictRelative);
        }
        catch (IOException error)
        {
            compressionCollisionObserved = error.Message.Contains("collision review");
        }
        Assert(
            compressionCollisionObserved && File.Exists(conflictPath) && File.Exists(conflictZipPath),
            "Different PDFs sharing one compression destination must both remain intact for collision review."
        );
        MethodInfo beginCollisionTransaction = typeof(PortableStorage).GetMethod(
            "BeginTransaction",
            BindingFlags.Instance | BindingFlags.NonPublic
        );
        string collisionTransaction = Convert.ToString(
            beginCollisionTransaction.Invoke(
                storage,
                new object[]
                {
                    localEvidenceRoot,
                    "compression-delete-source",
                    conflictPath,
                    conflictZipPath,
                    Sha256(PdfBytes()),
                    "",
                }
            )
        );
        storage.LocalWorkspaceInfo("mapping-key");
        Assert(
            File.Exists(conflictPath) && File.Exists(conflictZipPath) && !File.Exists(collisionTransaction),
            "Recovering an interrupted compression collision must preserve both files, clear the stale transaction, and allow later work to continue so Sync can flag the pair for review."
        );
        string longCompressionDirectory = Path.Combine(localEvidenceRoot, "Organizations", "GOV", "GOV User Agreement");
        Directory.CreateDirectory(longCompressionDirectory);
        string longCompressionPrefix = "Shaw_Vivian_GEN_User_Agreement_",
            longCompressionSuffix = "_24AUG2026.pdf";
        int longCompressionFill = Math.Max(
            1,
            235 - longCompressionDirectory.Length - 1 - longCompressionPrefix.Length - longCompressionSuffix.Length
        );
        string longCompressionName =
                longCompressionPrefix + new string('X', longCompressionFill) + longCompressionSuffix,
            longCompressionPath = Path.Combine(longCompressionDirectory, longCompressionName),
            longCompressionRelative = Path.Combine("Organizations", "GOV", "GOV User Agreement", longCompressionName);
        Assert(
            longCompressionPath.Length >= 230 && longCompressionPath.Length < 248,
            "The long-path compression regression fixture should approach the legacy Windows limit without exceeding the source-file limit."
        );
        File.WriteAllBytes(longCompressionPath, PdfBytes());
        var longCompressionResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.CompressEvidence("mapping-key", longCompressionRelative));
        string longCompressedRelative = Convert.ToString(longCompressionResponse["compressed"]),
            longCompressedPath = LocalEvidenceFile(storage, "mapping-key", longCompressedRelative);
        Assert(
            !File.Exists(longCompressionPath) && File.Exists(longCompressedPath),
            "Local compression should use a short temporary name and delete the source only after ZIP verification without exceeding the Windows path limit."
        );

        string longEvidenceDirectory = Path.Combine(localEvidenceRoot, "Organizations", "GOV"),
            longEvidencePrefix = "Shaw_Vivian_GEN_User_Agreement_",
            longEvidenceSuffix = "_24AUG2026.pdf.zip";
        int longEvidenceFill = Math.Max(
            1,
            235 - longEvidenceDirectory.Length - 1 - longEvidencePrefix.Length - longEvidenceSuffix.Length
        );
        string longEvidenceName = longEvidencePrefix + new string('Y', longEvidenceFill) + longEvidenceSuffix,
            longEvidencePdfName = longEvidenceName.Substring(0, longEvidenceName.Length - 4);
        string storedLongEvidence = storage.StoreEvidence(
                "mapping-key",
                "GOV",
                "User Agreement",
                longEvidenceName,
                EvidenceZip(longEvidencePdfName, PdfBytes())
            ),
            storedLongEvidencePath = Path.Combine(longEvidenceDirectory, storedLongEvidence);
        Assert(
            storedLongEvidencePath.Length >= 230 && File.Exists(storedLongEvidencePath),
            "Atomic evidence storage should use short temporary and rollback names near the Windows path limit."
        );
        string manualStagingRoot = Convert.ToString(
            typeof(PortableStorage)
                .GetMethod("LocalPerformanceCacheDirectory", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(storage, new object[] { root, "Manual Evidence Staging" })
        );
        Assert(
            Path.Combine(manualStagingRoot, new string('a', 32), longEvidenceName).Length >= 260,
            "The PDF upload regression must exceed MAX_PATH if staging repeats the full evidence filename."
        );
        var longPdfUpload =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.StoreEvidencePdf("mapping-key", "GOV", "User Agreement", longEvidenceName, PdfBytes())
                );
        using (var longPdfZip = ZipFile.OpenRead(storedLongEvidencePath))
            Assert(
                longPdfZip.Entries.Count == 1
                    && longPdfZip.Entries[0].FullName == longEvidencePdfName
                    && Convert.ToString(longPdfUpload["filename"]) == longEvidenceName
                    && storage
                        .VerifyStoredEvidencePdf(
                            "mapping-key",
                            "GOV",
                            "User Agreement",
                            longEvidenceName,
                            Sha256(PdfBytes())
                        )
                        .Contains("\"stored\":true"),
                "PDF upload must use short staging names while preserving the full canonical PDF name inside the verified ZIP."
            );
        File.WriteAllText(Path.Combine(root, "Shaw_Vivian_DOD_Cyber_24AUG2026.txt"), "not evidence");
        File.WriteAllBytes(
            Path.Combine(root, "Shaw_Vivian_DOD_Cyber_24AUG2026.pdf"),
            Encoding.ASCII.GetBytes("not a pdf")
        );
        scan = storage.Scan("mapping-key", "legacy", true);
        object[] scannedItems = (object[])Json.DeserializeObject(scan);
        Dictionary<string, object> textItem = ItemNamed(scannedItems, "Shaw_Vivian_DOD_Cyber_24AUG2026.txt");
        Dictionary<string, object> fakePdfItem = ItemNamed(scannedItems, "Shaw_Vivian_DOD_Cyber_24AUG2026.pdf");
        Assert(
            !Convert.ToBoolean(textItem["accepted"])
                && Convert.ToString(textItem["error"]).Contains("Only PDF evidence"),
            "Directory scan should reject non-PDF evidence."
        );
        Assert(!Convert.ToBoolean(fakePdfItem["accepted"]), "Directory scan should reject a renamed non-PDF file.");
        string correctionRelative = "Shaw_Vivian_GEN_SAAR_24AUG2026.pdf",
            correctionPath = Path.Combine(root, correctionRelative);
        File.WriteAllBytes(correctionPath, Encoding.ASCII.GetBytes("correction required"));
        var reworkResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.MoveEvidenceToRework("mapping-key", correctionRelative));
        string reworkedRelative = Convert.ToString(reworkResponse["reworked"]),
            reworkedPath = Path.Combine(root, reworkedRelative.Replace('/', Path.DirectorySeparatorChar));
        string rootOrganization = new DirectoryInfo(root).Name;
        Assert(
            !File.Exists(correctionPath)
                && File.Exists(reworkedPath)
                && reworkedRelative == "REWORK_Shaw_Vivian_GEN_SAAR_24AUG2026.pdf"
                && !Directory.Exists(Path.Combine(root, rootOrganization + " Rework")),
            "A correction PDF at the organization root should stay there with a REWORK_ filename, without a Rework folder, even when its PDF bytes are invalid."
        );
        object[] correctionScanItems = (object[])Json.DeserializeObject(storage.Scan("mapping-key", "legacy", true));
        Dictionary<string, object> rejectedCorrection = ItemNamed(
            correctionScanItems,
            "REWORK_Shaw_Vivian_GEN_SAAR_24AUG2026.pdf"
        );
        Assert(
            !Convert.ToBoolean(rejectedCorrection["accepted"]),
            "Sync should inspect REWORK corrections and keep unreadable corrections marked with a validation failure."
        );
        Assert(
            storage
                .MoveEvidenceToRework("mapping-key", "REWORK_Shaw_Vivian_GEN_SAAR_24AUG2026.pdf")
                .Contains("REWORK_Shaw_Vivian_GEN_SAAR_24AUG2026.pdf")
                && File.Exists(reworkedPath)
                && !Directory.EnumerateFiles(root, "REWORK_REWORK_*").Any(),
            "Marking an already-marked file REWORK must not add a second marker."
        );
        string nestedReworkDirectory = Path.Combine(root, "NGC", "Privileged", "Miller_Ava");
        Directory.CreateDirectory(nestedReworkDirectory);
        string nestedReworkName = "Miller_Ava_(NGC)_GEN_SAAR_24AUG2026.pdf",
            nestedReworkPath = Path.Combine(nestedReworkDirectory, nestedReworkName);
        File.WriteAllBytes(nestedReworkPath, Encoding.ASCII.GetBytes("correction required"));
        var nestedReworkResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.MoveEvidenceToRework(
                        "mapping-key",
                        Path.Combine("NGC", "Privileged", "Miller_Ava", nestedReworkName)
                    )
                );
        string nestedReworkedRelative = Convert.ToString(nestedReworkResponse["reworked"]);
        Assert(
            nestedReworkedRelative == "NGC/REWORK_" + nestedReworkName
                && File.Exists(Path.Combine(root, nestedReworkedRelative.Replace('/', Path.DirectorySeparatorChar)))
                && !Directory.Exists(Path.Combine(root, "NGC", "NGC Rework")),
            "A correction in a nested folder should move to its organization folder with a REWORK_ filename."
        );
        string localNgcRework = Path.Combine(localEvidenceRoot, "Organizations", "NGC");
        Directory.CreateDirectory(localNgcRework);
        string promotableCorrectionName = "REWORK_Miller_Ava_(NGC)_User_Agreement_24AUG2026.pdf",
            promotableCorrectionPath = Path.Combine(localNgcRework, promotableCorrectionName);
        File.WriteAllBytes(promotableCorrectionPath, PdfBytes());
        object[] promotableScanItems = (object[])
            (
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ScanWithJournal("mapping-key", "rework-mode-rules", false, null, false)
                    )
            )["items"];
        Dictionary<string, object> promotableCorrection = ItemNamed(promotableScanItems, promotableCorrectionName);
        Assert(
            Convert.ToBoolean(promotableCorrection["accepted"])
                && Convert.ToString(promotableCorrection["path"]) == "Organizations/NGC/" + promotableCorrectionName,
            "Daily Sync should validate a readable REWORK-marked PDF in the local organization folder."
        );
        object[] repeatedDailyReworkScanItems = (object[])
            (
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ScanWithJournal("mapping-key", "rework-mode-rules", false, null, false)
                    )
            )["items"];
        Dictionary<string, object> repeatedDailyReworkCorrection = ItemNamed(
            repeatedDailyReworkScanItems,
            promotableCorrectionName
        );
        Assert(
            Convert.ToBoolean(repeatedDailyReworkCorrection["unchanged"]),
            "Daily Sync should reuse validated unchanged Rework evidence for fast routine operation."
        );
        object[] fullDailyReworkScanItems = (object[])
            (
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.ScanWithJournal("mapping-key", "rework-mode-rules-v2", false, null, false)
                    )
            )["items"];
        Dictionary<string, object> fullyRevalidatedReworkCorrection = ItemNamed(
            fullDailyReworkScanItems,
            promotableCorrectionName
        );
        Assert(
            !Convert.ToBoolean(fullyRevalidatedReworkCorrection["unchanged"]),
            "A local rule-set change must revalidate unchanged Rework evidence for recovery."
        );
        var unmarkedResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.NormalizeEvidenceFilename(
                        "mapping-key",
                        Convert.ToString(fullyRevalidatedReworkCorrection["path"]),
                        "Miller_Ava_(NGC)_User_Agreement_24AUG2026.pdf"
                    )
                );
        var promotionResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.OrganizeEvidence(
                        "mapping-key",
                        Convert.ToString(unmarkedResponse["renamed"]),
                        "User Agreement"
                    )
                );
        string promotedRelative = Convert.ToString(promotionResponse["organized"]),
            promotedPath = LocalEvidenceFile(storage, "mapping-key", promotedRelative);
        Assert(
            promotedRelative == "Organizations/NGC/NGC User Agreement/Miller_Ava_(NGC)_User_Agreement_24AUG2026.pdf"
                && File.Exists(promotedPath)
                && !File.Exists(promotableCorrectionPath),
            "A validated REWORK correction should lose its marker and file into its organization-prefixed canonical document-type folder with its source removed only after verification."
        );
        string invalidZipName = "Miller Ava (NGC) GEN SAAR 20260826.zip",
            invalidZipRelative = Path.Combine("NGC", "Privileged", "Miller_Ava", invalidZipName),
            invalidZipPath = Path.Combine(root, invalidZipRelative),
            embeddedPdfName = "Miller_Ava_(NGC)_GEN_SAAR_20260826.pdf";
        File.WriteAllBytes(invalidZipPath, EvidenceZip(embeddedPdfName, PdfBytes()));
        var extractedReworkResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.MoveEvidenceToRework("mapping-key", invalidZipRelative));
        string extractedReworkRelative = Convert.ToString(extractedReworkResponse["reworked"]),
            extractedReworkPath = Path.Combine(root, extractedReworkRelative.Replace('/', Path.DirectorySeparatorChar));
        Assert(
            Convert.ToBoolean(extractedReworkResponse["extracted"])
                && File.Exists(invalidZipPath)
                && File.Exists(extractedReworkPath)
                && extractedReworkPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase),
            "An invalidly named one-PDF ZIP should be extracted to a loose REWORK_ PDF in the organization folder while preserving the source ZIP."
        );
        Assert(
            extractedReworkRelative == "NGC/REWORK_Miller_Ava_(NGC)_GEN_SAAR_20260826.pdf",
            "The extracted correction must carry the REWORK_ marker in its organization folder. Result: "
                + extractedReworkRelative
        );
        Assert(
            File.ReadAllBytes(extractedReworkPath).SequenceEqual(PdfBytes()),
            "The Rework extraction must preserve the embedded PDF bytes exactly."
        );
        string interruptedZipName = "Miller Ava (NGC) User Agreement 20260827.zip",
            interruptedZipRelative = Path.Combine("NGC", "Privileged", "Miller_Ava", interruptedZipName),
            interruptedZipPath = Path.Combine(root, interruptedZipRelative),
            interruptedPdfName = "Miller_Ava_(NGC)_User_Agreement_20260827.pdf",
            interruptedPdfPath = Path.Combine(root, "NGC", "REWORK_" + interruptedPdfName);
        File.WriteAllBytes(interruptedZipPath, EvidenceZip(interruptedPdfName, PdfBytes()));
        bool reworkInterruptionObserved = false;
        try
        {
            PortableStorage.FailAfterStageForTests = "rework-extract-move";
            storage.MoveEvidenceToRework("mapping-key", interruptedZipRelative);
        }
        catch (IOException)
        {
            reworkInterruptionObserved = true;
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
        }
        Assert(
            reworkInterruptionObserved && File.Exists(interruptedZipPath) && File.Exists(interruptedPdfPath),
            "An interrupted ZIP extraction should retain the source while preserving the verified destination for transaction recovery."
        );
        storage.Scan("mapping-key", "legacy", true);
        Assert(
            File.Exists(interruptedZipPath)
                && File.Exists(interruptedPdfPath)
                && File.ReadAllBytes(interruptedPdfPath).SequenceEqual(PdfBytes()),
            "Transaction recovery should verify the extracted PDF while retaining the interrupted source ZIP."
        );
        string bulkUnarchiveDirectory = Path.Combine(root, "Bulk Unarchive"),
            nestedBulkUnarchiveDirectory = Path.Combine(bulkUnarchiveDirectory, "Nested");
        Directory.CreateDirectory(nestedBulkUnarchiveDirectory);
        string bulkZipOne = Path.Combine(bulkUnarchiveDirectory, "Shaw_Vivian_(GOV)_GEN_SAAR_24AUG2026.pdf.zip"),
            bulkZipTwo = Path.Combine(
                nestedBulkUnarchiveDirectory,
                "Miller_Ava_(NGC)_User_Agreement_24AUG2026.pdf.zip"
            );
        File.WriteAllBytes(bulkZipOne, EvidenceZip("Shaw_Vivian_(GOV)_GEN_SAAR_24AUG2026.pdf", PdfBytes()));
        File.WriteAllBytes(bulkZipTwo, EvidenceZip("Miller_Ava_(NGC)_User_Agreement_24AUG2026.pdf", PdfBytes()));
        var unarchiveList =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.ListUnarchiveCandidates("mapping-key", new[] { bulkUnarchiveDirectory }, true)
                );
        object[] unarchiveItems = (object[])unarchiveList["items"];
        Assert(
            unarchiveItems.Length == 2,
            "Bulk Unarchive should discover ZIP evidence recursively beneath the selected mapped-system folder."
        );
        string bulkRelativeOne = Path.Combine("Bulk Unarchive", Path.GetFileName(bulkZipOne));
        // Never extracted in place, in a Full Rescan run either (one in an Archive folder:
        // PortableUnarchiveLocalTests.cs).
        string unarchiveRefusal = RefusalMessage(() => storage.UnarchiveEvidence("mapping-key", bulkRelativeOne));
        Assert(
            unarchiveRefusal
                == "InvalidDataException: This ZIP is not in an Archive folder. Only a ZIP in an Archive folder is unarchived, so that Commit can copy its PDF beside it."
                && File.Exists(bulkZipOne)
                && Directory.GetFiles(bulkUnarchiveDirectory).Length == 1,
            "Unarchive should refuse a ZIP outside an Archive folder and leave the system folder as it is: "
                + unarchiveRefusal
        );
        string reworkDirectory = Path.Combine(root, "NGC"),
            archiveDate = DateTime
                .UtcNow.Date.AddYears(-2)
                .AddDays(-1)
                .ToString("ddMMMyyyy", CultureInfo.InvariantCulture)
                .ToUpperInvariant(),
            graceDate = DateTime
                .UtcNow.Date.AddYears(-1)
                .AddDays(-60)
                .ToString("ddMMMyyyy", CultureInfo.InvariantCulture)
                .ToUpperInvariant(),
            supersededDate = DateTime
                .UtcNow.Date.AddYears(-6)
                .ToString("ddMMMyyyy", CultureInfo.InvariantCulture)
                .ToUpperInvariant(),
            currentDate = DateTime
                .UtcNow.Date.AddMonths(-6)
                .ToString("ddMMMyyyy", CultureInfo.InvariantCulture)
                .ToUpperInvariant(),
            oldSaarDate = DateTime
                .UtcNow.Date.AddYears(-8)
                .ToString("ddMMMyyyy", CultureInfo.InvariantCulture)
                .ToUpperInvariant();
        string oldReworkName = "REWORK_Miller_Ava_(WRONG)_DoD_Cyber_Cert_" + archiveDate + ".pdf",
            graceReworkName = "REWORK_Miller_Ava_(WRONG)_User_Agreement_" + graceDate + ".pdf",
            supersededReworkName = "REWORK_Miller_Ava_(WRONG)_User_Agreement_" + supersededDate + ".pdf.zip",
            currentReworkName = "REWORK_Miller_Ava_(WRONG)_DoD_Cyber_Cert_" + currentDate + ".pdf",
            oldSaarReworkName = "REWORK_Miller_Ava_(WRONG)_PRIV_DTA_SAAR_" + oldSaarDate + ".pdf",
            oldYearOnlyName =
                "REWORK_Miller_Ava_(WRONG)_DoD_Cyber_Cert_"
                + DateTime.UtcNow.Date.AddYears(-2).Year.ToString(CultureInfo.InvariantCulture)
                + ".pdf",
            currentYearOnlyName =
                "REWORK_Miller_Ava_(WRONG)_DoD_Cyber_Cert_"
                + DateTime.UtcNow.Date.AddYears(-1).Year.ToString(CultureInfo.InvariantCulture)
                + ".pdf",
            disabledSaarName = "Miller_Ava_(NGC)_GEN_SAAR_DISABLED_" + currentDate + ".pdf",
            activeExpiredName = "Miller_Ava_(NGC)_User_Agreement_" + archiveDate + ".pdf",
            expired8570Name = "Miller_Ava_(NGC)_8570_Memo_" + archiveDate + ".pdf",
            grace8570Name = "Miller_Ava_(NGC)_8570_Memo_" + graceDate + ".pdf",
            misplacedDate = DateTime
                .UtcNow.Date.AddYears(-4)
                .ToString("ddMMMyyyy", CultureInfo.InvariantCulture)
                .ToUpperInvariant(),
            misplacedAgreementName = "Miller_Ava_(NGC)_User_Agreement_" + misplacedDate + ".pdf",
            misplacedDisabledSaarName = "Miller_Ava_(NGC)_GEN_SAAR_DISABLED_" + oldSaarDate + ".pdf";
        File.WriteAllBytes(
            Path.Combine(reworkDirectory, oldReworkName),
            Encoding.ASCII.GetBytes("old filename correction")
        );
        File.WriteAllBytes(
            Path.Combine(reworkDirectory, graceReworkName),
            Encoding.ASCII.GetBytes("evidence inside overdue grace period")
        );
        File.WriteAllBytes(
            Path.Combine(reworkDirectory, supersededReworkName),
            EvidenceZip(supersededReworkName.Substring(0, supersededReworkName.Length - 4), PdfBytes())
        );
        File.WriteAllBytes(
            Path.Combine(reworkDirectory, currentReworkName),
            Encoding.ASCII.GetBytes("current correction")
        );
        File.WriteAllBytes(
            Path.Combine(reworkDirectory, oldSaarReworkName),
            Encoding.ASCII.GetBytes("non-expiring SAAR correction")
        );
        string renamableReworkName = "REWORK_Jones Maria (WRONG) DoD Cyber Cert " + currentDate + ".pdf",
            canonicalReworkName = "Jones_Maria_(NGC)_DoD_Cyber_Cert_" + currentDate + ".pdf",
            renamableReworkRelative = Path.Combine("NGC", renamableReworkName);
        File.WriteAllBytes(Path.Combine(reworkDirectory, renamableReworkName), PdfBytes());
        var normalizedReworkResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.NormalizeEvidenceFilename("mapping-key", renamableReworkRelative, canonicalReworkName)
                );
        string normalizedReworkRelative = Convert.ToString(normalizedReworkResponse["renamed"]),
            normalizedReworkPath = Path.Combine(
                root,
                normalizedReworkRelative.Replace('/', Path.DirectorySeparatorChar)
            );
        Assert(
            !File.Exists(Path.Combine(reworkDirectory, renamableReworkName)) && File.Exists(normalizedReworkPath),
            "Document Renamer should normalize a REWORK-marked loose PDF to its unmarked canonical name without changing its contents."
        );
        var organizedReworkResponse =
            (Dictionary<string, object>)
                Json.DeserializeObject(
                    storage.OrganizeEvidence("mapping-key", normalizedReworkRelative, "DoD Cyber Cert")
                );
        string organizedReworkRelative = Convert.ToString(organizedReworkResponse["organized"]);
        Assert(
            organizedReworkRelative.StartsWith("NGC/NGC DoD Cyber Cert/", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(root, organizedReworkRelative.Replace('/', Path.DirectorySeparatorChar)))
                && !File.Exists(normalizedReworkPath),
            "A normalized REWORK PDF should file into the organization's prefixed document-type folder after strict validation."
        );
        File.WriteAllBytes(
            Path.Combine(reworkDirectory, oldYearOnlyName),
            Encoding.ASCII.GetBytes("old year-only correction")
        );
        File.WriteAllBytes(
            Path.Combine(reworkDirectory, currentYearOnlyName),
            Encoding.ASCII.GetBytes("current year-only correction")
        );
        File.WriteAllBytes(
            Path.Combine(nestedReworkDirectory, disabledSaarName),
            Encoding.ASCII.GetBytes("disabled access request")
        );
        File.WriteAllBytes(
            Path.Combine(nestedReworkDirectory, activeExpiredName),
            Encoding.ASCII.GetBytes("expired active agreement")
        );
        File.WriteAllBytes(
            Path.Combine(nestedReworkDirectory, expired8570Name),
            Encoding.ASCII.GetBytes("expired legacy certification memo")
        );
        string legacy8570Folder = Path.Combine(root, "NGC", "8140 Certification Memo");
        Directory.CreateDirectory(legacy8570Folder);
        File.WriteAllBytes(Path.Combine(legacy8570Folder, grace8570Name), PdfBytes());
        string existingSupersededDirectory = Path.Combine(root, "NGC", "NGC Archive", "Superseded");
        Directory.CreateDirectory(existingSupersededDirectory);
        File.WriteAllBytes(
            Path.Combine(existingSupersededDirectory, misplacedAgreementName),
            Encoding.ASCII.GetBytes("incorrectly superseded agreement")
        );
        File.WriteAllBytes(
            Path.Combine(existingSupersededDirectory, misplacedDisabledSaarName),
            Encoding.ASCII.GetBytes("incorrectly superseded SAAR")
        );
        string looseArchiveDirectory = Path.Combine(
                root,
                "NGC",
                "NGC Archive",
                DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            ),
            looseArchivePdf = "Miller_Ava_(NGC)_User_Agreement_24AUG2025.pdf";
        Directory.CreateDirectory(looseArchiveDirectory);
        File.WriteAllBytes(Path.Combine(looseArchiveDirectory, looseArchivePdf), PdfBytes());
        string permanentSaarDirectory = Path.Combine(root, "NGC", "NGC SAAR Archive"),
            loosePermanentSaar = "Miller_Ava_(NGC)_GEN_SAAR_24AUG2020.pdf",
            unrelatedPermanentArchiveFile = "Miller_Ava_(NGC)_User_Agreement_24AUG2020.pdf";
        Directory.CreateDirectory(permanentSaarDirectory);
        File.WriteAllBytes(Path.Combine(permanentSaarDirectory, loosePermanentSaar), PdfBytes());
        File.WriteAllBytes(Path.Combine(permanentSaarDirectory, unrelatedPermanentArchiveFile), PdfBytes());
        string rejectedExtension = Path.Combine(nestedReworkDirectory, "Miller_Ava_(NGC)_unsupported.docx");
        File.WriteAllText(rejectedExtension, "unsupported evidence format", Encoding.UTF8);
        string incompleteEvidence = Path.Combine(
            nestedReworkDirectory,
            "Miller_Ava_(NGC)_User_Agreement_INCOMPLETE.pdf"
        );
        File.WriteAllBytes(incompleteEvidence, PdfBytes());
        var retentionResponse =
            (Dictionary<string, object>)Json.DeserializeObject(storage.ProcessReworkRetention("mapping-key"));
        object[] retentionMoves = (object[])retentionResponse["moved"];
        object[] retentionCompressed = (object[])retentionResponse["compressed"];
        object[] retentionDeleted = (object[])retentionResponse["deleted"],
            retentionPreserved = (object[])retentionResponse["preserved"];
        Assert(
            retentionMoves.Length >= 4,
            "Archive preflight should move disabled SAARs, repair misplaced archives, and reject unsupported active files without removing evidence solely because it is overdue."
        );
        Assert(
            retentionMoves
                .Cast<Dictionary<string, object>>()
                .Any(item => Convert.ToString(item["bucket"]) == "Unaccepted File Format"),
            "An unsupported active file should be renamed with REWORK_ in its organization folder and explicitly classified as an unaccepted format."
        );
        Assert(
            File.Exists(Path.Combine(root, "NGC", "REWORK_Miller_Ava_(NGC)_unsupported.docx"))
                && !File.Exists(rejectedExtension)
                && !Directory.Exists(Path.Combine(root, "NGC", "NGC Rework")),
            "An unsupported file moves to its organization folder as REWORK_ without creating a Rework folder."
        );
        Assert(
            retentionCompressed.Length == 0
                && File.Exists(Path.Combine(looseArchiveDirectory, looseArchivePdf))
                && !File.Exists(Path.Combine(looseArchiveDirectory, looseArchivePdf + ".zip"))
                && File.Exists(Path.Combine(permanentSaarDirectory, loosePermanentSaar))
                && !File.Exists(Path.Combine(permanentSaarDirectory, loosePermanentSaar + ".zip")),
            "Shared-drive Archive and SAAR Archive PDFs should be preserved without automatic network compression."
        );
        Assert(
            retentionDeleted.Length == 0
                && retentionPreserved.Length == 1
                && File.Exists(incompleteEvidence)
                && Convert.ToString(((Dictionary<string, object>)retentionPreserved[0])["sha256"])
                    == Sha256(File.ReadAllBytes(incompleteEvidence))
                && Convert.ToBoolean(((Dictionary<string, object>)retentionPreserved[0])["auditRecorded"]),
            "Operator-marked Incomplete evidence should be preserved and recorded immediately with its SHA-256 audit evidence."
        );
        Assert(
            File.Exists(Path.Combine(reworkDirectory, oldReworkName)),
            "Overdue Rework evidence should remain available for correction instead of being archived by age alone."
        );
        Assert(
            File.Exists(
                Path.Combine(reworkDirectory, supersededReworkName.Substring(0, supersededReworkName.Length - 4))
            ),
            "Even very old Rework evidence should remain present after ZIP extraction until an explicit archive, duplicate-cleanup, disable, or delete action occurs."
        );
        Assert(
            File.Exists(Path.Combine(reworkDirectory, oldYearOnlyName)),
            "A year-only filename is incomplete and must stay in Rework instead of driving an Archive decision."
        );
        Assert(
            File.Exists(Path.Combine(root, "NGC", "NGC SAAR Archive", disabledSaarName)),
            "A SAAR with a standalone DISABLED filename marker should move to the permanent organization SAAR Archive before evidence validation."
        );
        Assert(
            File.Exists(Path.Combine(root, "NGC", "NGC SAAR Archive", misplacedDisabledSaarName))
                && !File.Exists(Path.Combine(existingSupersededDirectory, misplacedDisabledSaarName)),
            "A SAAR previously placed in Superseded should be recovered into the permanent organization SAAR Archive."
        );
        Assert(
            File.Exists(
                Path.Combine(
                    root,
                    "NGC",
                    "NGC Archive",
                    DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    misplacedAgreementName
                )
            ) && !File.Exists(Path.Combine(existingSupersededDirectory, misplacedAgreementName)),
            "Evidence less than five years old should be repaired out of Superseded into the dated organization Archive."
        );
        Assert(
            File.Exists(Path.Combine(nestedReworkDirectory, activeExpiredName)),
            "Overdue evidence in an active or Rework folder should remain present and be reported Overdue indefinitely."
        );
        Assert(
            File.Exists(Path.Combine(nestedReworkDirectory, expired8570Name)),
            "Legacy 8570 evidence should remain present when overdue instead of being archived by age alone."
        );
        Assert(
            File.Exists(Path.Combine(legacy8570Folder, grace8570Name)),
            "An overdue legacy 8570 file in the 8140 Certification Memo folder should remain active until explicitly replaced or archived."
        );
        Assert(
            File.Exists(Path.Combine(reworkDirectory, currentReworkName))
                && File.Exists(Path.Combine(reworkDirectory, graceReworkName))
                && File.Exists(Path.Combine(reworkDirectory, oldYearOnlyName))
                && File.Exists(Path.Combine(reworkDirectory, currentYearOnlyName))
                && File.Exists(Path.Combine(reworkDirectory, oldSaarReworkName)),
            "Current, overdue, incomplete year-only, and SAAR evidence must remain available for validation or correction regardless of age."
        );
        storage.ProcessReworkRetention("mapping-key", "legacy", false);
        storage.Scan("mapping-key", "legacy", false);
        var incrementalRetention =
            (Dictionary<string, object>)
                Json.DeserializeObject(storage.ProcessReworkRetention("mapping-key", "legacy", false));
        Assert(
            !Convert.ToBoolean(incrementalRetention["dailyFullSweep"])
                && Convert.ToInt32(incrementalRetention["unchangedSkipped"]) > 0,
            "After the UTC-daily retention sweep, later Sync preflight runs should skip unchanged indexed evidence while continuing to inspect Rework."
        );
        string organizedSourceRelative = Path.Combine("Organizations", "GOV", "GOV SAAR", evidence),
            organizedResponseText = storage.OrganizeEvidence("mapping-key", organizedSourceRelative, "SAAR");
        var organizedResponse = (Dictionary<string, object>)Json.DeserializeObject(organizedResponseText);
        string organizedRelative = Convert.ToString(organizedResponse["organized"]);
        Assert(
            organizedRelative.StartsWith("Organizations/GOV/GOV SAAR/", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(root, organizedRelative.Replace('/', Path.DirectorySeparatorChar))),
            "Accepted active evidence should remain in its organization-prefixed canonical document-type folder with content integrity preserved."
        );
        string postCleanupScan = storage.Scan("mapping-key", "legacy", true);
        Assert(
            !postCleanupScan.Contains(nestedArchiveName) && postCleanupScan.Contains(nestedReworkName),
            "Organization Archive folders must remain excluded while Rework corrections remain visible to later Sync validation."
        );
        Assert(
            !postCleanupScan.Contains(loosePermanentSaar) && !postCleanupScan.Contains(unrelatedPermanentArchiveFile),
            "Sync must exclude permanent SAAR Archive files from account-state discovery."
        );
        bool rejectedInvalidCompression = false;
        try
        {
            storage.CompressEvidence("mapping-key", "Shaw_Vivian_DOD_Cyber_24AUG2026.pdf");
        }
        catch (InvalidOperationException)
        {
            rejectedInvalidCompression = true;
        }
        Assert(
            rejectedInvalidCompression
                && File.Exists(Path.Combine(root, "Shaw_Vivian_DOD_Cyber_24AUG2026.pdf"))
                && !File.Exists(Path.Combine(root, "Shaw_Vivian_DOD_Cyber_24AUG2026.pdf.zip")),
            "Shared-drive loose-PDF compression should be rejected while preserving the original network file."
        );
        bool rejectedFakeZip = false,
            rejectedNonPdfEntry = false;
        try
        {
            storage.StoreEvidence("mapping-key", "GOV", "DoD Cyber Cert", "fake.zip", new byte[] { 1, 2, 3 });
        }
        catch (InvalidDataException)
        {
            rejectedFakeZip = true;
        }
        try
        {
            storage.StoreEvidence(
                "mapping-key",
                "GOV",
                "DoD Cyber Cert",
                "text.zip",
                EvidenceZip("evidence.txt", Encoding.UTF8.GetBytes("text"))
            );
        }
        catch (InvalidDataException)
        {
            rejectedNonPdfEntry = true;
        }
        Assert(rejectedFakeZip, "Launcher storage should reject bytes that are not a ZIP.");
        Assert(rejectedNonPdfEntry, "Launcher storage should reject a ZIP containing a non-PDF file.");
        string reportResult = storage.StoreReport("mapping-key", "Compliance-Snapshot_TEST.pdf", PdfBytes()),
            localReports = Path.Combine(storage.LocalWorkspacePath("mapping-key"), "System", "Reports");
        Assert(
            reportResult.Contains("\"sha256\"")
                && reportResult.Contains("\"publishAtCommit\":true")
                && File.Exists(Path.Combine(localReports, "Compliance-Snapshot_TEST.pdf"))
                && File.Exists(Path.Combine(localReports, "Compliance-Snapshot_TEST.pdf.sha256"))
                && !File.Exists(Path.Combine(root, "System", "Reports", "Compliance-Snapshot_TEST.pdf")),
            "Compliance reports should be kept in the local copy with a matching SHA-256 file until Session Commit."
        );
        string reportHash = Sha256(PdfBytes()),
            stagedReport = storage.StageOutlookReportAttachment(
                "mapping-key",
                "Compliance-Snapshot_TEST.pdf",
                reportHash
            );
        Assert(
            Path.GetFileName(stagedReport) == "Compliance-Snapshot_TEST.pdf"
                && !stagedReport.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && File.ReadAllBytes(stagedReport).SequenceEqual(PdfBytes()),
            "A stored Compliance Snapshot should be staged as an exact local copy for an Outlook draft."
        );
        File.Delete(stagedReport);
        Directory.Delete(Path.GetDirectoryName(stagedReport));
        bool rejectedChangedReport = false,
            rejectedMissingReport = false,
            rejectedOutsideReports = false,
            rejectedBadChecksum = false;
        try
        {
            storage.StageOutlookReportAttachment("mapping-key", "Compliance-Snapshot_TEST.pdf", new string('a', 64));
        }
        catch (InvalidDataException)
        {
            rejectedChangedReport = true;
        }
        try
        {
            storage.StageOutlookReportAttachment("mapping-key", "Compliance-Snapshot_GONE.pdf", reportHash);
        }
        catch (FileNotFoundException)
        {
            rejectedMissingReport = true;
        }
        try
        {
            storage.StageOutlookReportAttachment("mapping-key", "..\\Compliance-Snapshot_TEST.pdf", reportHash);
        }
        catch (InvalidDataException)
        {
            rejectedOutsideReports = true;
        }
        try
        {
            PortableStorage.ValidateOutlookReportReference("Compliance-Snapshot_TEST.pdf", "not-a-hash");
        }
        catch (InvalidDataException)
        {
            rejectedBadChecksum = true;
        }
        Assert(
            rejectedChangedReport && rejectedMissingReport && rejectedOutsideReports && rejectedBadChecksum,
            "Outlook report attachments should require the exact stored Reports-folder file named by its checksum."
        );
        // An Organization Notice is stored and attached like a Compliance Snapshot, and is the one
        // draft that may carry its report, the organization spreadsheet and templates together.
        storage.StoreReport("mapping-key", "Organization-Notice_LM_20261209_A1B2C3D4.pdf", PdfBytes());
        string stagedNotice = storage.StageOutlookReportAttachment(
            "mapping-key",
            "Organization-Notice_LM_20261209_A1B2C3D4.pdf",
            reportHash
        );
        Assert(
            Path.GetFileName(stagedNotice) == "Organization-Notice_LM_20261209_A1B2C3D4.pdf",
            "A stored Organization Notice should be staged for its Outlook draft."
        );
        File.Delete(stagedNotice);
        Directory.Delete(Path.GetDirectoryName(stagedNotice));
        string notice = "Organization-Notice_LM_20261209_A1B2C3D4.pdf",
            snapshot = "Compliance-Snapshot_TEST.pdf";
        PortableStorage.ValidateOutlookAttachmentKinds(true, true, true, true, notice, false);
        PortableStorage.ValidateOutlookAttachmentKinds(false, true, true, true, notice, false);
        PortableStorage.ValidateOutlookAttachmentKinds(true, false, false, false, "", false);
        PortableStorage.ValidateOutlookAttachmentKinds(false, false, false, true, snapshot, false);
        foreach (
            var refused in new[]
            {
                new object[] { true, true, true, true, snapshot, false },
                new object[] { false, true, true, true, snapshot, false },
                new object[] { true, false, false, true, notice, false },
                new object[] { false, true, false, true, notice, false },
                new object[] { false, true, true, true, notice, true },
                new object[] { true, false, false, false, "", true },
            }
        )
        {
            bool rejected = false;
            try
            {
                PortableStorage.ValidateOutlookAttachmentKinds(
                    (bool)refused[0],
                    (bool)refused[1],
                    (bool)refused[2],
                    (bool)refused[3],
                    (string)refused[4],
                    (bool)refused[5]
                );
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            Assert(
                rejected,
                "Only an Organization Notice draft may combine its report, the organization spreadsheet and templates."
            );
        }
        bool rejectedOtherReport = false;
        try
        {
            PortableStorage.ValidateOutlookReportReference("Organization-Report_LM.pdf", reportHash);
        }
        catch (InvalidDataException)
        {
            rejectedOtherReport = true;
        }
        Assert(rejectedOtherReport, "Only Compliance Snapshots and Organization Notices can be attached from Reports.");
        string errorReportResult = storage.StoreErrorReport(
            "mapping-key",
            "ERR-TEST.txt",
            "R.A.P.T.O.R. Error Entry\r\nDetails: simulated failure"
        );
        string secondErrorReportResult = storage.StoreErrorReport(
            "mapping-key",
            "ERR-SECOND.txt",
            "R.A.P.T.O.R. Error Entry\r\nDetails: second simulated failure"
        );
        string dailyErrorName =
                "error-report-" + DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".txt",
            dailyErrorPath = Path.Combine(root, "System", "Error Reports", dailyErrorName),
            dailyErrorText = File.ReadAllText(dailyErrorPath, Encoding.UTF8);
        Assert(
            errorReportResult.Contains("System/Error Reports/" + dailyErrorName)
                && secondErrorReportResult.Contains("System/Error Reports/" + dailyErrorName)
                && dailyErrorText.Contains("simulated failure")
                && dailyErrorText.Contains("second simulated failure")
                && Directory.EnumerateFiles(Path.Combine(root, "System", "Error Reports"), "error-report-*.txt").Count()
                    == 1,
            "Plain-text error entries should append to one UTC-daily Notepad file beneath System/Error Reports."
        );
        // The hooks below act on the shared daily file only, so any other error-report write in the process (such as
        // the local fallback, or a deferred flush failure) goes through untouched.
        Func<string, bool> isSharedDailyFile = path =>
            String.Equals(Path.GetFullPath(path), Path.GetFullPath(dailyErrorPath), StringComparison.OrdinalIgnoreCase);
        // A flush that fails after the entry reached the shared file: no second copy, here or in the local fallback.
        string landedMarker = "ERR-LANDED-" + Guid.NewGuid().ToString("N"),
            landedResult;
        int landedFlushFailures = 0;
        PortableStorage.ErrorReportStreamForTests = (path, stream) =>
            isSharedDailyFile(path) ? new FailingErrorReportStream(stream, true, () => landedFlushFailures++) : stream;
        try
        {
            landedResult = storage.StoreErrorReport(
                "mapping-key",
                "ERR-LANDED.txt",
                "R.A.P.T.O.R. Error Entry\r\nReport ID: " + landedMarker + "\r\nDetails: simulated flush failure"
            );
        }
        finally
        {
            PortableStorage.ErrorReportStreamForTests = null;
        }
        Assert(
            landedFlushFailures == 1
                && ErrorReportCopies(File.ReadAllText(dailyErrorPath, Encoding.UTF8), landedMarker) == 1
                && LocalErrorReportCopies(mappingCache, root, dailyErrorName, landedMarker) == 0
                && landedResult.Contains("System/Error Reports/" + dailyErrorName)
                && landedResult.Contains("\"localFallback\":false"),
            "An error entry whose flush fails after it was written must not be appended again or copied to the local fallback."
        );
        // The same, on a share that also fails the first read-back: the read is retried, so there is still one copy.
        string flakyMarker = "ERR-FLAKY-" + Guid.NewGuid().ToString("N"),
            flakyResult;
        int flakyReadBacks = 0;
        PortableStorage.ErrorReportStreamForTests = (path, stream) =>
            isSharedDailyFile(path) ? new FailingErrorReportStream(stream, true, null) : stream;
        PortableStorage.ErrorReportReadBackForTests = (path, attempt) =>
        {
            if (!isSharedDailyFile(path))
                return;
            flakyReadBacks++;
            if (attempt == 0)
                throw new IOException("Simulated sharing violation on the first read-back.");
        };
        try
        {
            flakyResult = storage.StoreErrorReport(
                "mapping-key",
                "ERR-FLAKY.txt",
                "R.A.P.T.O.R. Error Entry\r\nReport ID: " + flakyMarker + "\r\nDetails: simulated flaky read-back"
            );
        }
        finally
        {
            PortableStorage.ErrorReportStreamForTests = null;
            PortableStorage.ErrorReportReadBackForTests = null;
        }
        Assert(
            flakyReadBacks == 2
                && ErrorReportCopies(File.ReadAllText(dailyErrorPath, Encoding.UTF8), flakyMarker) == 1
                && LocalErrorReportCopies(mappingCache, root, dailyErrorName, flakyMarker) == 0
                && flakyResult.Contains("\"localFallback\":false"),
            "A failed read-back of an error entry must be retried before the entry is copied to the local fallback."
        );
        // A write and flush that fail before any byte reaches the shared file: the entry is kept in the local fallback.
        string lostMarker = "ERR-LOST-" + Guid.NewGuid().ToString("N"),
            lostResult;
        // Only the shared write fails; the local fallback that follows is written normally.
        PortableStorage.ErrorReportStreamForTests = (path, stream) =>
            isSharedDailyFile(path) ? new FailingErrorReportStream(stream, false, null) : stream;
        try
        {
            lostResult = storage.StoreErrorReport(
                "mapping-key",
                "ERR-LOST.txt",
                "R.A.P.T.O.R. Error Entry\r\nReport ID: " + lostMarker + "\r\nDetails: simulated lost write"
            );
        }
        finally
        {
            PortableStorage.ErrorReportStreamForTests = null;
        }
        Assert(
            ErrorReportCopies(File.ReadAllText(dailyErrorPath, Encoding.UTF8), lostMarker) == 0
                && LocalErrorReportCopies(mappingCache, root, dailyErrorName, lostMarker) == 1
                && LocalErrorReportText(mappingCache, root, dailyErrorName)
                    .Contains("This entry may also be in the shared daily file in System/Error Reports")
                && lostResult.Contains("Protected Local Copy/System/Error Reports/Fallback/" + dailyErrorName)
                && lostResult.Contains("\"localFallback\":true"),
            "An error entry whose shared write never landed must be kept in the local fallback, marked as a possible duplicate."
        );

        string journalFirst = storage.ScanWithJournal("mapping-key", "journal-rules", true);
        var journalFirstObject = (Dictionary<string, object>)Json.DeserializeObject(journalFirst);
        string journalRun = Convert.ToString(journalFirstObject["runId"]);
        object[] journalFirstItems = (object[])journalFirstObject["items"];
        Assert(
            journalFirstItems
                .Cast<Dictionary<string, object>>()
                .Any(item =>
                    item.ContainsKey("externalSharedAddition")
                    && Convert.ToBoolean(item["externalSharedAddition"], CultureInfo.InvariantCulture)
                ),
            "A full shared-folder scan should flag evidence that has no matching local-workspace publication receipt."
        );
        journalFirst = storage.ScanWithJournal("mapping-key", "journal-rules", false);
        journalRun = Convert.ToString(((Dictionary<string, object>)Json.DeserializeObject(journalFirst))["runId"]);
        string journalResumed = storage.ScanWithJournal("mapping-key", "journal-rules", false);
        var journalResumedObject = (Dictionary<string, object>)Json.DeserializeObject(journalResumed);
        Assert(
            journalRun == Convert.ToString(journalResumedObject["runId"])
                && Convert.ToInt32(journalResumedObject["resumedFiles"]) > 0,
            "An uncommitted Sync journal should resume completed file validation after restart or reconnect."
        );
        storage.CommitSyncJournal("mapping-key", journalRun);
        Assert(
            storage.CommitSyncJournal("mapping-key", journalRun).Contains("\"committed\":true"),
            "Sync journal commit should be safely repeatable."
        );
        string incrementalScan = storage.ScanWithJournal("mapping-key", "journal-rules", false);
        var incrementalScanObject = (Dictionary<string, object>)Json.DeserializeObject(incrementalScan);
        string incrementalRun = Convert.ToString(incrementalScanObject["runId"]);
        object[] incrementalItems = (object[])incrementalScanObject["items"];
        var unchangedPaths = new HashSet<string>(
            incrementalItems
                .Cast<Dictionary<string, object>>()
                .Where(item => item.ContainsKey("unchanged") && Convert.ToBoolean(item["unchanged"]))
                .Select(item => Convert.ToString(item["path"])),
            StringComparer.OrdinalIgnoreCase
        );
        var incrementalJournalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string incrementalJournalPath = Directory
            .EnumerateFiles(performanceCacheRoot, "sync-" + incrementalRun + ".jsonl", SearchOption.AllDirectories)
            .SingleOrDefault();
        Assert(
            !String.IsNullOrWhiteSpace(incrementalJournalPath),
            "The incremental Sync journal should be retained in the isolated local performance cache."
        );
        foreach (string line in File.ReadLines(incrementalJournalPath, Encoding.UTF8))
        {
            var entry = (Dictionary<string, object>)Json.DeserializeObject(line);
            if (entry.ContainsKey("type") && Convert.ToString(entry["type"]) == "file" && entry.ContainsKey("path"))
                incrementalJournalPaths.Add(Convert.ToString(entry["path"]));
        }
        Assert(
            unchangedPaths.Count > 0 && !unchangedPaths.Overlaps(incrementalJournalPaths),
            "Unchanged indexed evidence should be returned from the fast metadata pass without two durable journal writes per file."
        );
        Assert(
            incrementalJournalPath.IndexOf(Path.Combine("performance-cache", ""), StringComparison.OrdinalIgnoreCase)
                >= 0
                && !File.Exists(Path.Combine(root, "System", "Sync Journals", "sync-" + incrementalRun + ".jsonl")),
            "Resumable Sync journals should remain in the per-Windows-user local performance cache instead of adding per-file writes to the shared drive."
        );
        storage.CommitSyncJournal("mapping-key", incrementalRun);
        string interruptedRelative = Path.Combine("GOV", "Transaction_User_(GOV)_User_Agreement_24AUG2026.pdf"),
            interruptedPath = Path.Combine(root, interruptedRelative),
            interruptedTarget = "Transaction_User_(GOV)_User_Agreement_25AUG2026.pdf";
        Directory.CreateDirectory(Path.GetDirectoryName(interruptedPath));
        File.WriteAllBytes(interruptedPath, PdfBytes());
        bool interruptionObserved = false;
        try
        {
            PortableStorage.FailAfterStageForTests = "rename-move";
            storage.NormalizeEvidenceFilename("mapping-key", interruptedRelative, interruptedTarget);
        }
        catch (IOException)
        {
            interruptionObserved = true;
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
        }
        Assert(interruptionObserved, "The transaction recovery test must simulate a crash after a completed move.");
        storage.Map("mapping-key", root);
        Assert(
            !File.Exists(interruptedPath)
                && File.Exists(Path.Combine(Path.GetDirectoryName(interruptedPath), interruptedTarget))
                && !Directory
                    .EnumerateFiles(Path.Combine(root, "System", "Storage Transactions"), "transaction-*.json")
                    .Any(),
            "Mapping after an interrupted rename should reconcile the durable transaction without duplicating or losing the file."
        );
        string pendingRelative = Path.Combine("GOV", "Pending_User_(GOV)_DoD_Cyber_Cert_24AUG2026.pdf"),
            pendingPath = Path.Combine(localEvidenceRoot, pendingRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(pendingPath));
        File.WriteAllBytes(pendingPath, PdfBytes());
        bool pendingInterrupted = false;
        try
        {
            PortableStorage.FailAfterStageForTests = "scan-file-pending";
            storage.ScanWithJournal("mapping-key", "pending-rules", false);
        }
        catch (IOException)
        {
            pendingInterrupted = true;
        }
        finally
        {
            PortableStorage.FailAfterStageForTests = null;
        }
        Assert(
            pendingInterrupted
                && storage.ScanWithJournal("mapping-key", "pending-rules", false).Contains("Pending_User"),
            "A crash after a pending Sync journal entry should resume and validate that file on the next run."
        );
        string auditDirectory = Path.Combine(root, "System", "Audit Logs");
        storage.AppendAuditBatch(
            "mapping-key",
            new[]
            {
                "FULL ACCESS SESSION START: prior operator opened the system",
                "VERIFIED SYNC: processed evidence",
                "EDIT USER RECORD: corrected email",
                "ERROR: System folder mapping failed.; details use User Administration to continue",
                "EXPORT CSV: filtered directory",
                "EXPORT ORGANIZATION STATUS SNAPSHOT: organization GOV; 12 users including 1 disabled",
                "FULL ACCESS OPERATOR LOG OFF: no pending database, evidence, or recovery changes",
            }
        );
        string lastLogon = storage.ReadLastLogon("mapping-key");
        Assert(
            lastLogon.Contains("\"available\":true")
                && lastLogon.Contains("DOMAIN\\\\operator")
                && lastLogon.Contains("\"accessMode\":\"Full Access\"")
                && lastLogon.Contains("\"actionCount\":4")
                && lastLogon.Contains("\"syncActions\":1")
                && lastLogon.Contains("\"userChanges\":1")
                && lastLogon.Contains("\"reportActions\":2"),
            "The protected audit checkpoint should expose the newest prior Windows user, logon mode, and a bounded summary of that user's recorded actions."
        );
        int auditBaseline = Directory.Exists(auditDirectory)
            ? Directory
                .EnumerateFiles(auditDirectory, "audit-*.jsonl")
                .SelectMany(path => File.ReadLines(path, Encoding.UTF8))
                .Count()
            : 0;
        storage.AppendAudit("mapping-key", "TEST ACTION");
        storage.AppendAudit("mapping-key", "SECOND ACTION");
        storage.AppendAuditBatch("mapping-key", new[] { "BATCH ACTION ONE", "BATCH ACTION TWO", "BATCH ACTION THREE" });
        string auditPath = Directory.EnumerateFiles(auditDirectory, "audit-*.jsonl").SingleOrDefault();
        Assert(
            !String.IsNullOrWhiteSpace(auditPath),
            "The shared audit chain should contain exactly one current-day log."
        );
        var auditBlocker = new FileStream(auditPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var releaseAuditBlocker = new Thread(
            new ThreadStart(
                delegate
                {
                    Thread.Sleep(100);
                    auditBlocker.Dispose();
                }
            )
        );
        releaseAuditBlocker.Start();
        storage.AppendAudit("mapping-key", "ACTION AFTER TRANSIENT FILE LOCK");
        releaseAuditBlocker.Join();
        string[] auditLines = File.ReadAllLines(auditPath, Encoding.UTF8);
        Assert(
            auditLines.Length == auditBaseline + 6,
            "Audit batching and a later append should preserve every explicit audit action after a brief shared-folder file lock clears without logging a deletion for preserved Incomplete evidence. Actual entries: "
                + auditLines.Length.ToString(CultureInfo.InvariantCulture)
        );
        var firstAudit = (Dictionary<string, object>)Json.DeserializeObject(auditLines[0]);
        var secondAudit = (Dictionary<string, object>)Json.DeserializeObject(auditLines[1]);
        DateTimeOffset auditInstant;
        Assert(
            Convert.ToString(firstAudit["timestampUtc"]).EndsWith("Z")
                && DateTimeOffset.TryParse(Convert.ToString(firstAudit["timestampUtc"]), out auditInstant)
                && auditInstant.Offset == TimeSpan.Zero,
            "Audit timestamps should be unambiguous UTC ISO 8601 values."
        );
        Assert(
            Convert.ToInt64(firstAudit["sequence"]) == 1 && Convert.ToInt64(secondAudit["sequence"]) == 2,
            "Audit entries should use a continuous sequence."
        );
        Assert(
            Convert.ToString(secondAudit["previousHash"]) == Convert.ToString(firstAudit["entryHash"]),
            "Each audit entry should reference the previous entry hash."
        );
        string auditVerification = storage.VerifyAuditLogs("mapping-key");
        Assert(
            auditVerification.Contains("\"healthy\":true")
                && auditVerification.Contains("\"entries\":" + auditLines.Length.ToString(CultureInfo.InvariantCulture))
                && auditVerification.Contains("\"anchorAlgorithm\":\"RSA-SHA256\""),
            "The intact batched audit hash chain and cryptographic audit head should verify."
        );
        string auditAnchorPath = Path.Combine(auditDirectory, "head-anchors.jsonl");
        Assert(
            File.Exists(auditAnchorPath)
                && File.ReadAllText(auditAnchorPath, Encoding.UTF8).Contains("\"publicKeyId\"")
                && File.ReadAllText(auditAnchorPath, Encoding.UTF8).Contains("\"signature\""),
            "Every committed audit head should have a shared RSA-SHA256 signature anchor."
        );
        byte[] intactAuditAnchors = File.ReadAllBytes(auditAnchorPath);
        string tamperedAnchorText = Encoding
            .UTF8.GetString(intactAuditAnchors)
            .Replace("\"actor\":\"DOMAIN\\\\operator\"", "\"actor\":\"DOMAIN\\\\tampered\"");
        File.WriteAllText(auditAnchorPath, tamperedAnchorText, new UTF8Encoding(false));
        bool rejectedTamperedAnchor = false;
        try
        {
            storage.VerifyAuditLogs("mapping-key");
        }
        catch (InvalidDataException)
        {
            rejectedTamperedAnchor = true;
        }
        Assert(rejectedTamperedAnchor, "Changing a signed audit-head anchor must fail verification.");
        File.WriteAllBytes(auditAnchorPath, intactAuditAnchors);
        Assert(
            storage.VerifyAuditLogs("mapping-key").Contains("\"healthy\":true"),
            "Restoring the intact signed audit-anchor chain should restore verification."
        );
        Assert(
            Directory
                .EnumerateFiles(performanceCacheRoot, "verified-audit-head.cache", SearchOption.AllDirectories)
                .Any(),
            "A successful audit verification should save a Windows-user-protected incremental checkpoint outside the shared folder."
        );
        // Within one run the anchor log is verified incrementally: many actions in a row still work, an anchor changed in
        // place is still refused, and putting it back restores normal work and a full verification.
        for (int index = 0; index < 25; index++)
            storage.AppendAudit(
                "mapping-key",
                "INCREMENTAL ANCHOR ACTION " + index.ToString(CultureInfo.InvariantCulture)
            );
        byte[] anchorBytes = File.ReadAllBytes(auditAnchorPath);
        int lastAnchorStart = Array.LastIndexOf(anchorBytes, (byte)'\n', anchorBytes.Length - 2) + 1;
        string lastAnchor = Encoding.UTF8.GetString(anchorBytes, lastAnchorStart, anchorBytes.Length - lastAnchorStart);
        int stampAt = lastAnchor.IndexOf("\"timestampUtc\":\"", StringComparison.Ordinal);
        Assert(stampAt >= 0, "The newest anchor should carry a timestamp.");
        byte[] changedAnchors = (byte[])anchorBytes.Clone();
        int digit = lastAnchorStart + Encoding.UTF8.GetByteCount(lastAnchor.Substring(0, stampAt + 16 + 3));
        changedAnchors[digit] = (byte)(
            changedAnchors[digit] == (byte)'9' ? (byte)'8' : (byte)(changedAnchors[digit] + 1)
        );
        File.WriteAllBytes(auditAnchorPath, changedAnchors);
        bool refusedChangedAnchor = false;
        try
        {
            storage.AppendAudit("mapping-key", "ACTION AFTER ANCHOR CHANGE");
        }
        catch (InvalidDataException)
        {
            refusedChangedAnchor = true;
        }
        Assert(
            refusedChangedAnchor,
            "An anchor changed in place must be refused even after earlier actions verified the log in this run."
        );
        File.WriteAllBytes(auditAnchorPath, anchorBytes);
        storage.AppendAudit("mapping-key", "ACTION AFTER ANCHOR RESTORED");
        Assert(
            storage.VerifyAuditLogs("mapping-key").Contains("\"healthy\":true"),
            "With the anchor log restored, actions continue and a full verification passes."
        );
        string auditView = storage.ReadAuditLogs("mapping-key");
        Assert(
            auditView.Contains("\"recent\"")
                && auditView.IndexOf("SECOND ACTION", StringComparison.Ordinal)
                    < auditView.IndexOf("TEST ACTION", StringComparison.Ordinal),
            "The read-only audit view should return verified entries newest first."
        );
        Assert(
            Directory
                .EnumerateFiles(performanceCacheRoot, "verified-manifest.cache", SearchOption.AllDirectories)
                .Any(),
            "A verified Full Access read should keep the protected local database read cache."
        );
        string manifestCachePath = Directory
                .EnumerateFiles(performanceCacheRoot, "verified-manifest.cache", SearchOption.AllDirectories)
                .First(),
            firstCachedRead = storage.ReadManifest("mapping-key");
        Assert(
            storage.ReadManifest("mapping-key") == firstCachedRead,
            "A repeat read of an unchanged manifest cache should return the same verified manifest."
        );
        byte[] cacheBytes = File.ReadAllBytes(manifestCachePath);
        cacheBytes[cacheBytes.Length / 2] ^= 0x5A;
        File.WriteAllBytes(manifestCachePath, cacheBytes);
        Assert(
            storage.ReadManifest("mapping-key") == firstCachedRead
                && (
                    !File.Exists(manifestCachePath)
                    || Sha256(File.ReadAllBytes(manifestCachePath)) != Sha256(cacheBytes)
                ),
            "A changed manifest cache file must not be served from the remembered copy; it is checked again and replaced."
        );
        string retiredSharedLogs = Path.Combine(performanceCacheRoot, "retiredsharedkey000000000", "Performance"),
            retiredWorkspaceLogs = Path.Combine(performanceCacheRoot, "retiredworkspacekey000000", "Performance"),
            keptJournals = Path.Combine(performanceCacheRoot, "retiredworkspacekey000000", "Sync Journals");
        foreach (string directory in new[] { retiredSharedLogs, retiredWorkspaceLogs, keptJournals })
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "performance-2026-11-01.jsonl"), "{}");
        }
        using (var cleanupStorage = new PortableStorage("DOMAIN\\operator", mappingCache))
        {
            cleanupStorage.MapReadOnly("retired-performance-cleanup", root);
        }
        Assert(
            !Directory.Exists(retiredSharedLogs)
                && !Directory.Exists(retiredWorkspaceLogs)
                && File.Exists(Path.Combine(keptJournals, "performance-2026-11-01.jsonl")),
            "Mapping must delete every retired Performance timing-log folder in the local cache while keeping the cache's other folders."
        );

        Assert(storage.AcquireLease("mapping-key", "session-1"), "The first lease should be acquired.");
        string leaseHolder = competingStorage.LeaseHolder("mapping-key");
        Assert(
            leaseHolder.Contains("DOMAIN\\\\operator")
                && leaseHolder.Contains(Environment.MachineName)
                && leaseHolder.Contains("startedAtUtc")
                && !leaseHolder.Contains("session-1"),
            "A blocked launcher should see the verified operator, workstation, and start time without receiving the lease session token."
        );
        string leaseFencePath = Path.Combine(root, "System", "exclusive-editor-fence.json"),
            firstFence = File.ReadAllText(leaseFencePath, Encoding.UTF8);
        Assert(
            firstFence.Contains("\"generation\":1") && firstFence.Contains("\"sessionId\":\"session-1\""),
            "The first exclusive editor must establish a durable generation-one fencing token."
        );
        Assert(
            !TrackerContext.StorageActionRequiresSerialization("lease-acquire")
                && !TrackerContext.StorageActionRequiresSerialization("lease-renew")
                && TrackerContext.StorageActionRequiresSerialization("lease-release")
                && !TrackerContext.StorageActionRequiresSerialization("workspace-status")
                && !TrackerContext.StorageActionRequiresSerialization("workspace-progress")
                && !TrackerContext.StorageActionRequiresSerialization("operation-status")
                && !TrackerContext.StorageActionRequiresSerialization("outlook-draft")
                && TrackerContext.StorageActionRequiresSerialization("scan"),
            "Lease acquisition, renewal, operation reconciliation, constant-time local commit status and progress, Outlook-draft, local performance-report, and sanitized diagnostic operations must remain available while a long storage operation is running, while lease release must wait behind that operation."
        );
        string receiptId = "22222222-2222-4222-8222-222222222222";
        storage.SaveOperationReceipt("mapping-key", receiptId, "state-commit", "{\"saved\":true}");
        string operationReceipt = storage.ReadOperationReceipt("mapping-key", receiptId);
        Assert(
            operationReceipt.Contains("\"completed\":true") && operationReceipt.Contains("\\\"saved\\\":true"),
            "A completed mutation must leave a protected local receipt so a dropped browser response can be reconciled without repeating the write."
        );
        string exactReceiptId = "44444444-4444-4444-8444-444444444444",
            exactRequestHash = Sha256(Encoding.UTF8.GetBytes("exact-request")),
            replayed;
        storage.SaveOperationReceipt(
            "mapping-key",
            exactReceiptId,
            "state-commit",
            exactRequestHash,
            "{\"saved\":true}"
        );
        Assert(
            storage.TryReplayOperation("mapping-key", exactReceiptId, "state-commit", exactRequestHash, out replayed)
                && replayed == "{\"saved\":true}",
            "A repeated operation identity with the exact request fingerprint must replay the stored response without repeating the mutation."
        );
        bool rejectedOperationReuse = false;
        try
        {
            storage.TryReplayOperation(
                "mapping-key",
                exactReceiptId,
                "state-commit",
                Sha256(Encoding.UTF8.GetBytes("different-request")),
                out replayed
            );
        }
        catch (InvalidDataException)
        {
            rejectedOperationReuse = true;
        }
        Assert(rejectedOperationReuse, "An operation identity reused with different request bytes must be rejected.");
        string recoveryRequestHash = Sha256(Encoding.UTF8.GetBytes("recovery-request")),
            recoveryOperationId = "55555555-5555-4555-8555-555555555555",
            recoveryRun = storage.BeginRecoveryOperation(
                "mapping-key",
                recoveryOperationId,
                "workspace-publish",
                recoveryRequestHash,
                "GOV"
            );
        string runningReceipt = storage.ReadOperationReceipt("mapping-key", recoveryOperationId);
        Assert(
            runningReceipt.Contains("\"completed\":false")
                && runningReceipt.Contains("\"running\":true")
                && runningReceipt.Contains("\"action\":\"workspace-publish\""),
            "Operation status must expose an in-progress Session Commit without waiting for its root storage lock, so a dropped browser connection can reconnect to the background publication."
        );
        storage.FailRecoveryOperation(
            "mapping-key",
            recoveryRun,
            "workspace-publish",
            recoveryOperationId,
            recoveryRequestHash,
            "GOV",
            new IOException("Injected publication failure")
        );
        storage.FailRecoveryOperation(
            "mapping-key",
            recoveryRun,
            "workspace-publish",
            recoveryOperationId,
            recoveryRequestHash,
            "GOV",
            new IOException("Injected publication retry failure")
        );
        string recoveryCenter = storage.ReadRecoveryCenter("mapping-key");
        Assert(
            recoveryCenter.Contains("\"state\":\"failed\"")
                && recoveryCenter.Contains("\"organization\":\"GOV\"")
                && recoveryCenter.Contains("\"pendingRetries\":1")
                && recoveryCenter.Contains("\"attempts\":2"),
            "A failed durable operation must remain visible in the protected, organization-scoped recovery queue and retain its retry count."
        );
        storage.DeferRecoveryRetry("mapping-key", recoveryRequestHash);
        Assert(
            storage.ReadRecoveryCenter("mapping-key").Contains("\"state\":\"deferred\""),
            "An operator must be able to defer a failed recovery item without deleting it."
        );
        Assert(
            storage
                .ReadOperationReceipt("mapping-key", "33333333-3333-4333-8333-333333333333")
                .Contains("\"completed\":false"),
            "An unknown operation identity must report that no completion receipt exists."
        );
        string outlookHtml = TrackerContext.OutlookHtmlBody(
            "Sir/Ma'am,\nhttps://www.cyber.mil/cyber-awareness-challenge\nhttps://www.cdse.edu/Training/eLearning/DS-IA112/\n\nIMPORTANT — REQUIRED FILE NAME\n\nFormat: Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf\nExample: Brown_Jacob_(LM)_User_Agreement_26AUG2026.pdf\n\nFiles that do not follow this naming standard may be returned for correction.\n\nIf you have already submitted this document, please let us know. <Review>"
        );
        Assert(
            outlookHtml.Contains("background-color:#fff200")
                && outlookHtml.Contains("Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf")
                && outlookHtml.Contains("href=\"https://www.cyber.mil/cyber-awareness-challenge\"")
                && outlookHtml.Contains("href=\"https://www.cdse.edu/Training/eLearning/DS-IA112/\"")
                && outlookHtml.Contains("</span><br><br>If you have already submitted this document")
                && outlookHtml.Contains("&lt;Review&gt;")
                && !outlookHtml.Contains("<Review>"),
            "Outlook drafts should safely render clickable allowlisted training links, highlight only the filename instructions, and HTML-escape the remaining message."
        );
        const string highlight = "<span style=\"background-color:#fff200;color:#000000;font-weight:bold\">";
        string groupHtml = TrackerContext.OutlookHtmlBody(
            "Sir/Ma'am,\n\nIMPORTANT — REQUIRED FILE NAMES\n\nUser Agreement\nFormat: Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf\nExample: Brown_Jacob_(LM)_User_Agreement_26AUG2026.pdf\n\nDoD Cyber Cert\nFormat: Last_First_(ORG)_DoD_Cyber_Cert_DDMMMYYYY.pdf\nExample: Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf\n\nFiles that do not follow these naming standards may be returned for correction.\n\nIf you are unsure which documents you need, please let us know.\n\nThank you for your assistance."
        );
        Assert(
            groupHtml.Contains(highlight + "IMPORTANT — REQUIRED FILE NAMES</span>")
                && groupHtml.Contains(highlight + "Format: Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf</span>")
                && groupHtml.Contains(highlight + "Format: Last_First_(ORG)_DoD_Cyber_Cert_DDMMMYYYY.pdf</span>")
                && groupHtml.Contains(highlight + "Files that do not follow these naming standards")
                && groupHtml.Contains("<br>User Agreement<br>")
                && groupHtml.Contains("<br>Example: Brown_Jacob_(LM)_User_Agreement_26AUG2026.pdf<br>")
                && groupHtml.Contains("<br>If you are unsure which documents you need, please let us know.<br>")
                && groupHtml.Contains("<br>Thank you for your assistance.<br>"),
            "A message about several documents should highlight only the heading, each Format line and the rejection warning, and never the closing paragraphs."
        );
        string noticeHtml = TrackerContext.OutlookHtmlBody(
            "Sir/Ma'am,\n\nIMPORTANT — REQUIRED FILE NAMES\n\nUser Agreement\nFormat: Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf\nExample: Brown_Jacob_(LM)_User_Agreement_26AUG2026.pdf\n\nFor security, this message will never ask for a password.\n\nThank you for your assistance."
        );
        Assert(
            noticeHtml.Contains(highlight + "Format: Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf</span>")
                && noticeHtml.Contains("<br>For security, this message will never ask for a password.<br>")
                && noticeHtml.Contains("<br>Thank you for your assistance.<br>"),
            "An Organization Notice without a rejection warning should stop highlighting at its closing paragraphs."
        );
        string signedOutlookHtml = TrackerContext.OutlookHtmlWithSignature(
            outlookHtml,
            "<html><body><p>Configured Operator Signature</p></body></html>"
        );
        Assert(
            signedOutlookHtml.Contains("Configured Operator Signature")
                && signedOutlookHtml.IndexOf("Configured Operator Signature", StringComparison.Ordinal)
                    < signedOutlookHtml.IndexOf("</body>", StringComparison.OrdinalIgnoreCase),
            "Outlook drafts should retain the operator's configured signature inside the message body."
        );
        string emlAttachment = Path.Combine(root, "fallback-template.pdf");
        File.WriteAllBytes(emlAttachment, PdfBytes());
        string eml = Encoding.UTF8.GetString(
            OutlookDraftFallback.BuildEml(
                "recipient@example.test",
                new string[0],
                "Required Evidence",
                outlookHtml,
                new[] { emlAttachment }
            )
        );
        Assert(
            eml.Contains("To: recipient@example.test")
                && eml.Contains("Subject: Required Evidence")
                && eml.Contains("Content-Disposition: attachment")
                && eml.Contains("fallback-template.pdf"),
            "The no-install launcher should create a bounded EML draft with the requested attachment when classic Outlook is unavailable."
        );
        string multiEml = Encoding.UTF8.GetString(
            OutlookDraftFallback.BuildEml(
                "isso@example.test; issm@example.test",
                new string[0],
                "Compliance Snapshot",
                outlookHtml,
                new string[0]
            )
        );
        Assert(
            multiEml.Contains("To: isso@example.test, issm@example.test"),
            "An organization draft with several contacts should list every To address in the EML fallback."
        );
        bool rejectedEmlHeader = false,
            rejectedMissingAttachment = false;
        try
        {
            OutlookDraftFallback.BuildEml(
                "recipient@example.test",
                new string[0],
                "Injected\r\nBcc: attacker@example.test",
                outlookHtml,
                new string[0]
            );
        }
        catch (InvalidDataException)
        {
            rejectedEmlHeader = true;
        }
        try
        {
            OutlookDraftFallback.BuildEml(
                "recipient@example.test",
                new string[0],
                "Required Evidence",
                outlookHtml,
                new[] { Path.Combine(root, "missing.pdf") }
            );
        }
        catch (FileNotFoundException)
        {
            rejectedMissingAttachment = true;
        }
        Assert(
            rejectedEmlHeader && rejectedMissingAttachment,
            "The EML fallback must reject header injection and missing attachments rather than opening a malformed draft."
        );
        RunIndividualEmailCc();
        RunSaarRequestValidation();
        RunOrganizationNoticePolicyValidation();
        RunTrainingCompletionValidation();
        RunUserAccountStatusValidation();
        object storageRootGate = typeof(PortableStorage)
            .GetMethod("RootLock", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(storage, new object[] { "mapping-key" });
        var rootGateHeld = new ManualResetEvent(false);
        var releaseRootGate = new ManualResetEvent(false);
        var rootGateThread = new Thread(
            new ThreadStart(
                delegate
                {
                    lock (storageRootGate)
                    {
                        rootGateHeld.Set();
                        releaseRootGate.WaitOne();
                    }
                }
            )
        );
        rootGateThread.Start();
        rootGateHeld.WaitOne();
        bool renewed = false;
        var renewDone = new ManualResetEvent(false);
        var renewThread = new Thread(
            new ThreadStart(
                delegate
                {
                    renewed = storage.RenewLease("mapping-key", "session-1");
                    renewDone.Set();
                }
            )
        );
        renewThread.Start();
        bool renewedWhileRootHeld = renewDone.WaitOne(1000);
        releaseRootGate.Set();
        rootGateThread.Join();
        renewThread.Join();
        Assert(renewedWhileRootHeld && renewed, "Lease renewal must not wait behind a long root storage operation.");
        Assert(!storage.AcquireLease("mapping-key", "session-2"), "A concurrent lease should be rejected.");
        Assert(
            !competingStorage.AcquireLease("mapping-key", "session-2"),
            "A second launcher should be blocked by the exclusive file lock."
        );
        storage.ReleaseLease("mapping-key", "session-1");
        Assert(
            competingStorage.AcquireLease("mapping-key", "session-2"),
            "A released exclusive lock should be available to another launcher."
        );
        string secondFence = File.ReadAllText(leaseFencePath, Encoding.UTF8);
        Assert(
            secondFence.Contains("\"generation\":2")
                && secondFence.Contains("\"sessionId\":\"session-2\"")
                && !storage.OwnsLease("mapping-key", "session-1"),
            "A newer editor must advance the fencing generation and invalidate the stale session even if stale in-memory state remains."
        );
        competingStorage.ReleaseLease("mapping-key", "session-2");
        Assert(
            storage.AcquireLease("mapping-key", "session-3"),
            "The original launcher should be able to reacquire the lock."
        );
        storage.ExpireLeases(TimeSpan.Zero);
        Assert(
            competingStorage.AcquireLease("mapping-key", "session-4"),
            "An expired exclusive lock should be recoverable without deleting its lock file."
        );
        competingStorage.ReleaseLease("mapping-key", "session-4");

        MethodInfo mergeWorkspace = typeof(PortableStorage).GetMethod(
            "MergeLocalWorkspaceDatabase",
            BindingFlags.Instance | BindingFlags.NonPublic
        );
        Dictionary<string, object> mergeBase =
                (Dictionary<string, object>)Json.DeserializeObject(Database("base@example.mil")),
            mergeLocal = (Dictionary<string, object>)Json.DeserializeObject(Database("local@example.mil")),
            mergeShared = (Dictionary<string, object>)Json.DeserializeObject(Database("base@example.mil"));
        ((Dictionary<string, object>)((object[])mergeShared["systems"])[0])["name"] = "Shared System Name";
        Dictionary<string, object> mergedWorkspace =
                (Dictionary<string, object>)
                    mergeWorkspace.Invoke(storage, new object[] { mergeBase, mergeLocal, mergeShared, null }),
            mergedSystem = (Dictionary<string, object>)((object[])mergedWorkspace["systems"])[0],
            mergedUser = (Dictionary<string, object>)((object[])mergedWorkspace["users"])[0];
        Assert(
            Convert.ToString(mergedSystem["name"]) == "Shared System Name"
                && Convert.ToString(mergedUser["email"]) == "local@example.mil",
            "Sequential Full Access editors must preserve non-conflicting local and shared record changes when rebasing onto the latest master."
        );
        Dictionary<string, object> conflictBase =
                (Dictionary<string, object>)Json.DeserializeObject(Database("base@example.mil")),
            conflictLocal = (Dictionary<string, object>)Json.DeserializeObject(Database("local@example.mil")),
            conflictShared = (Dictionary<string, object>)Json.DeserializeObject(Database("shared@example.mil"));
        bool mergeConflictRejected = false;
        try
        {
            mergeWorkspace.Invoke(storage, new object[] { conflictBase, conflictLocal, conflictShared, null });
        }
        catch (TargetInvocationException error)
        {
            mergeConflictRejected = error.InnerException is InvalidDataException;
        }
        Assert(
            mergeConflictRejected,
            "Two editors changing the same record differently must fail closed for operator reconciliation instead of silently overwriting either record."
        );
        Func<string, bool, Dictionary<string, object>> historyEntry = (day, compliant) =>
            new Dictionary<string, object> { { "on", day }, { "compliant", compliant } };
        Dictionary<string, object> historyBase =
                (Dictionary<string, object>)Json.DeserializeObject(Database("base@example.mil")),
            historyLocal = (Dictionary<string, object>)Json.DeserializeObject(Database("base@example.mil")),
            historyShared = (Dictionary<string, object>)Json.DeserializeObject(Database("shared@example.mil"));
        ((Dictionary<string, object>)((object[])historyLocal["users"])[0])["complianceLog"] = new object[]
        {
            historyEntry("2026-11-01", false),
            historyEntry("2026-11-20", true),
        };
        ((Dictionary<string, object>)((object[])historyShared["users"])[0])["complianceLog"] = new object[]
        {
            historyEntry("2026-11-10", true),
            historyEntry("2026-11-20", false),
        };
        Dictionary<string, object> historyMergedUser =
            (Dictionary<string, object>)
                (
                    (object[])
                        (
                            (Dictionary<string, object>)
                                mergeWorkspace.Invoke(
                                    storage,
                                    new object[] { historyBase, historyLocal, historyShared, null }
                                )
                        )["users"]
                )[0];
        object[] historyMergedLog = (object[])historyMergedUser["complianceLog"];
        Assert(
            Convert.ToString(historyMergedUser["email"]) == "shared@example.mil"
                && historyMergedLog.Length == 3
                && String.Join(
                    ",",
                    historyMergedLog.Select(item =>
                        Convert.ToString(((Dictionary<string, object>)item)["on"])
                        + "="
                        + Convert.ToString(((Dictionary<string, object>)item)["compliant"])
                    )
                ) == "2026-11-01=False,2026-11-10=True,2026-11-20=False",
            "Compliance history recorded on two computers must never be a merge conflict: the record edit is kept, both histories are combined in date order, and the shared master wins a shared day."
        );
        Func<object[], bool> historyRejected = log =>
        {
            try
            {
                PortableStorage.ValidateUserComplianceLog(new Dictionary<string, object> { { "complianceLog", log } });
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        };
        Assert(
            !historyRejected(new object[] { historyEntry("2026-11-01", false), historyEntry("2026-11-20", true) })
                && historyRejected(new object[] { historyEntry("2026-11-20", true), historyEntry("2026-11-01", false) })
                && historyRejected(new object[] { historyEntry("2026-02-30", true) })
                && historyRejected(
                    new object[]
                    {
                        new Dictionary<string, object> { { "on", "2026-11-01" }, { "compliant", "yes" } },
                    }
                )
                && historyRejected(
                    new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "on", "2026-11-01" },
                            { "compliant", true },
                            { "note", "x" },
                        },
                    }
                )
                && historyRejected(
                    Enumerable
                        .Range(0, PortableStorage.ComplianceLogLimit + 1)
                        .Select(index =>
                            (object)historyEntry(
                                new DateTime(2020, 1, 1)
                                    .AddDays(index)
                                    .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                index % 2 == 0
                            )
                        )
                        .ToArray()
                ),
            "A user's compliance history must hold only real, strictly increasing days with a true or false state, within its size limit."
        );

        File.Delete(manifestChecksumPath);
        string verification = storage.VerifyLatest("mapping-key", "system-1");
        Assert(
            verification.Contains("\"healthy\":true")
                && verification.Contains("\"checksumInitialized\":true")
                && verification.Contains("\"manifest\":")
                && File.Exists(manifestChecksumPath),
            "Startup verification should establish a legacy live-database checksum only when the verified backup matches and return the already verified logical database without a second shared read."
        );
        string backupDirectoryForRecovery = Path.Combine(root, "System", "backup"),
            validBackupForRecovery = Directory
                .EnumerateFiles(backupDirectoryForRecovery, "user-tracker-*.json.gz")
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
                .First(),
            interruptedBackup = Path.Combine(
                backupDirectoryForRecovery,
                "user-tracker-9999-12-31T23-59-59-9999999Z.json.gz"
            );
        File.Copy(validBackupForRecovery, interruptedBackup, true);
        string recoveredVerification = storage.VerifyLatest("mapping-key", "system-1");
        Assert(
            recoveredVerification.Contains("\"healthy\":true")
                && recoveredVerification.Contains("\"skippedBackupCount\":1")
                && recoveredVerification.Contains("newest valid verified backup"),
            "An interrupted newest backup without a SHA-256 sidecar must be skipped in favor of the newest valid verified backup instead of locking the operator out."
        );
        File.Delete(interruptedBackup);
        var startupWall = System.Diagnostics.Stopwatch.StartNew();
        string startupVerification = storage.VerifyLatest("mapping-key", "system-1", true);
        long startupWallMilliseconds = startupWall.ElapsedMilliseconds;
        System.Text.RegularExpressions.Match startupStages = System.Text.RegularExpressions.Regex.Match(
            startupVerification,
            "\"stageMilliseconds\":\\{\"records\":(\\d+),\"audit\":(\\d+),\"backup\":(\\d+),\"localCopy\":(\\d+)\\}"
        );
        Assert(
            startupStages.Success
                && Enumerable
                    .Range(1, 4)
                    .Sum(group => Int64.Parse(startupStages.Groups[group].Value, CultureInfo.InvariantCulture))
                    <= startupWallMilliseconds,
            "The four stage times of a start-up check together are no longer than the check itself."
        );
        Assert(
            startupVerification.Contains("\"healthy\":true")
                && startupVerification.Contains("\"auditVerification\":\"verified-checkpoint\"")
                && System.Text.RegularExpressions.Regex.IsMatch(
                    startupVerification,
                    "\"stageMilliseconds\":\\{\"records\":\\d+,\"audit\":\\d+,\"backup\":\\d+,\"localCopy\":\\d+\\}"
                )
                && storage.VerifyLatest("mapping-key", "system-1").Contains("\"auditVerification\":\"full-chain\""),
            "Startup should reuse the recently fully verified, Windows-user-protected audit checkpoint while explicit verification still checks the whole chain."
        );
        byte[] intactAuditBytes = File.ReadAllBytes(auditPath);
        File.AppendAllText(auditPath, "tampered\n");
        bool startupRejectedTamperedAudit = false;
        try
        {
            storage.VerifyLatest("mapping-key", "system-1", true);
        }
        catch (InvalidDataException)
        {
            startupRejectedTamperedAudit = true;
        }
        Assert(
            startupRejectedTamperedAudit,
            "A changed audit file no longer matches the checkpoint, so startup must verify the whole chain and reject the tampering."
        );
        File.WriteAllBytes(auditPath, intactAuditBytes);
        Assert(
            storage.VerifyLatest("mapping-key", "system-1", true).Contains("\"auditVerification\":\"full-chain\""),
            "After an audit file changes, startup verifies the whole chain once and records a new checkpoint."
        );
        Assert(
            storage
                .VerifyLatest("mapping-key", "system-1", true)
                .Contains("\"auditVerification\":\"verified-checkpoint\""),
            "The start-up check after that complete one uses the checkpoint it recorded."
        );
        byte[] verifiedManifestBytes = File.ReadAllBytes(manifestPathForLockTest),
            verifiedChecksumBytes = File.ReadAllBytes(manifestChecksumPath);
        File.AppendAllText(manifestPathForLockTest, "tampered");
        bool rejectedTamperedManifest = false;
        try
        {
            storage.ReadManifest("mapping-key");
        }
        catch (InvalidDataException)
        {
            rejectedTamperedManifest = true;
        }
        Assert(
            rejectedTamperedManifest,
            "A live database changed without a matching checksum must be rejected before it is read."
        );
        File.WriteAllBytes(manifestPathForLockTest, verifiedManifestBytes);
        File.WriteAllBytes(manifestChecksumPath, verifiedChecksumBytes);
        Dictionary<string, object> currentCatalog =
            (Dictionary<string, object>)
                Json.DeserializeObject(File.ReadAllText(manifestPathForLockTest, Encoding.UTF8));
        Dictionary<string, object> currentShardReference =
            (Dictionary<string, object>)((object[])currentCatalog["userShards"])[0];
        string currentShardPath = Path.Combine(
            root,
            "System",
            Convert
                .ToString(currentShardReference["file"], CultureInfo.InvariantCulture)
                .Replace('/', Path.DirectorySeparatorChar)
        );
        byte[] currentShardBytes = File.ReadAllBytes(currentShardPath);
        File.AppendAllText(currentShardPath, "tampered");
        bool rejectedTamperedShard = false;
        try
        {
            storage.VerifyLatest("mapping-key", "system-1");
        }
        catch (InvalidDataException)
        {
            rejectedTamperedShard = true;
        }
        Assert(
            rejectedTamperedShard,
            "A modified organization shard must fail full storage verification even when the protected local read cache is fresh."
        );
        File.WriteAllBytes(currentShardPath, currentShardBytes);
        object[] items = (object[])Json.DeserializeObject(storage.ListBackups("mapping-key", "system-1"));
        string latest = Convert.ToString(((Dictionary<string, object>)items[0])["filename"]);
        File.AppendAllText(Path.Combine(root, "System", "backup", latest), "tampered");
        object[] tampered = (object[])Json.DeserializeObject(storage.ListBackups("mapping-key", "system-1"));
        Assert(
            !Convert.ToBoolean(((Dictionary<string, object>)tampered[0])["valid"]),
            "A modified snapshot should fail integrity verification."
        );
        storage.FinalizeMappedBackups();
        Assert(
            storage.VerifyLatest("mapping-key", "system-1").Contains("\"healthy\":true"),
            "Finalization should create a new valid snapshot when the latest is damaged."
        );

        firstAudit["action"] = "ALTERED ACTION";
        auditLines[0] = Json.Serialize(firstAudit);
        File.WriteAllLines(auditPath, auditLines, new UTF8Encoding(false));
        bool rejectedTamperedAudit = false,
            rejectedAppendAfterTamper = false;
        try
        {
            storage.VerifyAuditLogs("mapping-key");
        }
        catch (InvalidDataException)
        {
            rejectedTamperedAudit = true;
        }
        try
        {
            storage.AppendAudit("mapping-key", "SHOULD NOT APPEND");
        }
        catch (InvalidDataException)
        {
            rejectedAppendAfterTamper = true;
        }
        Assert(rejectedTamperedAudit, "Changing an earlier audit action should break verification.");
        Assert(rejectedAppendAfterTamper, "The launcher should refuse to extend a tampered audit chain.");
        storage.Dispose();
        competingStorage.Dispose();
        RunLauncherE2E(Path.GetDirectoryName(root));
        RunLocalFirstShareTouches(Path.GetDirectoryName(root));
        RunCommitQueueFiles(Path.GetDirectoryName(root));

        Console.WriteLine("Portable storage integration tests passed.");
        return 0;
    }

    // A recorded PDF whose local file no longer matches its record must not block the
    // whole Commit: that artifact is left as recorded, the changed file stays local and
    // unpublished, and the rest of the Commit publishes.
    private static void RunChangedRecordedEvidenceCommit(string parent)
    {
        byte[] recordedBytes = PdfBytes(),
            changedBytes = Encoding.ASCII.GetBytes(
                "%PDF-1.4\n% replaced copy\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<<>>\n%%EOF\n"
            );
        const string changedName = "Test_User_(GOV)_DoD_Cyber_Cert_26MAR2026.pdf",
            otherName = "Test_User_(GOV)_Priv_User_Training_26MAR2026.pdf",
            changedPath = "Organizations/GOV/GOV DoD Cyber Cert/" + changedName,
            otherPath = "Organizations/GOV/GOV Privileged User Training/" + otherName;
        string warning = PortableStorage.ChangedRecordedEvidenceWarning("GOV", changedName);

        // (A) A recorded loose PDF whose bytes were replaced with a different valid PDF.
        string shared;
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-a", out shared))
        {
            string organizationRoot = Path.Combine(storage.LocalWorkspacePath("changed-a"), "Organizations", "GOV"),
                changedLocal = Path.Combine(organizationRoot, changedName);
            File.WriteAllBytes(changedLocal, changedBytes);
            File.WriteAllBytes(Path.Combine(organizationRoot, otherName), recordedBytes);
            byte[] request = ChangedEvidenceRequest(
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", changedName },
                    { "path", changedPath },
                    { "sha256", Sha256(recordedBytes) },
                },
                new Dictionary<string, object>
                {
                    { "kind", "Privileged User Training" },
                    { "filename", otherName },
                    { "path", otherPath },
                    { "sha256", Sha256(recordedBytes) },
                }
            );
            // Later Commits with no local file activity in between must still check the
            // file and repeat the warning until the file or the record is fixed.
            for (int commit = 0; commit < 4; commit++)
            {
                if (commit >= 2)
                    Thread.Sleep(1500);
                var result =
                    (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("changed-a", request));
                object[] artifacts = (object[])
                    (
                        (Dictionary<string, object>)
                            ((object[])((Dictionary<string, object>)result["manifest"])["users"])[0]
                    )["artifacts"];
                var changed = (Dictionary<string, object>)artifacts[0];
                var other = (Dictionary<string, object>)artifacts[1];
                string[] warnings = ((object[])result["completionErrors"])
                    .Select(item => Convert.ToString(item))
                    .ToArray();
                Assert(
                    Convert.ToString(changed["filename"]) == changedName
                        && Convert.ToString(changed["path"]) == changedPath
                        && Convert.ToString(changed["sha256"]) == Sha256(recordedBytes),
                    "A recorded artifact whose local file changed must keep its recorded filename, path and SHA-256."
                );
                Assert(
                    warnings.Count(item => item == warning) == 1
                        && warnings[0] == warning
                        && !Convert.ToBoolean(result["evidenceFastPath"]),
                    "Each Commit must check the changed file and return its warning first, exactly once; got: "
                        + String.Join(" | ", warnings)
                );
                Assert(
                    File.Exists(changedLocal)
                        && File.ReadAllBytes(changedLocal).SequenceEqual(changedBytes)
                        && !File.Exists(changedLocal + ".zip"),
                    "The changed local file must stay in the local copy untouched and uncompressed."
                );
                Assert(
                    !ShareHoldsPdf(shared, changedBytes)
                        && !Directory
                            .EnumerateFiles(
                                Path.Combine(shared, "Organizations"),
                                changedName + "*",
                                SearchOption.AllDirectories
                            )
                            .Any(),
                    "No file whose content differs from its record may reach the system folder."
                );
                if (commit == 0)
                    Assert(
                        Convert.ToInt32(result["publishedFiles"]) == 1
                            && Convert.ToString(other["filename"]) == otherName + ".zip"
                            && File.Exists(
                                Path.Combine(
                                    shared,
                                    Convert.ToString(other["path"]).Replace('/', Path.DirectorySeparatorChar)
                                )
                            ),
                        "The rest of the Commit must publish when one recorded file changed locally."
                    );
                request = ChangedEvidenceRequest(changed, other);
            }
            string sharedManifest = storage.ReadManifest("changed-a");
            Assert(
                sharedManifest.Contains(changedName) && sharedManifest.Contains(Sha256(recordedBytes)),
                "The shared records must keep the original reference for the skipped file."
            );
            var status =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.WorkspaceStatus(
                            "changed-a",
                            Encoding.UTF8.GetBytes("{\"stateHash\":\"" + Sha256(recordedBytes) + "\"}")
                        )
                    );
            string audit = storage.ReadAuditLogs("changed-a");
            Assert(
                Convert.ToBoolean(status["evidenceWorkPending"])
                    && !Convert.ToBoolean(status["noChanges"])
                    && audit.Contains("COMMIT EVIDENCE LEFT AS RECORDED: " + changedName + " (GOV)"),
                "A skipped changed file must keep evidence work pending and be written to the audit log by the launcher."
            );
            // Once the changed file is gone, the next Commit has nothing to skip and the fast path returns.
            File.Delete(changedLocal);
            var cleared =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("changed-a", request));
            Assert(
                !((object[])cleared["completionErrors"]).Any(item => Convert.ToString(item) == warning)
                    && !File.Exists(
                        Path.Combine(storage.LocalWorkspacePath("changed-a"), "System", "workspace-changed-evidence.v1")
                    ),
                "When the changed file is gone, the warning must stop and the pending marker must be removed."
            );
        }

        // (B) Dormant: the record had no local file, then a different same-named PDF appeared.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-b", out shared))
        {
            string workspace = storage.LocalWorkspacePath("changed-b"),
                changedLocal = Path.Combine(workspace, "Organizations", "GOV", changedName);
            byte[] request = ChangedEvidenceRequest(
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", changedName },
                    { "path", changedPath },
                    { "sha256", Sha256(recordedBytes) },
                }
            );
            var dormant =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("changed-b", request));
            Assert(
                !((object[])dormant["completionErrors"]).Any(),
                "A recorded PDF with no local file must commit without a warning."
            );
            File.WriteAllBytes(changedLocal, changedBytes);
            WriteReviewFlag(Path.Combine(workspace, "System", "workspace-review-required.flag"));
            var result =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("changed-b", request));
            var changed =
                (Dictionary<string, object>)
                    (
                        (object[])
                            (
                                (Dictionary<string, object>)
                                    ((object[])((Dictionary<string, object>)result["manifest"])["users"])[0]
                            )["artifacts"]
                    )[0];
            Assert(
                !Convert.ToBoolean(result["evidenceFastPath"])
                    && ((object[])result["completionErrors"]).Count(item => Convert.ToString(item) == warning) == 1
                    && Convert.ToString(changed["filename"]) == changedName
                    && Convert.ToString(changed["sha256"]) == Sha256(recordedBytes)
                    && File.ReadAllBytes(changedLocal).SequenceEqual(changedBytes)
                    && !ShareHoldsPdf(shared, changedBytes),
                "A different same-named PDF that appears later must be left local with a warning instead of blocking every Commit."
            );
            // Sync review "Changed since recorded": once the operator records the new version, its
            // SHA-256 replaces the old one and the next Commit publishes it without the warning.
            string marker = Path.Combine(workspace, "System", "workspace-changed-evidence.v1");
            Assert(File.Exists(marker), "A changed file left local must leave the pending marker.");
            var rerecorded =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "changed-b",
                            ChangedEvidenceRequest(
                                new Dictionary<string, object>
                                {
                                    { "kind", "DoD Cyber Cert" },
                                    { "filename", changedName },
                                    { "path", changedPath },
                                    { "sha256", Sha256(changedBytes) },
                                }
                            )
                        )
                    );
            Assert(
                !((object[])rerecorded["completionErrors"]).Any(item => Convert.ToString(item) == warning)
                    && Convert.ToInt32(rerecorded["publishedFiles"]) == 1
                    && ShareHoldsPdf(shared, changedBytes)
                    && !File.Exists(marker),
                "After the changed version is recorded, Commit must publish it, stop the warning and remove the pending marker."
            );
        }
        // (B2) Dormant, but the different same-named PDF was placed by hand in the record's
        // document-type folder instead of the organization root. Commit must still check it.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-b2", out shared))
        {
            string workspace = storage.LocalWorkspacePath("changed-b2"),
                changedLocal = Path.Combine(workspace, changedPath.Replace('/', Path.DirectorySeparatorChar)),
                marker = Path.Combine(workspace, "System", "workspace-changed-evidence.v1");
            byte[] request = ChangedEvidenceRequest(
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", changedName },
                    { "path", changedPath },
                    { "sha256", Sha256(recordedBytes) },
                }
            );
            var dormant =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("changed-b2", request));
            Assert(
                !((object[])dormant["completionErrors"]).Any(),
                "A recorded PDF with no local file must commit without a warning."
            );
            Directory.CreateDirectory(Path.GetDirectoryName(changedLocal));
            File.WriteAllBytes(changedLocal, changedBytes);
            WriteReviewFlag(Path.Combine(workspace, "System", "workspace-review-required.flag"));
            // The second Commit has no local file activity in between; the marker keeps it checking.
            for (int commit = 0; commit < 2; commit++)
            {
                var result =
                    (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("changed-b2", request));
                Dictionary<string, object> changed = ChangedEvidenceArtifact(result, 0);
                Assert(
                    !Convert.ToBoolean(result["evidenceFastPath"])
                        && ((object[])result["completionErrors"]).Count(item => Convert.ToString(item) == warning) == 1
                        && Convert.ToString(changed["filename"]) == changedName
                        && Convert.ToString(changed["sha256"]) == Sha256(recordedBytes)
                        && File.ReadAllBytes(changedLocal).SequenceEqual(changedBytes)
                        && !File.Exists(changedLocal + ".zip")
                        && File.Exists(marker)
                        && !ShareHoldsPdf(shared, changedBytes),
                    "A different same-named PDF placed by hand in a document-type folder must be checked, left local and warned about on every Commit; commit "
                        + commit
                );
            }
            string audit = storage.ReadAuditLogs("changed-b2");
            Assert(
                audit.Contains("COMMIT EVIDENCE LEFT AS RECORDED: " + changedName + " (GOV)"),
                "The launcher must audit a hand-placed changed file in a document-type folder."
            );
        }

        // (B3) A hand-placed copy with the recorded SHA-256 in the record's document-type folder
        // is published, as it is from the organization root. Afterwards a local .pdf.zip of a
        // recorded artifact in that folder keeps the evidence fast path.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-b3", out shared))
        {
            string workspace = storage.LocalWorkspacePath("changed-b3"),
                matchingLocal = Path.Combine(workspace, changedPath.Replace('/', Path.DirectorySeparatorChar)),
                reviewFlag = Path.Combine(workspace, "System", "workspace-review-required.flag");
            // A second dormant .pdf record keeps the document-type folder scan active for the control.
            var dormantOther = new Dictionary<string, object>
            {
                { "kind", "Privileged User Training" },
                { "filename", otherName },
                { "path", otherPath },
                { "sha256", Sha256(changedBytes) },
            };
            byte[] request = ChangedEvidenceRequest(
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", changedName },
                    { "path", changedPath },
                    { "sha256", Sha256(recordedBytes) },
                },
                dormantOther
            );
            storage.PublishWorkspace("changed-b3", request);
            Directory.CreateDirectory(Path.GetDirectoryName(matchingLocal));
            File.WriteAllBytes(matchingLocal, recordedBytes);
            WriteReviewFlag(reviewFlag);
            var result =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("changed-b3", request));
            Dictionary<string, object> published = ChangedEvidenceArtifact(result, 0);
            Assert(
                !Convert.ToBoolean(result["evidenceFastPath"])
                    && Convert.ToInt32(result["publishedFiles"]) == 1
                    && Convert.ToString(published["filename"]) == changedName + ".zip"
                    && ShareHoldsPdf(shared, recordedBytes)
                    && !((object[])result["completionErrors"]).Any(item => Convert.ToString(item) == warning),
                "A hand-placed file matching the recorded SHA-256 in a document-type folder must be published as from the organization root."
            );
            File.WriteAllBytes(matchingLocal + ".zip", EvidenceZip(changedName, recordedBytes));
            WriteReviewFlag(reviewFlag);
            var control =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "changed-b3",
                            ChangedEvidenceRequest(published, ChangedEvidenceArtifact(result, 1))
                        )
                    );
            Assert(
                Convert.ToBoolean(control["evidenceFastPath"]) && !((object[])control["completionErrors"]).Any(),
                "A published local .pdf.zip in a document-type folder must keep the evidence fast path."
            );
        }

        // (B4) The document-type folder scan stays narrow: same-named files in Complete and
        // Rework folders, and a same-named file for a .pdf record without a SHA-256, keep the
        // evidence fast path.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-b4", out shared))
        {
            string workspace = storage.LocalWorkspacePath("changed-b4"),
                organizationRoot = Path.Combine(workspace, "Organizations", "GOV"),
                completeFolder = Path.Combine(organizationRoot, "GOV Complete"),
                reworkFolder = Path.Combine(organizationRoot, "GOV Rework"),
                unhashedLocal = Path.Combine(workspace, otherPath.Replace('/', Path.DirectorySeparatorChar));
            byte[] request = ChangedEvidenceRequest(
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", changedName },
                    { "path", changedPath },
                    { "sha256", Sha256(recordedBytes) },
                },
                new Dictionary<string, object>
                {
                    { "kind", "Privileged User Training" },
                    { "filename", otherName },
                    { "path", otherPath },
                }
            );
            storage.PublishWorkspace("changed-b4", request);
            Directory.CreateDirectory(completeFolder);
            Directory.CreateDirectory(reworkFolder);
            Directory.CreateDirectory(Path.GetDirectoryName(unhashedLocal));
            File.WriteAllBytes(Path.Combine(completeFolder, changedName), changedBytes);
            File.WriteAllBytes(Path.Combine(reworkFolder, changedName), changedBytes);
            File.WriteAllBytes(unhashedLocal, changedBytes);
            // The folder watcher may be writing the same review marker for the new folders.
            for (int attempt = 0; ; attempt++)
                try
                {
                    WriteReviewFlag(Path.Combine(workspace, "System", "workspace-review-required.flag"));
                    break;
                }
                catch (IOException)
                {
                    if (attempt >= 20)
                        throw;
                    Thread.Sleep(50);
                }
            var result =
                (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace("changed-b4", request));
            Assert(
                Convert.ToBoolean(result["evidenceFastPath"]) && !((object[])result["completionErrors"]).Any(),
                "Same-named files in Complete or Rework folders, or for a recorded .pdf without a SHA-256, must keep the evidence fast path."
            );
        }

        // (C) Two same-named files, one matching the record: the matching one publishes as before.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-c", out shared))
        {
            string organizationRoot = Path.Combine(storage.LocalWorkspacePath("changed-c"), "Organizations", "GOV"),
                incoming = Path.Combine(organizationRoot, "GOV Incoming"),
                changedLocal = Path.Combine(organizationRoot, changedName);
            Directory.CreateDirectory(incoming);
            File.WriteAllBytes(changedLocal, changedBytes);
            File.WriteAllBytes(Path.Combine(incoming, changedName), recordedBytes);
            var result =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "changed-c",
                            ChangedEvidenceRequest(
                                new Dictionary<string, object>
                                {
                                    { "kind", "DoD Cyber Cert" },
                                    { "filename", changedName },
                                    { "path", changedPath },
                                    { "sha256", Sha256(recordedBytes) },
                                }
                            )
                        )
                    );
            var published =
                (Dictionary<string, object>)
                    (
                        (object[])
                            (
                                (Dictionary<string, object>)
                                    ((object[])((Dictionary<string, object>)result["manifest"])["users"])[0]
                            )["artifacts"]
                    )[0];
            Assert(
                Convert.ToInt32(result["publishedFiles"]) == 1
                    && Convert.ToString(published["filename"]) == changedName + ".zip"
                    && ShareHoldsPdf(shared, recordedBytes)
                    && !ShareHoldsPdf(shared, changedBytes)
                    && File.ReadAllBytes(changedLocal).SequenceEqual(changedBytes)
                    && !((object[])result["completionErrors"]).Any(item => Convert.ToString(item) == warning),
                "When one of two same-named files matches the record, that file must publish as before."
            );
        }

        // (E) The recorded version was already published as a ZIP (local receipt), then a
        // different same-named PDF appeared. The stale reference is pointed at the published
        // copy of the recorded version; the changed file stays local and unpublished.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-e", out shared))
        {
            string workspace = storage.LocalWorkspacePath("changed-e"),
                changedLocal = Path.Combine(workspace, "Organizations", "GOV", changedName);
            File.WriteAllBytes(changedLocal, recordedBytes);
            Func<Dictionary<string, object>> stale = () =>
                new Dictionary<string, object>
                {
                    { "kind", "DoD Cyber Cert" },
                    { "filename", changedName },
                    { "path", changedPath },
                    { "sha256", Sha256(recordedBytes) },
                };
            var first =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.PublishWorkspace("changed-e", ChangedEvidenceRequest(stale())));
            Assert(
                Convert.ToString(ChangedEvidenceArtifact(first, 0)["filename"]) == changedName + ".zip"
                    && ShareHoldsPdf(shared, recordedBytes),
                "The receipt scenario needs the recorded version published first."
            );
            File.WriteAllBytes(changedLocal, changedBytes);
            WriteReviewFlag(Path.Combine(workspace, "System", "workspace-review-required.flag"));
            var result =
                (Dictionary<string, object>)
                    Json.DeserializeObject(storage.PublishWorkspace("changed-e", ChangedEvidenceRequest(stale())));
            Dictionary<string, object> reconciled = ChangedEvidenceArtifact(result, 0);
            Assert(
                ((object[])result["completionErrors"]).Count(item => Convert.ToString(item) == warning) == 1
                    && Convert.ToString(reconciled["path"]) == changedPath + ".zip"
                    && File.Exists(
                        Path.Combine(shared, (changedPath + ".zip").Replace('/', Path.DirectorySeparatorChar))
                    )
                    && File.ReadAllBytes(changedLocal).SequenceEqual(changedBytes)
                    && !File.Exists(changedLocal + ".zip")
                    && !ShareHoldsPdf(shared, changedBytes),
                "A stale reference must point at the published recorded version while the changed file stays local, with a warning."
            );
        }

        // (F) A PDF R.A.P.T.O.R. organized (pending map entry at the recorded path) that still
        // matches its own entry but not the user record is left local with a warning.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-f", out shared))
        {
            string workspace = storage.LocalWorkspacePath("changed-f");
            File.WriteAllBytes(Path.Combine(workspace, "Organizations", "GOV", changedName), changedBytes);
            string organized = Convert.ToString(
                (
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            storage.OrganizeEvidence("changed-f", "Organizations/GOV/" + changedName, "DoD Cyber Cert")
                        )
                )["organized"]
            );
            string local = Directory
                .EnumerateFiles(Path.Combine(workspace, "Organizations"), changedName, SearchOption.AllDirectories)
                .Single();
            var result =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "changed-f",
                            ChangedEvidenceRequest(
                                new Dictionary<string, object>
                                {
                                    { "kind", "DoD Cyber Cert" },
                                    { "filename", changedName },
                                    { "path", organized },
                                    { "sha256", Sha256(recordedBytes) },
                                }
                            )
                        )
                    );
            Assert(
                organized == changedPath
                    && ((object[])result["completionErrors"]).Count(item => Convert.ToString(item) == warning) == 1
                    && Convert.ToInt32(result["deferredLocalPdfs"]) >= 1
                    && Convert.ToString(ChangedEvidenceArtifact(result, 0)["sha256"]) == Sha256(recordedBytes)
                    && File.ReadAllBytes(local).SequenceEqual(changedBytes)
                    && !File.Exists(local + ".zip")
                    && !ShareHoldsPdf(shared, changedBytes),
                "An organized PDF that differs from the user record must stay local with a warning; organized "
                    + organized
            );
        }

        // (G) A PDF R.A.P.T.O.R. organized and registered, then changed outside it, is
        // left local and unpublished with a warning; the Commit succeeds (the field case).
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-g", out shared))
        {
            string workspace = storage.LocalWorkspacePath("changed-g");
            File.WriteAllBytes(Path.Combine(workspace, "Organizations", "GOV", changedName), recordedBytes);
            string organized = Convert.ToString(
                (
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            storage.OrganizeEvidence("changed-g", "Organizations/GOV/" + changedName, "DoD Cyber Cert")
                        )
                )["organized"]
            );
            string local = Directory
                .EnumerateFiles(Path.Combine(workspace, "Organizations"), changedName, SearchOption.AllDirectories)
                .Single();
            File.WriteAllBytes(local, changedBytes);
            var result =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "changed-g",
                            ChangedEvidenceRequest(
                                new Dictionary<string, object>
                                {
                                    { "kind", "DoD Cyber Cert" },
                                    { "filename", changedName },
                                    { "path", organized },
                                    { "sha256", Sha256(recordedBytes) },
                                }
                            )
                        )
                    );
            Assert(
                ((object[])result["completionErrors"]).Count(item => Convert.ToString(item) == warning) == 1
                    && Convert.ToInt32(result["deferredLocalPdfs"]) >= 1
                    && Convert.ToString(ChangedEvidenceArtifact(result, 0)["sha256"]) == Sha256(recordedBytes)
                    && File.ReadAllBytes(local).SequenceEqual(changedBytes)
                    && !File.Exists(local + ".zip")
                    && !ShareHoldsPdf(shared, changedBytes),
                "An organized PDF that changed after it was registered must stay local and unpublished, with a warning, without failing the Commit."
            );
        }

        // (H) The changed PDF sits at its recorded path during the one-time recovery scan.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-h", out shared))
        {
            string workspace = storage.LocalWorkspacePath("changed-h"),
                changedLocal = Path.Combine(workspace, changedPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(changedLocal));
            File.WriteAllBytes(changedLocal, changedBytes);
            File.Delete(Path.Combine(workspace, "System", "workspace-evidence-map.v2"));
            var result =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.PublishWorkspace(
                            "changed-h",
                            ChangedEvidenceRequest(
                                new Dictionary<string, object>
                                {
                                    { "kind", "DoD Cyber Cert" },
                                    { "filename", changedName },
                                    { "path", changedPath },
                                    { "sha256", Sha256(recordedBytes) },
                                }
                            )
                        )
                    );
            Assert(
                ((object[])result["completionErrors"]).Count(item => Convert.ToString(item) == warning) == 1
                    && Convert.ToInt32(result["deferredLocalPdfs"]) >= 1
                    && File.ReadAllBytes(changedLocal).SequenceEqual(changedBytes)
                    && !File.Exists(changedLocal + ".zip")
                    && !ShareHoldsPdf(shared, changedBytes),
                "A changed PDF at its recorded path must stay local with a warning during the recovery scan."
            );
        }

        // The warning stays inside the browser's 500-character limit for the longest inputs.
        Assert(
            PortableStorage.ChangedRecordedEvidenceWarning(new string('O', 80), new string('F', 496) + ".pdf").Length
                < 500,
            "The changed-file warning must stay under 500 characters."
        );

        // (D) A ZIP that R.A.P.T.O.R. staged and recorded, then changed, still fails the Commit.
        using (PortableStorage storage = ChangedEvidenceStorage(parent, "changed-d", out shared))
        {
            string zipName = otherName + ".zip",
                zipLocal = Path.Combine(storage.LocalWorkspacePath("changed-d"), "Organizations", "GOV", zipName);
            byte[] zipBytes = EvidenceZip(otherName, recordedBytes);
            File.WriteAllBytes(zipLocal, zipBytes);
            var organized =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.OrganizeEvidence(
                            "changed-d",
                            "Organizations/GOV/" + zipName,
                            "Privileged User Training"
                        )
                    );
            File.WriteAllBytes(zipLocal, EvidenceZip(otherName, changedBytes));
            string failure = null;
            try
            {
                storage.PublishWorkspace(
                    "changed-d",
                    ChangedEvidenceRequest(
                        new Dictionary<string, object>
                        {
                            { "kind", "Privileged User Training" },
                            { "filename", zipName },
                            { "path", organized["organized"] },
                            { "sha256", Sha256(zipBytes) },
                        }
                    )
                );
            }
            catch (InvalidDataException error)
            {
                failure = error.Message;
            }
            Assert(
                failure != null
                    && failure.StartsWith(
                        "A locally prepared evidence file changed before Commit",
                        StringComparison.Ordinal
                    )
                    && !ShareHoldsPdf(shared, changedBytes)
                    && File.Exists(zipLocal),
                "A locally prepared ZIP that changed after staging must still fail the Commit; got: " + failure
            );
        }
    }

    // A same-named PDF re-submitted after its first copy was committed (the Complete transfer
    // left a '<canonical>.zip' receipt pointing into '<Org> Complete') must be compressed.
    private static void RunResubmittedCompletedEvidence(string parent)
    {
        const string name = "Doe_Jane_(GOV)_DoD_Cyber_Cert_01JAN2026.pdf";
        byte[] first = Encoding.ASCII.GetBytes(
                "%PDF-1.4\n% first submission\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
            ),
            second = Encoding.ASCII.GetBytes(
                "%PDF-1.4\n% second submission\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
            );
        foreach (bool completeZipPresent in new[] { true, false })
        {
            string systemId = completeZipPresent ? "recompress-a" : "recompress-b",
                shared;
            using (PortableStorage storage = ChangedEvidenceStorage(parent, systemId, out shared))
            {
                string organizationRoot = Path.Combine(storage.LocalWorkspacePath(systemId), "Organizations", "GOV"),
                    intake = Path.Combine(organizationRoot, name),
                    completeZip = Path.Combine(organizationRoot, "GOV Complete", name + ".zip");
                File.WriteAllBytes(intake, first);
                string canonical = Convert.ToString(
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(
                                storage.OrganizeEvidence(systemId, "Organizations/GOV/" + name, "DoD Cyber Cert")
                            )
                    )["organized"]
                );
                string compressedFirst = storage.CompressEvidence(systemId, canonical);
                Assert(
                    canonical == "Organizations/GOV/GOV DoD Cyber Cert/" + name
                        && !compressedFirst.Contains("alreadyCompleted")
                        && compressedFirst.Contains("\"compressed\":\"" + canonical + ".zip\"")
                        && !File.Exists(intake)
                        && File.Exists(intake + ".zip"),
                    "The first compression of an organized PDF should create its ZIP; got: " + compressedFirst
                );
                string retried = storage.CompressEvidence(systemId, canonical);
                Assert(
                    retried.Contains("\"alreadyCompleted\":true")
                        && retried.Contains("\"compressed\":\"" + canonical + ".zip\""),
                    "A retried compression should recognize the validated ZIP; got: " + retried
                );
                var firstCommit =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            storage.PublishWorkspace(
                                systemId,
                                ChangedEvidenceRequest(
                                    new Dictionary<string, object>
                                    {
                                        { "kind", "DoD Cyber Cert" },
                                        { "filename", name + ".zip" },
                                        { "path", canonical + ".zip" },
                                        { "sha256", Sha256(File.ReadAllBytes(intake + ".zip")) },
                                    }
                                )
                            )
                        );
                Assert(
                    Convert.ToInt32(firstCommit["publishedFiles"]) == 1
                        && File.Exists(completeZip)
                        && !File.Exists(intake + ".zip")
                        && ShareHoldsPdf(shared, first),
                    "The first Commit should publish the ZIP and move the local copy to GOV Complete."
                );
                byte[] completeBytes = File.ReadAllBytes(completeZip);
                string afterCommit = storage.CompressEvidence(systemId, canonical);
                Assert(
                    afterCommit.Contains("\"alreadyCompleted\":true")
                        && afterCommit.Contains("\"compressed\":\"" + canonical + ".zip\"")
                        && !Convert.ToBoolean(LocalEvidenceRecord(storage, systemId, canonical + ".zip")["pending"])
                        && File.ReadAllBytes(completeZip).SequenceEqual(completeBytes),
                    "A compression retried after Commit should report the committed ZIP without marking it pending again; got: "
                        + afterCommit
                );
                if (!completeZipPresent)
                {
                    File.Delete(completeZip);
                    string missing = null;
                    try
                    {
                        storage.CompressEvidence(systemId, canonical);
                    }
                    catch (FileNotFoundException error)
                    {
                        missing = error.Message;
                    }
                    Assert(
                        missing == "The selected PDF no longer exists.",
                        "A compression retried after Commit whose Complete ZIP is gone should report the missing PDF; got: "
                            + (missing ?? "no error")
                    );
                }

                File.WriteAllBytes(intake, second);
                string reorganized = Convert.ToString(
                    (
                        (Dictionary<string, object>)
                            Json.DeserializeObject(
                                storage.OrganizeEvidence(systemId, "Organizations/GOV/" + name, "DoD Cyber Cert")
                            )
                    )["organized"]
                );
                string response = null,
                    failure = null;
                try
                {
                    response = storage.CompressEvidence(systemId, reorganized);
                }
                catch (FileNotFoundException error)
                {
                    failure = error.Message;
                }
                Assert(
                    reorganized == canonical
                        && failure == null
                        && !response.Contains("alreadyCompleted")
                        && response.Contains("\"compressed\":\"" + canonical + ".zip\"")
                        && !File.Exists(intake)
                        && File.Exists(intake + ".zip")
                        && ZipHoldsPdf(intake + ".zip", second),
                    "A re-submitted PDF must be compressed even when an earlier copy was committed (Complete ZIP "
                        + (completeZipPresent ? "present" : "gone")
                        + "); got: "
                        + (failure ?? response)
                );
                Assert(
                    completeZipPresent
                        ? File.ReadAllBytes(completeZip).SequenceEqual(completeBytes)
                        : !File.Exists(completeZip),
                    "Compressing the re-submitted PDF must leave the committed GOV Complete ZIP untouched."
                );
                Assert(
                    LocalEvidenceFile(storage, systemId, canonical + ".zip")
                        .Equals(intake + ".zip", StringComparison.OrdinalIgnoreCase),
                    "The record for the compressed path must point at the new ZIP, not the committed one."
                );
                string retriedSecond = storage.CompressEvidence(systemId, canonical);
                Assert(
                    retriedSecond.Contains("\"alreadyCompleted\":true")
                        && retriedSecond.Contains("\"compressed\":\"" + canonical + ".zip\"")
                        && ZipHoldsPdf(intake + ".zip", second),
                    "A retried compression of the re-submitted PDF should recognize its new ZIP; got: " + retriedSecond
                );
                var secondCommit =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            storage.PublishWorkspace(
                                systemId,
                                ChangedEvidenceRequest(
                                    new Dictionary<string, object>
                                    {
                                        { "kind", "DoD Cyber Cert" },
                                        { "filename", name + ".zip" },
                                        { "path", canonical + ".zip" },
                                        { "sha256", Sha256(File.ReadAllBytes(intake + ".zip")) },
                                    }
                                )
                            )
                        );
                Assert(
                    Convert.ToInt32(secondCommit["publishedFiles"]) == 1
                        && ShareHoldsPdf(shared, second)
                        && ShareHoldsPdf(shared, first),
                    "Committing the re-submitted ZIP must publish it without replacing the earlier published copy."
                );
            }
        }
    }

    // A PDF staged for Archive (in '<Org> Complete/Pending Upload') after its same-named copy was
    // committed is not a live submission: compressing the canonical path must leave it for Archive.
    private static void RunArchivedAfterCommitCompression(string parent)
    {
        const string name = "Doe_Jane_(GOV)_DoD_Cyber_Cert_01JAN2026.pdf";
        byte[] first = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n% first submission\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
        );
        string systemId = "recompress-archived",
            shared;
        using (PortableStorage storage = ChangedEvidenceStorage(parent, systemId, out shared))
        {
            string organizationRoot = Path.Combine(storage.LocalWorkspacePath(systemId), "Organizations", "GOV"),
                intake = Path.Combine(organizationRoot, name),
                completeZip = Path.Combine(organizationRoot, "GOV Complete", name + ".zip"),
                canonical = "Organizations/GOV/GOV DoD Cyber Cert/" + name;
            File.WriteAllBytes(intake, first);
            storage.OrganizeEvidence(systemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
            storage.CompressEvidence(systemId, canonical);
            storage.PublishWorkspace(
                systemId,
                ChangedEvidenceRequest(
                    new Dictionary<string, object>
                    {
                        { "kind", "DoD Cyber Cert" },
                        { "filename", name + ".zip" },
                        { "path", canonical + ".zip" },
                        { "sha256", Sha256(File.ReadAllBytes(intake + ".zip")) },
                    }
                )
            );
            byte[] completeBytes = File.ReadAllBytes(completeZip);
            File.WriteAllBytes(intake, first);
            storage.OrganizeEvidence(systemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
            string archived = Convert.ToString(
                ((Dictionary<string, object>)Json.DeserializeObject(storage.ArchiveEvidence(systemId, canonical)))[
                    "archived"
                ]
            );
            string staged = LocalEvidenceFile(storage, systemId, archived),
                result = storage.CompressEvidence(systemId, canonical);
            Assert(
                result.Contains("\"alreadyCompleted\":true")
                    && staged != null
                    && File.Exists(staged)
                    && File.ReadAllBytes(staged).SequenceEqual(first)
                    && LocalEvidenceFile(storage, systemId, archived) == staged
                    && File.ReadAllBytes(completeZip).SequenceEqual(completeBytes),
                "Compressing a path whose PDF is staged for Archive must leave the staged copy alone; got: " + result
            );
            storage.PublishWorkspace(
                systemId,
                ChangedEvidenceRequest(
                    new Dictionary<string, object>
                    {
                        { "kind", "DoD Cyber Cert" },
                        { "filename", name + ".zip" },
                        { "path", canonical + ".zip" },
                        { "sha256", Sha256(completeBytes) },
                    }
                )
            );
            string archiveFolder = Path.Combine(shared, "Organizations", "GOV", "GOV Archive");
            Assert(
                File.ReadAllBytes(completeZip).SequenceEqual(completeBytes)
                    && !Convert.ToBoolean(LocalEvidenceRecord(storage, systemId, canonical + ".zip")["pending"])
                    && Directory.Exists(archiveFolder)
                    && Directory.GetFiles(archiveFolder, "*", SearchOption.AllDirectories).Length == 1,
                "After the next Commit the archived copy must be published and the committed ZIP kept."
            );
        }
    }

    // A Commit whose completion step fails after the receipt is saved must leave the saved receipt and the file in the
    // same place, and a recovered receipt must name the Complete copy it found. Nothing is deleted.
    private static void RunCommitCompletionReceipt(string parent)
    {
        const string name = "Doe_Jane_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf";
        byte[] pdf = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n% completion receipt\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
        );
        string canonical = "Organizations/GOV/GOV DoD Cyber Cert/" + name;
        foreach (string mode in new[] { "rewritten", "rewrite-fails", "recovered" })
        {
            string systemId = "complete-receipt-" + mode,
                shared;
            using (PortableStorage storage = ChangedEvidenceStorage(parent, systemId, out shared))
            {
                string organizationRoot = Path.Combine(storage.LocalWorkspacePath(systemId), "Organizations", "GOV"),
                    intake = Path.Combine(organizationRoot, name),
                    completeZip = Path.Combine(organizationRoot, "GOV Complete", name + ".zip");
                File.WriteAllBytes(intake, pdf);
                storage.OrganizeEvidence(systemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
                storage.CompressEvidence(systemId, canonical);
                string stagedZip = LocalEvidenceFile(storage, systemId, canonical + ".zip");
                byte[] request = ChangedEvidenceRequest(
                    new Dictionary<string, object>
                    {
                        { "kind", "DoD Cyber Cert" },
                        { "filename", name + ".zip" },
                        { "path", canonical + ".zip" },
                        { "sha256", Sha256(File.ReadAllBytes(stagedZip)) },
                    }
                );
                if (mode == "recovered")
                {
                    // The shared ZIP and master are committed, then the local copy reaches Complete outside this
                    // Commit, so the next Commit finds a pending entry whose recorded file is gone.
                    PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
                    try
                    {
                        storage.PublishWorkspace(systemId, request);
                    }
                    catch (IOException) { }
                    finally
                    {
                        PortableStorage.FailAfterStageForTests = null;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(completeZip));
                    File.Move(stagedZip, completeZip);
                    storage.PublishWorkspace(systemId, request);
                    Dictionary<string, object> recovered = LocalEvidenceRecord(storage, systemId, canonical + ".zip");
                    Assert(
                        recovered != null
                            && !Convert.ToBoolean(recovered["pending"])
                            && Convert.ToString(recovered["localPath"])
                                == "Organizations/GOV/GOV Complete/" + name + ".zip"
                            && File.Exists(completeZip),
                        "A recovered receipt must name the Complete copy it found; got: "
                            + (recovered == null ? "no record" : Convert.ToString(recovered["localPath"]))
                    );
                    Assert(
                        recovered.ContainsKey("localLength")
                            && recovered.ContainsKey("localLastWriteUtcTicks")
                            && recovered.ContainsKey("sharedLength")
                            && recovered.ContainsKey("sharedLastWriteUtcTicks"),
                        "A receipt rebuilt by recovery from a verified Complete copy must record both copies' sizes and times."
                    );
                    string compressed = storage.CompressEvidence(systemId, canonical);
                    Assert(
                        compressed.Contains("\"alreadyCompleted\":true") && File.Exists(completeZip),
                        "Compressing after a recovered receipt must report the committed ZIP; got: " + compressed
                    );
                    continue;
                }
                PortableStorage.FailAfterStageForTests = "commit-completion-map-written";
                PortableStorage.FailCommitCompletionMapRestoreForTests = mode == "rewrite-fails";
                Dictionary<string, object> result;
                try
                {
                    result =
                        (Dictionary<string, object>)Json.DeserializeObject(storage.PublishWorkspace(systemId, request));
                }
                finally
                {
                    PortableStorage.FailAfterStageForTests = null;
                    PortableStorage.FailCommitCompletionMapRestoreForTests = false;
                }
                Dictionary<string, object> record = LocalEvidenceRecord(storage, systemId, canonical + ".zip");
                Assert(
                    ((object[])result["completionErrors"]).Any(item =>
                        Convert.ToString(item).Contains("Injected interruption")
                    )
                        && record != null
                        && ShareHoldsPdf(shared, pdf),
                    "The completion fixture must fail after the shared copy was published."
                );
                if (mode == "rewritten")
                {
                    Assert(
                        Convert.ToBoolean(record["pending"])
                            && File.Exists(stagedZip)
                            && !File.Exists(completeZip)
                            && LocalEvidenceFile(storage, systemId, canonical + ".zip")
                                .Equals(stagedZip, StringComparison.OrdinalIgnoreCase),
                        "When the map is saved again, the file must move back and the saved map must list it as pending; got localPath "
                            + Convert.ToString(record["localPath"])
                    );
                    storage.PublishWorkspace(systemId, request);
                    record = LocalEvidenceRecord(storage, systemId, canonical + ".zip");
                    Assert(
                        !Convert.ToBoolean(record["pending"]) && File.Exists(completeZip) && !File.Exists(stagedZip),
                        "The next Commit must finish moving the file to Complete."
                    );
                }
                else
                {
                    Assert(
                        !Convert.ToBoolean(record["pending"])
                            && Convert.ToString(record["localPath"])
                                == "Organizations/GOV/GOV Complete/" + name + ".zip"
                            && File.Exists(completeZip)
                            && !File.Exists(stagedZip),
                        "When the map cannot be saved again, the file must stay in Complete where the saved receipt points."
                    );
                    string compressed = storage.CompressEvidence(systemId, canonical);
                    Assert(
                        compressed.Contains("\"alreadyCompleted\":true"),
                        "Compressing after the kept receipt must report the committed ZIP; got: " + compressed
                    );
                }
            }
        }
    }

    // When the first of two staged items fails its completion step and its map cannot be saved again, its file stays
    // in Complete. The second item's completion map save must keep the first item's committed receipt pointing at that
    // Complete copy, not a pending entry naming the old staged path.
    private static void RunCommitCompletionReceiptTwoItems(string parent)
    {
        var names = new[] { "Doe_Jane_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf", "Doe_Jane_(GOV)_GEN_SAAR_02JAN2026.pdf" };
        var kinds = new[] { "DoD Cyber Cert", "SAAR" };
        string systemId = "complete-receipt-two-items",
            shared;
        using (PortableStorage storage = ChangedEvidenceStorage(parent, systemId, out shared))
        {
            string organizationRoot = Path.Combine(storage.LocalWorkspacePath(systemId), "Organizations", "GOV");
            var zipPaths = new string[2];
            var artifacts = new object[2];
            for (int index = 0; index < 2; index++)
            {
                byte[] pdf = Encoding.ASCII.GetBytes(
                    "%PDF-1.4\n% two item receipt " + index + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
                );
                File.WriteAllBytes(Path.Combine(organizationRoot, names[index]), pdf);
                var organized =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            storage.OrganizeEvidence(systemId, "Organizations/GOV/" + names[index], kinds[index])
                        );
                var compressed =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(
                            storage.CompressEvidence(systemId, Convert.ToString(organized["organized"]))
                        );
                zipPaths[index] = Convert.ToString(compressed["compressed"]);
                artifacts[index] = new Dictionary<string, object>
                {
                    { "kind", kinds[index] },
                    { "filename", names[index] + ".zip" },
                    { "path", zipPaths[index] },
                    { "sha256", Sha256(File.ReadAllBytes(LocalEvidenceFile(storage, systemId, zipPaths[index]))) },
                };
            }
            PortableStorage.FailAfterStageForTests = "commit-completion-map-written";
            PortableStorage.FailCommitCompletionMapRestoreForTests = true;
            Dictionary<string, object> result;
            try
            {
                result =
                    (Dictionary<string, object>)
                        Json.DeserializeObject(storage.PublishWorkspace(systemId, ChangedEvidenceRequest(artifacts)));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
                PortableStorage.FailCommitCompletionMapRestoreForTests = false;
            }
            Assert(
                ((object[])result["completionErrors"]).Count(item =>
                    Convert.ToString(item).Contains("Injected interruption")
                ) == 1,
                "The two-item completion fixture must fail exactly one item's completion step."
            );
            for (int index = 0; index < 2; index++)
            {
                Dictionary<string, object> record = LocalEvidenceRecord(storage, systemId, zipPaths[index]);
                string localPath = record == null ? null : Convert.ToString(record["localPath"]);
                Assert(
                    record != null
                        && !Convert.ToBoolean(record["pending"])
                        && localPath == "Organizations/GOV/GOV Complete/" + names[index] + ".zip"
                        && File.Exists(Path.Combine(organizationRoot, "GOV Complete", names[index] + ".zip")),
                    "After the other item's completion map save, each saved record must stay committed and name its Complete copy; got "
                        + names[index]
                        + " at "
                        + (localPath ?? "no record")
                );
            }
        }
    }

    // A committed Document is read from the verified '<Org> Complete' copy Commit left, with no read of the system
    // folder file's contents. Any doubt about that copy (changed bytes, receipt hash mismatch, missing copy, a changed
    // system-folder file, a receipt without sizes and times, or a Read-Only session) reads the system folder as before.
    private static void RunCommittedEvidenceLocalRead(string parent)
    {
        const string name = "Doe_Jane_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf";
        byte[] pdf = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n% committed local read\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
        );
        string canonical = "Organizations/GOV/GOV DoD Cyber Cert/" + name,
            relative = canonical + ".zip",
            systemId = "committed-local-read",
            shared;
        using (PortableStorage storage = ChangedEvidenceStorage(parent, systemId, out shared))
        {
            string organizationRoot = Path.Combine(storage.LocalWorkspacePath(systemId), "Organizations", "GOV"),
                completeZip = Path.Combine(organizationRoot, "GOV Complete", name + ".zip"),
                sharedZip = Path.Combine(shared, relative.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllBytes(Path.Combine(organizationRoot, name), pdf);
            storage.OrganizeEvidence(systemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
            storage.CompressEvidence(systemId, canonical);
            string zipSha256 = Sha256(File.ReadAllBytes(LocalEvidenceFile(storage, systemId, relative)));
            storage.PublishWorkspace(
                systemId,
                ChangedEvidenceRequest(
                    new Dictionary<string, object>
                    {
                        { "kind", "DoD Cyber Cert" },
                        { "filename", name + ".zip" },
                        { "path", relative },
                        { "sha256", zipSha256 },
                    }
                )
            );
            byte[] committed = File.ReadAllBytes(sharedZip);
            DateTime sharedTime = File.GetLastWriteTimeUtc(sharedZip);
            Assert(
                File.Exists(completeZip) && File.ReadAllBytes(completeZip).SequenceEqual(committed),
                "The committed-read fixture needs the same bytes in Complete and in the system folder."
            );
            Func<string> lockedRead = () =>
            {
                // No other handle may read the system-folder file while it is open this way.
                using (new FileStream(sharedZip, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    try
                    {
                        byte[] read = storage.ReadRelativeFile(systemId, relative);
                        string exists = storage.EvidenceExists(systemId, relative),
                            status = storage.VerifyStoredEvidence(
                                systemId,
                                "GOV",
                                "DoD Cyber Cert",
                                name + ".zip",
                                zipSha256
                            ),
                            pdfStatus = storage.VerifyStoredEvidencePdf(
                                systemId,
                                "GOV",
                                "DoD Cyber Cert",
                                name + ".zip",
                                Sha256(pdf)
                            );
                        if (!read.SequenceEqual(committed))
                            return "the bytes read differ from the committed bytes";
                        if (!exists.Contains("\"exists\":true"))
                            return "evidence-exists said " + exists;
                        if (!status.Contains("\"stored\":true"))
                            return "evidence-status said " + status;
                        if (!pdfStatus.Contains("\"stored\":true"))
                            return "evidence-pdf-status said " + pdfStatus;
                        return null;
                    }
                    catch (Exception error)
                    {
                        return error.GetType().Name + ": " + error.Message;
                    }
                }
            };
            string failure = lockedRead();
            Assert(
                failure == null,
                "A committed Document must be read from its verified local copy with no read of the system folder; got "
                    + failure
            );
            Assert(
                String.Equals(
                    storage.EvidenceLocation(systemId, relative),
                    Path.GetFullPath(sharedZip),
                    StringComparison.OrdinalIgnoreCase
                ),
                "Open file location must keep showing the system-folder file."
            );
            File.SetLastWriteTimeUtc(completeZip, DateTime.UtcNow.AddHours(1));
            failure = lockedRead();
            Assert(
                failure == null,
                "A local copy whose time changed but whose bytes still match must be hashed again and used; got "
                    + failure
            );

            byte[] tampered = (byte[])committed.Clone();
            tampered[tampered.Length / 2] ^= 0x5A;
            File.WriteAllBytes(completeZip, tampered);
            Assert(
                storage.ReadRelativeFile(systemId, relative).SequenceEqual(committed),
                "A local copy whose bytes changed must not be served; the system-folder file must be read."
            );
            File.WriteAllBytes(completeZip, committed);
            // The two writes can land in the same clock tick, and the hash cache is keyed by size and time, so give the
            // restored copy a time of its own.
            File.SetLastWriteTimeUtc(completeZip, DateTime.UtcNow.AddHours(2));

            byte[] changedShared = (byte[])committed.Clone();
            changedShared[changedShared.Length / 3] ^= 0x33;
            File.WriteAllBytes(sharedZip, changedShared);
            Assert(
                storage.ReadRelativeFile(systemId, relative).SequenceEqual(changedShared),
                "A later change to the system-folder file must be read from there, never hidden by the local copy."
            );
            // From here the system-folder file holds other bytes under the size and time Commit recorded, so each
            // read shows which copy was used.
            File.SetLastWriteTimeUtc(sharedZip, sharedTime);
            Assert(
                storage.ReadRelativeFile(systemId, relative).SequenceEqual(committed),
                "Control: with a matching receipt the committed local copy must be used."
            );

            MethodInfo readMap = typeof(PortableStorage).GetMethod(
                    "ReadLocalEvidenceMap",
                    BindingFlags.Instance | BindingFlags.NonPublic
                ),
                writeMap = typeof(PortableStorage).GetMethod(
                    "WriteLocalEvidenceMap",
                    BindingFlags.Instance | BindingFlags.NonPublic
                );
            Func<Action<Dictionary<string, object>>, byte[]> readWithEntry = change =>
            {
                var records =
                    (Dictionary<string, Dictionary<string, object>>)readMap.Invoke(storage, new object[] { systemId });
                var saved = new Dictionary<string, object>(records[relative]);
                change(records[relative]);
                writeMap.Invoke(storage, new object[] { systemId, records });
                try
                {
                    return storage.ReadRelativeFile(systemId, relative);
                }
                finally
                {
                    records[relative] = saved;
                    writeMap.Invoke(storage, new object[] { systemId, records });
                }
            };
            Assert(
                readWithEntry(entry => entry["publishedSha256"] = new string('a', 64)).SequenceEqual(changedShared),
                "A receipt whose local hash differs from the published hash must read the system folder."
            );
            Assert(
                readWithEntry(entry => entry.Remove("sharedLastWriteUtcTicks")).SequenceEqual(changedShared),
                "A receipt without the system-folder size and time must read the system folder."
            );
            string aside = completeZip + ".aside";
            File.Move(completeZip, aside);
            Assert(
                storage.ReadRelativeFile(systemId, relative).SequenceEqual(changedShared),
                "A missing local copy must read the system folder."
            );
            File.Move(aside, completeZip);

            using (
                var readOnly = new PortableStorage(
                    "DOMAIN\\" + systemId,
                    Path.Combine(parent, systemId, "mappings.json")
                )
            )
            {
                readOnly.MapReadOnly(systemId, shared);
                Assert(
                    readOnly.ReadRelativeFile(systemId, relative).SequenceEqual(changedShared),
                    "A Read-Only session must keep reading committed Documents from the system folder."
                );
            }
        }
    }

    // A Complete copy changed between the shared copy and Commit completion (same size, other bytes) must not be
    // pinned by the receipt: its size and time are left out, so reads hash it again and use the system folder.
    private static void RunCommittedEvidenceReceiptChecksLocalBytes(string parent)
    {
        const string name = "Doe_Jane_(GOV)_DoD_Cyber_Cert_03JAN2026.pdf";
        byte[] pdf = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n% committed receipt local bytes\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
        );
        string canonical = "Organizations/GOV/GOV DoD Cyber Cert/" + name,
            relative = canonical + ".zip",
            systemId = "committed-receipt-local-bytes",
            shared;
        using (PortableStorage storage = ChangedEvidenceStorage(parent, systemId, out shared))
        {
            string organizationRoot = Path.Combine(storage.LocalWorkspacePath(systemId), "Organizations", "GOV"),
                sharedZip = Path.Combine(shared, relative.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllBytes(Path.Combine(organizationRoot, name), pdf);
            storage.OrganizeEvidence(systemId, "Organizations/GOV/" + name, "DoD Cyber Cert");
            storage.CompressEvidence(systemId, canonical);
            string zipSha256 = Sha256(File.ReadAllBytes(LocalEvidenceFile(storage, systemId, relative)));
            PortableStorage.BeforeCommittedCopyReceiptForTests = path =>
            {
                byte[] bytes = File.ReadAllBytes(path);
                bytes[bytes.Length / 2] ^= 0x5A;
                File.WriteAllBytes(path, bytes);
            };
            try
            {
                storage.PublishWorkspace(
                    systemId,
                    ChangedEvidenceRequest(
                        new Dictionary<string, object>
                        {
                            { "kind", "DoD Cyber Cert" },
                            { "filename", name + ".zip" },
                            { "path", relative },
                            { "sha256", zipSha256 },
                        }
                    )
                );
            }
            finally
            {
                PortableStorage.BeforeCommittedCopyReceiptForTests = null;
            }
            byte[] committed = File.ReadAllBytes(sharedZip);
            string completeZip = Path.Combine(organizationRoot, "GOV Complete", name + ".zip");
            Assert(
                File.Exists(completeZip)
                    && File.ReadAllBytes(completeZip).Length == committed.Length
                    && !File.ReadAllBytes(completeZip).SequenceEqual(committed),
                "The fixture needs a same-size Complete copy whose bytes differ from the published bytes."
            );
            Dictionary<string, object> receipt = LocalEvidenceRecord(storage, systemId, relative);
            Assert(
                receipt != null
                    && !Convert.ToBoolean(receipt["pending"])
                    && !receipt.ContainsKey("localLength")
                    && !receipt.ContainsKey("localLastWriteUtcTicks"),
                "A receipt must not record the size and time of a Complete copy that no longer holds the published bytes."
            );
            Assert(
                storage.ReadRelativeFile(systemId, relative).SequenceEqual(committed)
                    && storage
                        .VerifyStoredEvidence(systemId, "GOV", "DoD Cyber Cert", name + ".zip", zipSha256)
                        .Contains("\"stored\":true"),
                "A Complete copy changed before Commit completion must not be served; the system folder must be read."
            );
        }
    }

    private static Dictionary<string, object> LocalEvidenceRecord(PortableStorage storage, string systemId, string key)
    {
        var records =
            (Dictionary<string, Dictionary<string, object>>)
                typeof(PortableStorage)
                    .GetMethod("ReadLocalEvidenceMap", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(storage, new object[] { systemId });
        Dictionary<string, object> record;
        return records.TryGetValue(key, out record) ? record : null;
    }

    private static bool ZipHoldsPdf(string zipPath, byte[] pdf)
    {
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            return archive.Entries.Count == 1
                && archive.Entries.All(entry =>
                {
                    using (Stream input = entry.Open())
                    using (var copy = new MemoryStream())
                    {
                        input.CopyTo(copy);
                        return copy.ToArray().SequenceEqual(pdf);
                    }
                });
    }

    private static Dictionary<string, object> ChangedEvidenceArtifact(Dictionary<string, object> result, int index)
    {
        return (Dictionary<string, object>)
            (
                (object[])
                    (
                        (Dictionary<string, object>)
                            ((object[])((Dictionary<string, object>)result["manifest"])["users"])[0]
                    )["artifacts"]
            )[index];
    }

    // BG-1: the background Commit job record round-trips, survives a restart, and an unreadable file is left intact.
    private static void RunCommitJobRecord(string parent)
    {
        const string systemId = "commit-job-record";
        string shared = Path.Combine(parent, systemId + "-share"),
            cache = Path.Combine(parent, systemId, "mappings.json");
        Directory.CreateDirectory(shared);
        byte[] envelope = Encoding.UTF8.GetBytes(
            "{\"database\":" + Database("background-job@example.test") + ",\"csv\":\"Last,First\\r\\nTest,User\\r\\n\"}"
        );
        var job = new PortableStorage.CommitJob
        {
            JobId = Guid.NewGuid().ToString("N"),
            SystemId = systemId,
            MappedPath = "Z:\\Systems\\Example",
            ResolvedUncPath = "\\\\files.example.test\\systems\\Example",
            Actor = "DOMAIN\\" + systemId,
            Computer = "WORKSTATION-01",
            CreatedUtc = "2026-12-17T14:00:00.0000000Z",
            StartedUtc = "2026-12-17T14:00:01.0000000Z",
            RequestedStateHash = new string('a', 64),
            BaseSharedSha256 = new string('b', 64),
            Envelope = envelope,
            Phase = "publish",
            Attempt = 3,
            NextRetryUtc = "2026-12-17T14:05:00.0000000Z",
            LastError = "The system folder could not be reached.",
            FenceGeneration = 42,
            S3Result = new PortableStorage.CommitJobS3Result
            {
                PublishedFiles = 7,
                CompletedFiles = 5,
                Warnings = new[] { "One report was skipped.", "A SAAR copy was already present." },
                FinalManifestSha256 = new string('c', 64),
            },
            ManifestCommitted = true,
        };
        string jobPath,
            workspace;
        using (var storage = new PortableStorage("DOMAIN\\" + systemId, cache))
        {
            storage.Map(systemId, shared);
            Assert(
                storage.LoadCommitJob(systemId).Status == PortableStorage.CommitJobLoadStatus.None
                    && storage.ScanCommitJobWorkspaces().Roots.Length == 0,
                "A local copy without a job file reports no job."
            );
            storage.SaveCommitJob(job);
            jobPath = storage.CommitJobPath(systemId);
            workspace = Path.GetDirectoryName(jobPath);
            Assert(
                File.Exists(jobPath)
                    && Path.GetFileName(jobPath) == "commit-job.json"
                    && workspace == storage.LocalWorkspacePath(systemId),
                "The job file lives at the root of the local copy."
            );
            Assert(
                !Directory.EnumerateFiles(workspace, ".isut-*", SearchOption.AllDirectories).Any(),
                "The atomic write leaves no temporary or previous files behind."
            );
            byte[] stored = File.ReadAllBytes(jobPath);
            Assert(
                !Encoding.UTF8.GetString(stored).Contains("background-job@example.test")
                    && !Encoding.UTF8.GetString(stored).Contains(job.JobId),
                "The job file is protected for this Windows user, not plain text."
            );
            job.Attempt = 4;
            storage.SaveCommitJob(job);
            Assert(
                storage.LoadCommitJob(systemId).Job.Attempt == 4
                    && !Directory.EnumerateFiles(workspace, ".isut-*", SearchOption.AllDirectories).Any(),
                "Replacing the job file is atomic and leaves no temporary files."
            );
        }
        using (var restarted = new PortableStorage("DOMAIN\\" + systemId, cache))
        {
            // The startup scan runs before any folder is mapped again.
            string[] roots = restarted.ScanCommitJobWorkspaces().Roots;
            Assert(
                roots.Length == 1
                    && roots[0] == workspace
                    && restarted.LoadCommitJobAt(roots[0], null).Job.JobId == job.JobId,
                "The startup scan finds the local copy that holds the job."
            );
            Assert(
                restarted.LoadCommitJobAt(roots[0], "another-system").Status
                    == PortableStorage.CommitJobLoadStatus.Unreadable,
                "A job naming another system is reported, not loaded."
            );
            restarted.Map(systemId, shared);
            PortableStorage.CommitJobLoadResult loaded = restarted.LoadCommitJob(systemId);
            Assert(loaded.Status == PortableStorage.CommitJobLoadStatus.Loaded, "The job survives a restart.");
            PortableStorage.CommitJob read = loaded.Job;
            Assert(
                read.JobId == job.JobId
                    && read.SystemId == systemId
                    && read.MappedPath == job.MappedPath
                    && read.ResolvedUncPath == job.ResolvedUncPath
                    && read.Actor == job.Actor
                    && read.Computer == job.Computer
                    && read.CreatedUtc == job.CreatedUtc
                    && read.StartedUtc == job.StartedUtc
                    && read.RequestedStateHash == job.RequestedStateHash
                    && read.BaseSharedSha256 == job.BaseSharedSha256
                    && read.Envelope.SequenceEqual(envelope)
                    && read.Phase == "publish"
                    && read.Attempt == 4
                    && read.NextRetryUtc == job.NextRetryUtc
                    && read.LastError == job.LastError
                    && read.FenceGeneration == 42
                    && read.ManifestCommitted
                    && read.S3Result != null
                    && read.S3Result.PublishedFiles == 7
                    && read.S3Result.CompletedFiles == 5
                    && read.S3Result.Warnings.SequenceEqual(job.S3Result.Warnings)
                    && read.S3Result.FinalManifestSha256 == job.S3Result.FinalManifestSha256,
                "Every job field round-trips, and the request is kept byte for byte."
            );

            job.ManifestCommitted = true;
            job.S3Result = null;
            bool refused = false;
            try
            {
                restarted.SaveCommitJob(job);
            }
            catch (InvalidDataException)
            {
                refused = true;
            }
            Assert(refused, "A committed manifest cannot be saved without its stored publication result.");
            job.ManifestCommitted = false;
            job.Envelope = Encoding.UTF8.GetBytes("{\"database\":{}}");
            refused = false;
            try
            {
                restarted.SaveCommitJob(job);
            }
            catch (InvalidDataException)
            {
                refused = true;
            }
            Assert(refused, "A request without its CSV backup is refused, as workspace-publish refuses it.");
            Assert(
                restarted.LoadCommitJob(systemId).Job.Envelope.SequenceEqual(envelope),
                "A refused save leaves the saved job unchanged."
            );

            byte[] corrupt = File.ReadAllBytes(jobPath);
            corrupt[corrupt.Length / 2] ^= 0x5A;
            File.WriteAllBytes(jobPath, corrupt);
            DateTime written = File.GetLastWriteTimeUtc(jobPath);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                PortableStorage.CommitJobLoadResult unreadable = restarted.LoadCommitJob(systemId);
                Assert(
                    unreadable.Status == PortableStorage.CommitJobLoadStatus.Unreadable
                        && unreadable.Job == null
                        && unreadable.Reason.Length > 0,
                    "A job file that cannot be unprotected is reported unreadable, never as no job."
                );
            }
            Assert(
                File.ReadAllBytes(jobPath).SequenceEqual(corrupt)
                    && File.GetLastWriteTimeUtc(jobPath) == written
                    && restarted.ScanCommitJobWorkspaces().Roots.Length == 1,
                "An unreadable job file is left byte for byte as it was."
            );

            File.WriteAllBytes(
                jobPath,
                ProtectedData.Protect(
                    Encoding.UTF8.GetBytes("{\"version\":1}\n{}"),
                    Encoding.UTF8.GetBytes("RAPTOR background commit job v1"),
                    DataProtectionScope.CurrentUser
                )
            );
            byte[] malformed = File.ReadAllBytes(jobPath);
            Assert(
                restarted.LoadCommitJob(systemId).Status == PortableStorage.CommitJobLoadStatus.Unreadable
                    && File.ReadAllBytes(jobPath).SequenceEqual(malformed),
                "A malformed job is reported unreadable, not as no job, and is left as it was."
            );

            restarted.DeleteCommitJob(systemId);
            restarted.DeleteCommitJob(systemId);
            Assert(
                !File.Exists(jobPath)
                    && restarted.LoadCommitJob(systemId).Status == PortableStorage.CommitJobLoadStatus.None
                    && restarted.ScanCommitJobWorkspaces().Roots.Length == 0,
                "Deleting the job removes it, and deleting it again is harmless."
            );
        }
    }

    private static PortableStorage.CommitJob SampleCommitJob(string systemId)
    {
        return new PortableStorage.CommitJob
        {
            JobId = Guid.NewGuid().ToString("N"),
            SystemId = systemId,
            MappedPath = "Z:\\Systems\\Example",
            Actor = "DOMAIN\\" + systemId,
            Computer = "WORKSTATION-01",
            CreatedUtc = "2026-12-17T14:00:00.0000000Z",
            RequestedStateHash = new string('a', 64),
            Envelope = Encoding.UTF8.GetBytes(
                "{\"database\":"
                    + Database(systemId + "@example.test")
                    + ",\"csv\":\"Last,First\\r\\nTest,User\\r\\n\"}"
            ),
            Phase = "accepted",
        };
    }

    // BG-1: the record's own limits agree, so the checkpoint after the manifest commit never fails on size.
    private static void RunCommitJobBounds(string parent)
    {
        const string systemId = "commit-job-bounds";
        string shared = Path.Combine(parent, systemId + "-share"),
            cache = Path.Combine(parent, systemId, "mappings.json");
        Directory.CreateDirectory(shared);
        // Every field at its limit, made of characters the serializer escapes to six bytes or that are not ASCII.
        string escaped = new string('<', 1024);
        string pattern = String.Concat(Enumerable.Repeat("<\u00e9&\u00fc'>", 80));
        string[] warnings = Enumerable
            .Range(0, 260)
            .Select(index => index.ToString(CultureInfo.InvariantCulture) + pattern)
            .ToArray();
        warnings[1] = "First line\r\nsecond line";
        PortableStorage.CommitJob job = SampleCommitJob(systemId);
        job.MappedPath = escaped;
        job.ResolvedUncPath = escaped;
        job.Actor = escaped;
        job.Computer = escaped;
        job.Phase = "audit";
        job.LastError = new string('<', 5000);
        job.ManifestCommitted = true;
        job.S3Result = new PortableStorage.CommitJobS3Result
        {
            PublishedFiles = 260,
            CompletedFiles = 1,
            Warnings = warnings,
            FinalManifestSha256 = new string('c', 64),
        };
        using (var storage = new PortableStorage("DOMAIN\\" + systemId, cache))
        {
            storage.Map(systemId, shared);
            storage.SaveCommitJob(job);
            PortableStorage.CommitJobLoadResult loaded = storage.LoadCommitJob(systemId);
            Assert(
                loaded.Status == PortableStorage.CommitJobLoadStatus.Loaded,
                "A job with the most and longest escaped warnings saves and loads."
            );
            string[] stored = loaded.Job.S3Result.Warnings;
            Assert(
                stored.Length == 200
                    && stored[0] == warnings[0].Substring(0, 300)
                    && stored[1] == "First line  second line"
                    && stored[198] == warnings[198].Substring(0, 300)
                    && stored[199] == "61 more warnings were not stored."
                    && stored.SequenceEqual(job.S3Result.Warnings)
                    && PortableStorage.BoundCommitJobWarnings(stored).SequenceEqual(stored),
                "Warnings keep the first entries on one line each, then count the rest, and bounding twice changes nothing."
            );
            Assert(
                loaded.Job.LastError == new string('<', 4000)
                    && loaded.Job.Actor == escaped
                    && loaded.Job.ManifestCommitted
                    && loaded.Job.S3Result.PublishedFiles == 260,
                "The last error is shortened to its limit and the other fields are kept."
            );
        }
    }

    // BG-1: a job file or folder this user cannot read is never reported as no job, and a held job file is never
    // half replaced.
    private static void RunCommitJobDeniedAndHeld(string parent)
    {
        const string systemId = "commit-job-denied";
        string shared = Path.Combine(parent, systemId + "-share"),
            cache = Path.Combine(parent, systemId, "mappings.json");
        Directory.CreateDirectory(shared);
        PortableStorage.CommitJob job = SampleCommitJob(systemId);
        job.Attempt = 1;
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
        using (var storage = new PortableStorage("DOMAIN\\" + systemId, cache))
        {
            storage.Map(systemId, shared);
            storage.SaveCommitJob(job);
            string jobPath = storage.CommitJobPath(systemId),
                workspace = Path.GetDirectoryName(jobPath);
            byte[] saved = File.ReadAllBytes(jobPath);

            FileSecurity fileSecurity = File.GetAccessControl(jobPath);
            var denyFile = new FileSystemAccessRule(user, FileSystemRights.Read, AccessControlType.Deny);
            fileSecurity.AddAccessRule(denyFile);
            File.SetAccessControl(jobPath, fileSecurity);
            try
            {
                PortableStorage.CommitJobLoadResult denied = storage.LoadCommitJob(systemId);
                Assert(
                    denied.Status == PortableStorage.CommitJobLoadStatus.Unreadable && denied.Reason.Length > 0,
                    "A job file this user is denied is reported unreadable, never as no job."
                );
                Assert(
                    storage.ScanCommitJobWorkspaces().Roots.Contains(workspace),
                    "The startup scan still lists a job file it cannot read."
                );
            }
            finally
            {
                fileSecurity.RemoveAccessRule(denyFile);
                File.SetAccessControl(jobPath, fileSecurity);
            }
            Assert(File.ReadAllBytes(jobPath).SequenceEqual(saved), "A denied job file is left as it was.");

            DirectorySecurity folderSecurity = Directory.GetAccessControl(workspace);
            var denyFolder = new FileSystemAccessRule(user, FileSystemRights.ListDirectory, AccessControlType.Deny);
            folderSecurity.AddAccessRule(denyFolder);
            Directory.SetAccessControl(workspace, folderSecurity);
            try
            {
                PortableStorage.CommitJobScanResult scan = storage.ScanCommitJobWorkspaces();
                Assert(
                    scan.UnreadableRoots.Contains(workspace) && !scan.Roots.Contains(workspace),
                    "A local copy the scan cannot list is reported, not skipped."
                );
                Assert(
                    storage.LoadCommitJob(systemId).Status != PortableStorage.CommitJobLoadStatus.None,
                    "A folder that cannot be listed is not proof that there is no job."
                );
            }
            finally
            {
                folderSecurity.RemoveAccessRule(denyFolder);
                Directory.SetAccessControl(workspace, folderSecurity);
            }

            // Another process holds the job file without allowing delete: the save fails and keeps the old job.
            job.Attempt = 2;
            bool failed = false;
            using (new FileStream(jobPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    storage.SaveCommitJob(job);
                }
                catch (IOException)
                {
                    failed = true;
                }
            }
            Assert(
                failed
                    && File.ReadAllBytes(jobPath).SequenceEqual(saved)
                    && storage.LoadCommitJob(systemId).Job.Attempt == 1
                    && !Directory.EnumerateFiles(workspace, ".isut-*").Any(),
                "A save against a held job file fails whole and leaves the complete old job and no temporary file."
            );

            // Released while the save is retrying: the new job goes in whole.
            var held = new FileStream(jobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = new Thread(() =>
            {
                Thread.Sleep(250);
                held.Dispose();
            });
            release.Start();
            storage.SaveCommitJob(job);
            release.Join();
            Assert(
                storage.LoadCommitJob(systemId).Job.Attempt == 2
                    && !Directory.EnumerateFiles(workspace, ".isut-*").Any(),
                "A job file released during the retries is replaced whole."
            );
            storage.DeleteCommitJob(systemId);
        }
    }

    // Background Commit, BG-2: the worker (PortableCommitJobWorker.cs) and the lease hand-off
    // (PortableCommitJobLease.cs), driven step by step without the tray.
    private sealed class CommitJobFixture
    {
        public string SystemId;
        public string Shared;
        public string Cache;
        public byte[] Request;
        public string[] Filenames;
    }

    private const string CommitJobPageSession = "commit-job-page-session";

    private static readonly DateTime CommitJobClock = new DateTime(2026, 12, 17, 14, 0, 0, DateTimeKind.Utc);

    private static PortableStorage.CommitJobWorkerOptions CommitJobOptions(DateTime now)
    {
        return new PortableStorage.CommitJobWorkerOptions { UtcNow = () => now, SlotWait = TimeSpan.FromSeconds(5) };
    }

    // A system with committed records and two evidence ZIPs waiting in the local copy, in Full Access for the page.
    // shared, when given, is the system folder's path (for example one reached through a junction).
    private static CommitJobFixture NewCommitJobFixture(
        string parent,
        string systemId,
        out PortableStorage storage,
        string shared = null
    )
    {
        var fixture = new CommitJobFixture
        {
            SystemId = systemId,
            Shared = shared ?? Path.Combine(parent, systemId + "-share"),
            Cache = Path.Combine(parent, systemId, "mappings.json"),
            Filenames = new[]
            {
                "Shaw_Vivian_(GOV)_GEN_SAAR_25SEP2026.pdf.zip",
                "Shaw_Vivian_(GOV)_GEN_SAAR_26SEP2026.pdf.zip",
            },
        };
        Directory.CreateDirectory(fixture.Shared);
        storage = new PortableStorage("DOMAIN\\" + systemId, fixture.Cache);
        Assert(
            storage.MapForFullSession(systemId, fixture.Shared, CommitJobPageSession),
            "The page session takes Full Access."
        );
        var database = (Dictionary<string, object>)Json.DeserializeObject(Database(systemId + "@example.test"));
        storage.PublishWorkspace(
            systemId,
            Encoding.UTF8.GetBytes(
                Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "initial" } })
            )
        );
        var artifacts = new List<object>();
        for (int index = 0; index < fixture.Filenames.Length; index++)
        {
            string filename = fixture.Filenames[index];
            byte[] pdf = Encoding.ASCII.GetBytes(
                "%PDF-1.4\n% background commit evidence "
                    + index.ToString(CultureInfo.InvariantCulture)
                    + "\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"
            );
            byte[] zip = TimestampedEvidenceZip(filename.Substring(0, filename.Length - 4), pdf, 25 + index);
            storage.StoreEvidence(systemId, "GOV", "SAAR", filename, zip);
            artifacts.Add(
                new Dictionary<string, object>
                {
                    { "kind", "SAAR" },
                    { "filename", filename },
                    { "path", "Organizations/GOV/GOV SAAR/" + filename },
                    { "sha256", Sha256(zip) },
                }
            );
        }
        ((Dictionary<string, object>)((object[])database["users"])[0])["artifacts"] = artifacts.ToArray();
        string csv = PublicationCsvText(fixture.Filenames.Select(name => PublicationCsvRow("GOV", name)));
        fixture.Request = Encoding.UTF8.GetBytes(
            Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", csv } })
        );
        return fixture;
    }

    // S0 and the S1 hand-off, as the commit-start route will run them.
    private static PortableStorage.CommitJob StartCommitJob(PortableStorage storage, CommitJobFixture fixture)
    {
        PortableStorage.CommitJob job = storage.CreateCommitJob(fixture.SystemId, fixture.Request);
        Assert(
            storage.HandOffLeaseToCommitJob(fixture.SystemId, CommitJobPageSession, job),
            "The page's lease is handed to the job."
        );
        return job;
    }

    private static string CommitJobManifestHash(CommitJobFixture fixture)
    {
        return Sha256(
            File.ReadAllBytes(Path.Combine(fixture.Shared, "System", "information-system-user-tracker.json"))
        );
    }

    private static string[] CommitJobSharedZips(CommitJobFixture fixture)
    {
        string directory = Path.Combine(fixture.Shared, "Organizations");
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*.zip", SearchOption.AllDirectories)
            : new string[0];
    }

    // What a Read-Only operator with their own local copy reads from the system folder.
    private static bool ReadOnlySeesCommit(CommitJobFixture fixture)
    {
        string cache = Path.Combine(
            Path.GetDirectoryName(Path.GetDirectoryName(fixture.Cache)),
            fixture.SystemId + "-reader-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            "mappings.json"
        );
        using (var reader = new PortableStorage("DOMAIN\\reader", cache))
        {
            reader.MapReadOnly(fixture.SystemId, fixture.Shared);
            string manifest = reader.ReadManifest(fixture.SystemId);
            return fixture.Filenames.All(name => manifest.Contains(name));
        }
    }

    // Another workstation takes Full Access: the fence names its session with the next generation.
    private static void MoveCommitJobFence(CommitJobFixture fixture)
    {
        string path = Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json");
        var fence = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(path));
        File.WriteAllText(
            path,
            Json.Serialize(
                new Dictionary<string, object>
                {
                    { "version", 1 },
                    { "generation", Convert.ToInt64(fence["generation"]) + 1 },
                    { "sessionId", "other-workstation-session" },
                    { "actor", "DOMAIN\\other" },
                    { "computer", "WORKSTATION-02" },
                    { "createdAtUtc", DateTime.UtcNow.ToString("o") },
                }
            )
        );
    }

    private static Dictionary<string, object> CommitJobFence(CommitJobFixture fixture)
    {
        return (Dictionary<string, object>)
            Json.DeserializeObject(
                File.ReadAllText(Path.Combine(fixture.Shared, "System", "exclusive-editor-fence.json"))
            );
    }

    private static void RunCommitJobRetrySchedule()
    {
        Assert(
            new[] { 1, 2, 3, 4, 5, 6, 7, 50 }
                .Select(PortableStorage.CommitJobRetryDelay)
                .SequenceEqual(new[] { 0.5, 1, 2, 5, 10, 15, 15, 15 }.Select(minutes => TimeSpan.FromMinutes(minutes)))
                && PortableStorage.CommitJobDiskFullDelay == TimeSpan.FromMinutes(15),
            "The background Commit retries after 30 seconds, 1, 2, 5 and 10 minutes, then every 15 minutes."
        );
    }

    private static void RunCommitJobHandOff(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-handoff", out storage);
        using (storage)
        using (var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, "commit-job-other", "m.json")))
        {
            other.Map(fixture.SystemId, fixture.Shared);
            FieldInfo heldField = typeof(PortableStorage).GetField(
                "heldLeases",
                BindingFlags.Instance | BindingFlags.NonPublic
            );
            Func<FileStream> heldStream = () =>
            {
                object held = ((System.Collections.IDictionary)heldField.GetValue(storage))[fixture.SystemId];
                return (FileStream)held.GetType().GetField("Stream").GetValue(held);
            };
            FileStream before = heldStream();
            long generationBefore = Convert.ToInt64(CommitJobFence(fixture)["generation"]);
            PortableStorage.CommitJob job = storage.CreateCommitJob(fixture.SystemId, fixture.Request);
            Assert(
                job.Phase == "accepted" && storage.LoadCommitJob(fixture.SystemId).Job.JobId == job.JobId,
                "S0 saves the job before the lease is handed over."
            );
            // A second session keeps trying to take Full Access throughout the hand-off.
            bool racing = true,
                racerAcquired = false;
            int racerAttempts = 0;
            var racer = new Thread(() =>
            {
                while (Volatile.Read(ref racing))
                {
                    racerAttempts++;
                    if (other.AcquireLease(fixture.SystemId, "racing-session"))
                    {
                        racerAcquired = true;
                        other.ReleaseLease(fixture.SystemId, "racing-session");
                    }
                }
            });
            racer.Start();
            Thread.Sleep(100);
            bool handed = storage.HandOffLeaseToCommitJob(fixture.SystemId, CommitJobPageSession, job);
            Thread.Sleep(100);
            Volatile.Write(ref racing, false);
            racer.Join();
            Dictionary<string, object> fence = CommitJobFence(fixture);
            Assert(
                handed && !racerAcquired && racerAttempts > 0,
                "No other session can take Full Access while the lease is handed to the job."
            );
            Assert(
                Object.ReferenceEquals(before, heldStream()) && heldStream().CanWrite,
                "The hand-off keeps the same open lock handle, so there is no gap."
            );
            Assert(
                Convert.ToString(fence["sessionId"]) == CommitJobPageSession
                    && Convert.ToInt64(fence["generation"]) == generationBefore
                    && job.FenceGeneration == generationBefore
                    && storage.LoadCommitJob(fixture.SystemId).Job.HandedOver
                    && storage.LoadCommitJob(fixture.SystemId).Job.FenceSessionId == CommitJobPageSession
                    && storage.LoadCommitJob(fixture.SystemId).Job.FenceGeneration == job.FenceGeneration
                    && storage.LoadCommitJob(fixture.SystemId).Job.Phase == "lease",
                "The fence keeps the page's name and generation, and the job records them."
            );
            Assert(
                storage.OwnsLease(fixture.SystemId, job.JobId)
                    && !storage.RenewLease(fixture.SystemId, CommitJobPageSession)
                    && !storage.OwnsLease(fixture.SystemId, CommitJobPageSession)
                    && !storage.HandOffLeaseToCommitJob(fixture.SystemId, CommitJobPageSession, job),
                "After the hand-off the job owns the lease and the page session no longer does."
            );
            PortableStorage.CommitJobWorkerOptions keep = CommitJobOptions(CommitJobClock);
            keep.KeepLease = true;
            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(fixture.SystemId, keep);
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None
                    && run.Job.ManifestCommitted
                    && run.Job.S3Result.PublishedFiles == 2
                    && run.Job.S3Result.FinalManifestSha256 == CommitJobManifestHash(fixture)
                    && ReadOnlySeesCommit(fixture),
                "The handed-off job publishes, stores its result and deletes its job file. " + run.Message
            );
            Assert(
                storage.OwnsLease(fixture.SystemId, job.JobId)
                    && !other.AcquireLease(fixture.SystemId, "after-session"),
                "A job asked to keep the lease finishes still holding it."
            );
            storage.ReleaseLease(fixture.SystemId, job.JobId);
            Assert(
                other.AcquireLease(fixture.SystemId, "after-session"),
                "Once released, another session can take Full Access."
            );
            other.ReleaseLease(fixture.SystemId, "after-session");
        }
    }

    // Interrupted at each publication journal phase, then resumed by a restarted launcher.
    // An interruption injected after each journal phase. "publication-evidence-copy" is injected inside the per-file
    // try, so it acts as a failure of the first file after its copy: the loop goes on with the second file and the
    // evidence failure stops the publish afterwards, with both ZIPs copied. RunCommitJobResumeMidCopy covers a crash
    // between the copies.
    private static void RunCommitJobResumeEachPhase(string parent)
    {
        string[] phases =
        {
            "publication-prepared",
            "publication-evidence-copy",
            "publication-evidence-verified",
            "publication-manifest-committed",
            "publication-local-finalize",
        };
        for (int index = 0; index < phases.Length; index++)
        {
            string phase = phases[index];
            bool manifestWritten = index >= 3;
            PortableStorage storage;
            CommitJobFixture fixture = NewCommitJobFixture(
                parent,
                "commit-job-resume-" + index.ToString(CultureInfo.InvariantCulture),
                out storage
            );
            string before = CommitJobManifestHash(fixture),
                interrupted;
            using (storage)
            {
                StartCommitJob(storage, fixture);
                PortableStorage.FailAfterStageForTests = phase;
                PortableStorage.CommitJobRunResult paused;
                try
                {
                    paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
                }
                finally
                {
                    PortableStorage.FailAfterStageForTests = null;
                }
                interrupted = CommitJobManifestHash(fixture);
                Assert(
                    paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && paused.Job.Phase == "paused"
                        && paused.Job.Attempt == 1
                        && paused.Job.LastError.Contains("Injected interruption")
                        && !paused.Job.ManifestCommitted
                        && paused.NextRetryUtc == CommitJobClock.AddSeconds(30).ToString("o"),
                    phase + ": an interruption pauses the job and schedules the first retry."
                );
                Assert(
                    (interrupted != before) == manifestWritten && ReadOnlySeesCommit(fixture) == manifestWritten,
                    phase + ": Read-Only reads the old records until the records file is committed."
                );
                Assert(
                    CommitJobSharedZips(fixture).Length == (index == 0 ? 0 : 2),
                    phase + ": the evidence copied before the publish stopped is in the system folder."
                );
                Assert(
                    storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddSeconds(10))).Outcome
                        == PortableStorage.CommitJobRunOutcome.Waiting,
                    phase + ": a run before the retry is due waits."
                );
            }
            // The launcher restarts: disposing it closed the lock, and the job resumes under its own session.
            using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
            {
                restarted.Map(fixture.SystemId, fixture.Shared);
                PortableStorage.CommitJobRunResult resumed = restarted.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock.AddMinutes(1))
                );
                string after = CommitJobManifestHash(fixture);
                string[] zips = CommitJobSharedZips(fixture);
                Assert(
                    resumed.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && restarted.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None,
                    phase + ": the restarted launcher resumes and finishes the job. " + resumed.Message
                );
                Assert(
                    manifestWritten ? after == interrupted : after != before,
                    phase + ": the records file is written once."
                );
                Assert(
                    zips.Length == 2 && !zips.Any(zip => zip.Contains("_CONFLICT_")) && ReadOnlySeesCommit(fixture),
                    phase + ": the resume reuses the evidence already copied, with no duplicate ZIPs."
                );
                Assert(
                    resumed.Job.S3Result != null
                        && resumed.Job.S3Result.FinalManifestSha256 == after
                        && !File.Exists(
                            Path.Combine(
                                restarted.LocalWorkspacePath(fixture.SystemId),
                                "System",
                                "workspace-publication.json"
                            )
                        ),
                    phase + ": the job stored the final records hash and the publication journal was finished."
                );
                Assert(
                    restarted.AcquireLease(fixture.SystemId, "after-resume"),
                    phase + ": the finished job releases the lease."
                );
                restarted.ReleaseLease(fixture.SystemId, "after-resume");
            }
        }
    }

    private static void RunCommitJobLeaseLostMidCopy(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-lease-lost", out storage);
        using (storage)
        {
            string before = CommitJobManifestHash(fixture);
            PortableStorage.CommitJob job = StartCommitJob(storage, fixture);
            int copies = 0;
            PortableStorage.AfterPublicationEvidenceCopyForTests = relative =>
            {
                if (++copies == 1)
                    MoveCommitJobFence(fixture);
            };
            PortableStorage.CommitJobRunResult run;
            try
            {
                run = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.AfterPublicationEvidenceCopyForTests = null;
            }
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                    && run.Job.Phase == "stopped"
                    && !run.Job.ManifestCommitted
                    && run.Message.Length > 0,
                "A lease lost while evidence is copied stops the job. " + run.Message
            );
            Assert(
                CommitJobManifestHash(fixture) == before
                    && !ReadOnlySeesCommit(fixture)
                    && CommitJobSharedZips(fixture).Length == 1,
                "The job stops before the next file and before the records file."
            );
            PortableStorage.CommitJobLoadResult kept = storage.LoadCommitJob(fixture.SystemId);
            Assert(
                kept.Status == PortableStorage.CommitJobLoadStatus.Loaded
                    && kept.Job.JobId == job.JobId
                    && kept.Job.Phase == "stopped"
                    && storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1))).Outcome
                        == PortableStorage.CommitJobRunOutcome.Stopped
                    && CommitJobSharedZips(fixture).Length == 1
                    && CommitJobManifestHash(fixture) == before,
                "A stopped job is kept for the operator and never run again on its own."
            );
        }
    }

    private static void RunCommitJobFenceMovedWhilePaused(string parent)
    {
        // Still running (as after a sleep): the job holds the lock, and the fence moved meanwhile.
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-fence-held", out storage);
        using (storage)
        {
            string before = CommitJobManifestHash(fixture);
            StartCommitJob(storage, fixture);
            PortableStorage.BeforeCommitJobPublishForTests = systemId =>
            {
                throw new IOException("The network path was not found.");
            };
            PortableStorage.CommitJobRunResult paused;
            try
            {
                paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
            }
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused,
                "A network error pauses the job. " + paused.Message
            );
            MoveCommitJobFence(fixture);
            PortableStorage.CommitJobRunResult resumed = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(1))
            );
            Assert(
                resumed.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                    && CommitJobManifestHash(fixture) == before
                    && CommitJobSharedZips(fixture).Length == 0
                    && !ReadOnlySeesCommit(fixture),
                "A fence that moved while the job was paused stops it before the records file. " + resumed.Message
            );
        }

        // Restarted: the lock was closed, and another session took Full Access and let it go while the job was paused.
        fixture = NewCommitJobFixture(parent, "commit-job-fence-released", out storage);
        string released;
        PortableStorage.CommitJob releasedJob;
        using (storage)
        {
            released = CommitJobManifestHash(fixture);
            releasedJob = StartCommitJob(storage, fixture);
            PortableStorage.BeforeCommitJobPublishForTests = systemId =>
            {
                throw new IOException("The network path was not found.");
            };
            try
            {
                storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
            }
        }
        using (
            var other = new PortableStorage("DOMAIN\\other", Path.Combine(parent, "commit-job-fence-other", "m.json"))
        )
        {
            // The job's marker (BG-5) refuses a plain acquire, so the other session uses the audited take-over.
            other.MapReadOnly(fixture.SystemId, fixture.Shared);
            PortableStorage.PendingPublicationMarker marker;
            Assert(
                other.TryAcquireLease(
                    fixture.SystemId,
                    "other-workstation-session",
                    new PortableStorage.PendingPublicationTakeover
                    {
                        JobId = releasedJob.JobId,
                        Reason = "Synthetic take-over while the job's launcher is closed",
                    },
                    out marker
                ) == PortableStorage.LeaseAcquireOutcome.Acquired,
                "Another session can take Full Access while the job's launcher is closed."
            );
            other.ReleaseLease(fixture.SystemId, "other-workstation-session");
        }
        using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            restarted.Map(fixture.SystemId, fixture.Shared);
            PortableStorage.CommitJobRunResult resumed = restarted.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(1))
            );
            Assert(
                resumed.Outcome == PortableStorage.CommitJobRunOutcome.Stopped
                    && CommitJobManifestHash(fixture) == released
                    && CommitJobSharedZips(fixture).Length == 0
                    && Convert.ToString(CommitJobFence(fixture)["sessionId"]) == "other-workstation-session",
                "A resume after someone else had Full Access stops without taking the lease again. " + resumed.Message
            );
        }
    }

    private static void RunCommitJobPausesAndResumes(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-disk-full", out storage);
        using (storage)
        {
            string before = CommitJobManifestHash(fixture);
            StartCommitJob(storage, fixture);
            var failures = new Queue<Exception>(
                new Exception[]
                {
                    new IOException("The network path was not found."),
                    new UnauthorizedAccessException("Access to the path is denied."),
                    new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)),
                }
            );
            PortableStorage.BeforeCommitJobPublishForTests = systemId =>
            {
                if (failures.Count > 0)
                    throw failures.Dequeue();
            };
            try
            {
                DateTime now = CommitJobClock;
                PortableStorage.CommitJobRunResult first = storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(now)
                );
                Assert(
                    first.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && first.NextRetryUtc == now.AddSeconds(30).ToString("o"),
                    "The first network error retries after 30 seconds."
                );
                now = now.AddSeconds(30);
                PortableStorage.CommitJobRunResult second = storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(now)
                );
                Assert(
                    second.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && second.Job.Attempt == 2
                        && second.NextRetryUtc == now.AddMinutes(1).ToString("o"),
                    "The second error retries after a minute."
                );
                now = now.AddMinutes(1);
                PortableStorage.CommitJobRunResult full = storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(now)
                );
                PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
                Assert(
                    full.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && saved.Phase == "paused"
                        && saved.Attempt == 3
                        && saved.NextRetryUtc == now.AddMinutes(15).ToString("o")
                        && saved.LastError.StartsWith("Not enough disk space.", StringComparison.Ordinal)
                        && CommitJobManifestHash(fixture) == before,
                    "A full disk pauses the job for 15 minutes, and the pause is saved in the job."
                );
                Assert(
                    storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(now.AddMinutes(14))).Outcome
                        == PortableStorage.CommitJobRunOutcome.Waiting,
                    "The job waits out the disk-full pause."
                );
                // "Retry now" runs before the pause is over.
                PortableStorage.CommitJobWorkerOptions retryNow = CommitJobOptions(now.AddMinutes(14));
                retryNow.IgnoreRetryTime = true;
                PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(fixture.SystemId, retryNow);
                Assert(
                    done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && CommitJobManifestHash(fixture) != before
                        && CommitJobSharedZips(fixture).Length == 2
                        && ReadOnlySeesCommit(fixture),
                    "After the pause the job resumes and publishes. " + done.Message
                );
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
            }
        }
    }

    // A stop after the records file was committed resumes at the finish step with the stored counts.
    private static void RunCommitJobKeepsStoredResult(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-stored-result", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            int publishes = 0;
            bool finishFails = true;
            PortableStorage.BeforeCommitJobPublishForTests = systemId => publishes++;
            PortableStorage.BeforeCommitJobFinishForTests = systemId =>
            {
                if (finishFails)
                {
                    finishFails = false;
                    throw new IOException("The network path was not found.");
                }
            };
            try
            {
                PortableStorage.CommitJobRunResult paused = storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock)
                );
                string committed = CommitJobManifestHash(fixture);
                PortableStorage.CommitJob saved = storage.LoadCommitJob(fixture.SystemId).Job;
                Assert(
                    paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                        && saved.ManifestCommitted
                        && saved.S3Result.PublishedFiles == 2
                        && saved.S3Result.CompletedFiles == 2
                        && saved.S3Result.FinalManifestSha256 == committed,
                    "The publication result is saved in the job as soon as the publish returns."
                );
                PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock.AddMinutes(1))
                );
                Assert(
                    done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                        && publishes == 1
                        && done.Job.S3Result.PublishedFiles == 2
                        && done.Job.S3Result.CompletedFiles == 2
                        && CommitJobManifestHash(fixture) == committed
                        && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None,
                    "The resume finishes without publishing again and keeps the stored counts."
                );
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
                PortableStorage.BeforeCommitJobFinishForTests = null;
            }
        }
    }

    // A crash after the first of two evidence copies (outside the per-file error handling), then a resume from a
    // restarted launcher.
    private static void RunCommitJobResumeMidCopy(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-mid-copy", out storage);
        string before = CommitJobManifestHash(fixture);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            int copies = 0;
            PortableStorage.AfterPublicationEvidenceCopyForTests = relative =>
            {
                if (++copies == 1)
                    throw new IOException("Injected crash after evidence copy 1.");
            };
            PortableStorage.CommitJobRunResult paused;
            try
            {
                paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.AfterPublicationEvidenceCopyForTests = null;
            }
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && paused.Job.LastError.Contains("Injected crash after evidence copy 1")
                    && !paused.Job.ManifestCommitted,
                "A crash between evidence copies pauses the job. " + paused.Message
            );
            Assert(
                CommitJobSharedZips(fixture).Length == 1
                    && CommitJobManifestHash(fixture) == before
                    && !ReadOnlySeesCommit(fixture),
                "After the crash one ZIP is in the system folder and Read-Only still reads the old records."
            );
        }
        using (var restarted = new PortableStorage("DOMAIN\\" + fixture.SystemId, fixture.Cache))
        {
            restarted.Map(fixture.SystemId, fixture.Shared);
            PortableStorage.CommitJobRunResult resumed = restarted.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(1))
            );
            string[] zips = CommitJobSharedZips(fixture);
            Assert(
                resumed.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && zips.Length == 2
                    && !zips.Any(zip => zip.Contains("_CONFLICT_"))
                    && CommitJobManifestHash(fixture) != before
                    && resumed.Job.S3Result.FinalManifestSha256 == CommitJobManifestHash(fixture)
                    && ReadOnlySeesCommit(fixture),
                "The resume copies the remaining ZIP once, with no conflict copies, and writes the records. "
                    + resumed.Message
            );
        }
    }

    // A failure that is not a file or network error, after the records file was written, pauses the job instead of
    // failing it, inside the publish and in the finish step; the next run completes it.
    private static void RunCommitJobResumesAfterManifestError(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-after-manifest", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = "publication-manifest-committed";
            PortableStorage.FailAfterErrorForTests = stage => new InvalidDataException(
                "Injected validation error after " + stage + "."
            );
            PortableStorage.CommitJobRunResult paused;
            try
            {
                paused = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
                PortableStorage.FailAfterErrorForTests = null;
            }
            string committed = CommitJobManifestHash(fixture);
            Assert(
                paused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && paused.Job.Phase == "paused"
                    && !paused.Job.ManifestCommitted
                    && ReadOnlySeesCommit(fixture),
                "A non-file error after the records file was written pauses the job. " + paused.Message
            );
            bool finishFails = true;
            PortableStorage.BeforeCommitJobFinishForTests = systemId =>
            {
                if (finishFails)
                {
                    finishFails = false;
                    throw new InvalidOperationException("Injected error in the finish step.");
                }
            };
            PortableStorage.CommitJobRunResult finishPaused;
            PortableStorage.CommitJobRunResult done;
            try
            {
                finishPaused = storage.RunCommitJobOnce(
                    fixture.SystemId,
                    CommitJobOptions(CommitJobClock.AddMinutes(1))
                );
                done = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddMinutes(5)));
            }
            finally
            {
                PortableStorage.BeforeCommitJobFinishForTests = null;
            }
            Assert(
                finishPaused.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && finishPaused.Job.ManifestCommitted
                    && finishPaused.Job.S3Result.FinalManifestSha256 == committed,
                "A non-file error in the finish step pauses the job and keeps its result. " + finishPaused.Message
            );
            string[] zips = CommitJobSharedZips(fixture);
            Assert(
                done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && CommitJobManifestHash(fixture) == committed
                    && zips.Length == 2
                    && !zips.Any(zip => zip.Contains("_CONFLICT_"))
                    && storage.LoadCommitJob(fixture.SystemId).Status == PortableStorage.CommitJobLoadStatus.None,
                "The job then completes without writing the records file again. " + done.Message
            );
            Assert(
                storage.AcquireLease(fixture.SystemId, "after-manifest-error"),
                "The completed job released its lease."
            );
            storage.ReleaseLease(fixture.SystemId, "after-manifest-error");
        }
    }

    // A full disk while evidence is copied is reported as a full disk, through the evidence failure the copy loop
    // throws; an evidence file that keeps failing validation fails the job at the end of the retry table.
    private static void RunCommitJobEvidenceFailures(string parent)
    {
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-evidence-disk-full", out storage);
        using (storage)
        {
            string before = CommitJobManifestHash(fixture);
            StartCommitJob(storage, fixture);
            PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
            PortableStorage.FailAfterErrorForTests = stage => new IOException(
                "There is not enough space on the disk.",
                unchecked((int)0x80070070)
            );
            PortableStorage.CommitJobRunResult full;
            try
            {
                full = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock));
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
                PortableStorage.FailAfterErrorForTests = null;
            }
            Assert(
                full.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && full.NextRetryUtc == CommitJobClock.Add(PortableStorage.CommitJobDiskFullDelay).ToString("o")
                    && full.Job.LastError.StartsWith("Not enough disk space.", StringComparison.Ordinal)
                    && CommitJobManifestHash(fixture) == before,
                "A full disk during an evidence copy pauses the job for the disk-full delay. " + full.Message
            );
            PortableStorage.CommitJobRunResult done = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock.AddMinutes(15))
            );
            Assert(
                done.Outcome == PortableStorage.CommitJobRunOutcome.Completed
                    && CommitJobSharedZips(fixture).Length == 2
                    && ReadOnlySeesCommit(fixture),
                "After the disk-full pause the job resumes and publishes. " + done.Message
            );
        }

        fixture = NewCommitJobFixture(parent, "commit-job-evidence-unverified", out storage);
        using (storage)
        {
            string before = CommitJobManifestHash(fixture);
            StartCommitJob(storage, fixture);
            PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock);
            options.IgnoreRetryTime = true;
            var outcomes = new List<PortableStorage.CommitJobRunOutcome>();
            PortableStorage.FailAfterErrorForTests = stage => new InvalidDataException(
                "A locally prepared evidence file changed before transfer."
            );
            try
            {
                for (int attempt = 1; attempt <= 6; attempt++)
                {
                    PortableStorage.FailAfterStageForTests = "publication-evidence-copy";
                    outcomes.Add(storage.RunCommitJobOnce(fixture.SystemId, options).Outcome);
                }
            }
            finally
            {
                PortableStorage.FailAfterStageForTests = null;
                PortableStorage.FailAfterErrorForTests = null;
            }
            PortableStorage.CommitJobLoadResult kept = storage.LoadCommitJob(fixture.SystemId);
            Assert(
                outcomes.Take(5).All(outcome => outcome == PortableStorage.CommitJobRunOutcome.Paused)
                    && outcomes[5] == PortableStorage.CommitJobRunOutcome.Failed
                    && kept.Status == PortableStorage.CommitJobLoadStatus.Loaded
                    && kept.Job.Phase == "failed"
                    && kept.Job.LastError.Contains("changed before transfer")
                    && CommitJobManifestHash(fixture) == before
                    && !ReadOnlySeesCommit(fixture),
                "An evidence validation failure pauses through the retry table, then fails the job before the records file. "
                    + String.Join(",", outcomes)
            );
            Assert(storage.AcquireLease(fixture.SystemId, "after-unverified"), "A failed job releases its lease.");
            storage.ReleaseLease(fixture.SystemId, "after-unverified");
        }
    }

    private static void RunCommitJobTerminalOutcomes(string parent)
    {
        using (
            var unmapped = new PortableStorage(
                "DOMAIN\\unmapped",
                Path.Combine(parent, "commit-job-unmapped", "m.json")
            )
        )
            Assert(
                unmapped.RunCommitJobOnce("commit-job-unmapped", null).Outcome
                    == PortableStorage.CommitJobRunOutcome.NotMapped,
                "A system that is not mapped is reported, not run."
            );

        // The records file in the system folder changed after the local copy was taken.
        PortableStorage storage;
        CommitJobFixture fixture = NewCommitJobFixture(parent, "commit-job-base-moved", out storage);
        using (storage)
        {
            Assert(
                storage.RunCommitJobOnce(fixture.SystemId, null).Outcome == PortableStorage.CommitJobRunOutcome.NoJob,
                "A system without a job reports no job."
            );
            StartCommitJob(storage, fixture);
            using (
                var writer = new PortableStorage(
                    "DOMAIN\\writer",
                    Path.Combine(parent, "commit-job-base-writer", "m.json")
                )
            )
            {
                writer.Map(fixture.SystemId, fixture.Shared);
                writer.SaveManifest(fixture.SystemId, Database("newer-records@example.test"));
            }
            string moved = CommitJobManifestHash(fixture);
            PortableStorage.CommitJobRunResult run = storage.RunCommitJobOnce(
                fixture.SystemId,
                CommitJobOptions(CommitJobClock)
            );
            Assert(
                run.Outcome == PortableStorage.CommitJobRunOutcome.NeedsReconciliation
                    && storage.LoadCommitJob(fixture.SystemId).Job.Phase == "needs-reconciliation"
                    && CommitJobManifestHash(fixture) == moved
                    && CommitJobSharedZips(fixture).Length == 0,
                "A changed records file ends the job as needs reconciliation and writes nothing. " + run.Message
            );
            Assert(
                storage.AcquireLease(fixture.SystemId, "reconcile-session"),
                "A job that needs reconciliation releases its lease for the next interactive session."
            );
            storage.ReleaseLease(fixture.SystemId, "reconcile-session");
        }

        // A validation error fails the job; a busy storage slot pauses it; an unreadable job is left alone.
        fixture = NewCommitJobFixture(parent, "commit-job-failed", out storage);
        using (storage)
        {
            StartCommitJob(storage, fixture);
            SemaphoreSlim slot = storage.StorageQueue(fixture.SystemId);
            slot.Wait();
            PortableStorage.CommitJobRunResult busy;
            try
            {
                PortableStorage.CommitJobWorkerOptions options = CommitJobOptions(CommitJobClock);
                options.SlotWait = TimeSpan.Zero;
                busy = storage.RunCommitJobOnce(fixture.SystemId, options);
            }
            finally
            {
                slot.Release();
            }
            Assert(
                busy.Outcome == PortableStorage.CommitJobRunOutcome.Paused
                    && busy.Message.Contains("busy")
                    && CommitJobSharedZips(fixture).Length == 0,
                "The job waits for the system's storage slot, the one HTTP workspace-publish takes, and pauses while it is taken."
            );
            PortableStorage.BeforeCommitJobPublishForTests = systemId =>
            {
                throw new InvalidDataException("The stored Commit request failed validation.");
            };
            PortableStorage.CommitJobRunResult failed;
            try
            {
                failed = storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddMinutes(1)));
            }
            finally
            {
                PortableStorage.BeforeCommitJobPublishForTests = null;
            }
            Assert(
                failed.Outcome == PortableStorage.CommitJobRunOutcome.Failed
                    && storage.LoadCommitJob(fixture.SystemId).Job.Phase == "failed"
                    && storage.RunCommitJobOnce(fixture.SystemId, CommitJobOptions(CommitJobClock.AddHours(1))).Outcome
                        == PortableStorage.CommitJobRunOutcome.Failed
                    && CommitJobSharedZips(fixture).Length == 0,
                "A validation error fails the job; the job is kept and not run again."
            );
            string jobPath = storage.CommitJobPath(fixture.SystemId);
            byte[] unreadable = Encoding.ASCII.GetBytes("not a protected job");
            File.WriteAllBytes(jobPath, unreadable);
            PortableStorage.CommitJobRunResult report = storage.RunCommitJobOnce(fixture.SystemId, null);
            Assert(
                report.Outcome == PortableStorage.CommitJobRunOutcome.Unreadable
                    && report.Message.Length > 0
                    && File.ReadAllBytes(jobPath).SequenceEqual(unreadable),
                "A job that cannot be unprotected is reported and left untouched."
            );
            storage.DeleteCommitJob(fixture.SystemId);
        }
    }

    private static PortableStorage ChangedEvidenceStorage(string parent, string systemId, out string shared)
    {
        shared = Path.Combine(parent, systemId + "-share");
        Directory.CreateDirectory(shared);
        var storage = new PortableStorage("DOMAIN\\" + systemId, Path.Combine(parent, systemId, "mappings.json"));
        Assert(
            storage.MapForFullSession(systemId, shared, systemId + "-session"),
            "The changed-evidence test requires its own isolated editor lease."
        );
        storage.PublishWorkspace(systemId, ChangedEvidenceRequest());
        return storage;
    }

    private static byte[] ChangedEvidenceRequest(params object[] artifacts)
    {
        var database = (Dictionary<string, object>)Json.DeserializeObject(Database("changed@example.mil"));
        var user = (Dictionary<string, object>)((object[])database["users"])[0];
        user["last"] = "Test";
        user["first"] = "User";
        user["artifacts"] = artifacts;
        return Encoding.UTF8.GetBytes(
            Json.Serialize(new Dictionary<string, object> { { "database", database }, { "csv", "changed" } })
        );
    }

    // True when any file in the system folder's organization tree holds these PDF bytes, loose or zipped.
    private static bool ShareHoldsPdf(string shared, byte[] pdf)
    {
        string organizations = Path.Combine(shared, "Organizations"),
            expected = Sha256(pdf);
        if (!Directory.Exists(organizations))
            return false;
        foreach (string file in Directory.EnumerateFiles(organizations, "*", SearchOption.AllDirectories))
        {
            byte[] bytes = File.ReadAllBytes(file);
            if (Sha256(bytes) == expected)
                return true;
            if (!file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                continue;
            using (var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
                foreach (ZipArchiveEntry entry in archive.Entries)
                    using (Stream input = entry.Open())
                    using (var copy = new MemoryStream())
                    {
                        input.CopyTo(copy);
                        if (Sha256(copy.ToArray()) == expected)
                            return true;
                    }
        }
        return false;
    }
}

public sealed class FakeOutlookFolder
{
    public FakeOutlookFolder(string name, params FakeOutlookFolder[] children)
    {
        Name = name;
        Folders = new FakeOutlookFolders(children);
    }

    public string Name { get; private set; }
    public FakeOutlookFolders Folders { get; private set; }
}

public sealed class FakeOutlookFolders
{
    private readonly FakeOutlookFolder[] children;

    public FakeOutlookFolders(FakeOutlookFolder[] children)
    {
        this.children = children;
    }

    public FakeOutlookFolder Item(object name)
    {
        FakeOutlookFolder match = children.FirstOrDefault(child => child.Name == Convert.ToString(name));
        if (match == null)
            throw new System.Runtime.InteropServices.COMException(
                "The attempted operation failed. An object could not be found."
            );
        return match;
    }
}
