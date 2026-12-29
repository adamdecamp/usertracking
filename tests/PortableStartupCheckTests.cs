using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// The start-up audit check remembers a complete verification. Before, a start that found no usable checkpoint read the
// whole audit history and saved nothing, so the first audited action of the run read all of it again, and a start whose
// older files no longer matched the remembered lengths and times read all of it on every start. The audit entries are
// synthetic.
internal static partial class PortableStorageTests
{
    private static Dictionary<string, object> AuditCheckpointEnvelope(string cacheDirectory)
    {
        string path = Directory
            .EnumerateFiles(cacheDirectory, "verified-audit-head.cache", SearchOption.AllDirectories)
            .Single();
        byte[] entropy = (byte[])
            typeof(PortableStorage)
                .GetMethod("AuditCheckpointEntropy", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, null);
        return (Dictionary<string, object>)
            Json.DeserializeObject(
                Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser)
                )
            );
    }

    private static void RunStartupAuditCheckpoint(string parent)
    {
        string folder = Path.Combine(parent, "startup-audit"),
            cacheDirectory = Path.Combine(parent, "startup-audit-cache"),
            cache = Path.Combine(cacheDirectory, "mappings.json"),
            auditDirectory = Path.Combine(folder, "System", "Audit Logs"),
            anchorPath = Path.Combine(auditDirectory, "head-anchors.jsonl"),
            genesis = new string('0', 64);
        Directory.CreateDirectory(auditDirectory);
        Directory.CreateDirectory(cacheDirectory);
        MethodInfo startupCheck = typeof(PortableStorage).GetMethod(
            "VerifyAuditChainForStartup",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        using (var storage = new PortableStorage("DOMAIN\\audit-tester", cache))
        {
            storage.Map("startup-audit", folder);
            var probes = new List<string>();
            // Runs the start-up audit check and tells whether it used the checkpoint; the share reads are in probes.
            Func<bool> startup = delegate
            {
                probes.Clear();
                PortableStorage.AuditShareProbeForTests = delegate(string probe)
                {
                    lock (probes)
                        probes.Add(probe);
                };
                try
                {
                    object state = startupCheck.Invoke(storage, new object[] { auditDirectory });
                    return (bool)state.GetType().GetField("Incremental").GetValue(state);
                }
                finally
                {
                    PortableStorage.AuditShareProbeForTests = null;
                }
            };
            Func<string[]> checkpoints = () =>
                Directory
                    .EnumerateFiles(cacheDirectory, "verified-audit-head.cache", SearchOption.AllDirectories)
                    .ToArray();
            Func<string, bool> statted = name => probes.Contains("stat:" + name);

            Assert(
                !startup()
                    && checkpoints().Length == 0
                    && !File.Exists(Path.Combine(auditDirectory, "audit-chain.lock")),
                "A start-up check of an empty audit history saves no checkpoint and makes no lock file."
            );

            Dictionary<string, object> previous = null;
            for (int day = 1; day <= 3; day++)
            for (int index = 1; index <= 2; index++)
                previous = WriteSyntheticAuditEntry(
                    auditDirectory,
                    previous,
                    new DateTime(2020, 1, day, 9, index, 0, DateTimeKind.Utc),
                    String.Format(CultureInfo.InvariantCulture, "OLD ACTION {0}{1}", day, index)
                );
            string oldest = "audit-2020-01-01.jsonl",
                middle = "audit-2020-01-02.jsonl",
                oldestPath = Path.Combine(auditDirectory, oldest);

            // No checkpoint on this computer: the whole history is read, and now remembered.
            Assert(
                !startup() && statted(oldest) && statted(middle) && checkpoints().Length == 1,
                "The first start-up check reads the whole audit history and saves the checkpoint. Share reads: "
                    + String.Join(", ", probes.ToArray())
            );
            Dictionary<string, object> saved = AuditCheckpointEnvelope(cacheDirectory);
            Assert(
                Convert.ToInt64(saved["entries"]) == 6
                    && Convert.ToString(saved["headHash"]) == Convert.ToString(previous["entryHash"])
                    && Convert.ToString(saved["anchorHash"]) == genesis
                    && ((object[])saved["files"]).Length == 3
                    && Convert.ToString(saved["fullVerifiedAtUtc"]).Length > 0,
                "The saved checkpoint is the verified chain: its entries, head, files and the time of the complete check."
            );
            Assert(startup(), "The next start-up check uses the checkpoint the first one saved.");

            // The first audited action after that start reads today's file only, not the history again.
            probes.Clear();
            PortableStorage.AuditShareProbeForTests = delegate(string probe)
            {
                lock (probes)
                    probes.Add(probe);
            };
            try
            {
                storage.AppendAudit("startup-audit", "FIRST ACTION");
            }
            finally
            {
                PortableStorage.AuditShareProbeForTests = null;
            }
            Assert(
                !statted(oldest)
                    && !statted(middle)
                    && probes.Count(probe => probe.StartsWith("list:", StringComparison.Ordinal)) == 1
                    && File.Exists(anchorPath)
                    && storage.VerifyAuditLogs("startup-audit").Contains("\"entries\":7"),
                "The first audited action after a complete start-up check does not read the history again. Share reads: "
                    + String.Join(", ", probes.ToArray())
            );
            string anchorHash = Convert.ToString(AuditCheckpointEnvelope(cacheDirectory)["anchorHash"]);
            Assert(anchorHash != genesis, "The append remembers the anchor it wrote.");

            // An older file whose time no longer matches (its bytes do): one complete check, then the checkpoint is good
            // again. Before, every start read the whole history until the weekly complete check.
            File.SetLastWriteTimeUtc(oldestPath, File.GetLastWriteTimeUtc(oldestPath).AddSeconds(2));
            Assert(!startup(), "A changed time on an older audit file makes start-up read the whole history.");
            Assert(
                startup() && Convert.ToString(AuditCheckpointEnvelope(cacheDirectory)["anchorHash"]) == anchorHash,
                "After that complete check the checkpoint holds the files' new times and the same anchor."
            );

            // A changed older file is refused, and the refused check saves nothing.
            byte[] intact = File.ReadAllBytes(oldestPath);
            File.WriteAllText(
                oldestPath,
                Encoding.UTF8.GetString(intact).Replace("OLD ACTION 11", "OLD ACTION 19"),
                new UTF8Encoding(false)
            );
            byte[] checkpointBefore = File.ReadAllBytes(checkpoints().Single());
            bool refused = false;
            try
            {
                startup();
            }
            catch (TargetInvocationException error)
            {
                refused = error.InnerException is InvalidDataException;
            }
            Assert(
                refused && File.ReadAllBytes(checkpoints().Single()).SequenceEqual(checkpointBefore),
                "A start-up check that refuses a changed audit file leaves the checkpoint as it was."
            );
            File.WriteAllBytes(oldestPath, intact);
            Assert(
                !startup() && startup(),
                "With the file restored, one complete check makes the checkpoint good again."
            );

            // Entries another computer wrote: no checkpoint matches, at start-up or under the lock. The complete check
            // saves one that still holds the anchor this Windows user last verified, so a missing anchor log is refused.
            WriteSyntheticAuditEntry(
                auditDirectory,
                LastAuditEntry(auditDirectory),
                DateTimeOffset
                    .Parse(
                        Convert.ToString(LastAuditEntry(auditDirectory)["timestampUtc"]),
                        CultureInfo.InvariantCulture
                    )
                    .UtcDateTime.AddTicks(1),
                "WRITTEN ELSEWHERE"
            );
            Assert(!startup(), "Entries written elsewhere make start-up read the whole history.");
            saved = AuditCheckpointEnvelope(cacheDirectory);
            Assert(
                Convert.ToInt64(saved["entries"]) == 8 && Convert.ToString(saved["anchorHash"]) == anchorHash,
                "The checkpoint saved at start-up keeps the anchor this Windows user last verified."
            );
            Assert(startup(), "The next start-up check uses it.");
            byte[] anchors = File.ReadAllBytes(anchorPath);
            File.Delete(anchorPath);
            bool missingAnchorRefused = false;
            try
            {
                storage.AppendAudit("startup-audit", "ANCHOR LOG MISSING");
            }
            catch (InvalidDataException)
            {
                missingAnchorRefused = true;
            }
            Assert(
                missingAnchorRefused,
                "An audited action after such a start still refuses an anchor log that is gone."
            );
            File.WriteAllBytes(anchorPath, anchors);
            storage.AppendAudit("startup-audit", "ANCHOR LOG BACK");
            Assert(
                storage.VerifyAuditLogs("startup-audit").Contains("\"anchoredEntries\":9"),
                "With the anchor log back, the next action is written and anchored."
            );
        }
    }
}
