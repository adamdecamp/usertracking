using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

// Outlook intake and open SAAR requests (O-1): the copy-name rebuild against the shared vectors, routing into the
// local New SAARs folder, the stored-copy skip, the duplicate index, the sender-hold release path, an unreadable
// working database, organizations whose copy-name part is not their (ORG) token, an unlistable New SAARs folder,
// and no system-folder writes. All names, emails and files are synthetic.
internal static partial class PortableStorageTests
{
    internal static void RunOutlookSaarRequests(string parent)
    {
        RunSaarCopyNameVectors();
        RunOutlookSaarRouting(parent);
        RunOutlookSaarUnreadableDatabase(parent);
        RunOutlookSaarUnusualOrganizations(parent);
        RunOutlookSaarUnlistableFolder(parent);
    }

    // tests/fixtures/saar/copy-name-vectors.json, embedded by scripts/Test-PortableStorage.ps1 byte for byte, is the
    // same file the TypeScript matcher's tests read.
    private static Dictionary<string, object> SaarCopyNameVectors()
    {
        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SaarCopyNameVectors.json"))
        {
            Assert(stream != null, "The shared SAAR copy-name vectors must be embedded in the test build.");
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                return (Dictionary<string, object>)Json.DeserializeObject(reader.ReadToEnd());
        }
    }

    private static string VectorPrefix(object person)
    {
        var fields = (Dictionary<string, object>)person;
        return PortableStorage.SaarCopyNamePrefix(
            (string)fields["last"],
            (string)fields["first"],
            (string)fields["organization"]
        );
    }

    private static void RunSaarCopyNameVectors()
    {
        Dictionary<string, object> vectors = SaarCopyNameVectors();
        object[] names = (object[])vectors["names"];
        Assert(names.Length >= 10, "The shared vectors list every copy-name case.");
        foreach (Dictionary<string, object> vector in names.Cast<Dictionary<string, object>>())
        {
            string prefix = VectorPrefix(vector["person"]),
                expected = (string)vector["name"];
            Assert(
                prefix + (string)vector["copy"] == expected,
                "The C# copy-name rebuild must give " + expected + ", not " + prefix + (string)vector["copy"] + "."
            );
            Assert(PortableStorage.MatchesSaarCopyName(expected, prefix), expected + " must match its own request.");
        }
        var matches = (Dictionary<string, object>)vectors["matches"];
        string own = VectorPrefix(matches["person"]);
        object[] recognized = (object[])matches["recognized"],
            notRecognized = (object[])matches["notRecognized"];
        Assert(recognized.Length > 0 && notRecognized.Length > 0, "The shared vectors have both kinds of name.");
        foreach (string name in recognized.Cast<string>())
            Assert(PortableStorage.MatchesSaarCopyName(name, own), name + " must be recognized as a copy name.");
        foreach (string name in notRecognized.Cast<string>())
            Assert(!PortableStorage.MatchesSaarCopyName(name, own), name + " must not be recognized as a copy name.");
        // Where .NET and JavaScript differ, the C# match gives the TypeScript matcher's answer (each checked against
        // app/domain/saar-request-returns.ts): JavaScript's trim set, its toLowerCase (the Kelvin sign lowers to k,
        // a dotted capital I does not fold) and its case-insensitive regex (which never folds the Kelvin sign).
        string kirk = PortableStorage.SaarCopyNamePrefix("Kirk", "Jane", "ABC");
        Assert(
            PortableStorage.MatchesSaarCopyName("Doe_Jane_(ABC)_SAAR_copy_02.pdf\n", own)
                && PortableStorage.MatchesSaarCopyName("rework-Doe_Jane_(ABC)_SAAR_copy_02.pdf", own)
                && !PortableStorage.MatchesSaarCopyName("REWOR\u212A_Doe_Jane_(ABC)_SAAR_copy_02.pdf", own)
                && !PortableStorage.MatchesSaarCopyName("Doe_Jane_(ABC)_SAAR_copy_02.pdf", null)
                && PortableStorage.MatchesSaarCopyName("\u212Airk_Jane_(ABC)_SAAR_copy_02.pdf", kirk)
                && !PortableStorage.MatchesSaarCopyName("K\u0130rk_Jane_(ABC)_SAAR_copy_02.pdf", kirk)
                && PortableStorage.MatchesSaarCopyName("kirk_jane_(abc)_saar_copy_02_r1A.pdf", kirk)
                && PortableStorage.MatchesSaarCopyName("\uFEFFKirk_Jane_(ABC)_SAAR_copy_02.pdf\u00A0", kirk)
                && !PortableStorage.MatchesSaarCopyName("\u0085Kirk_Jane_(ABC)_SAAR_copy_02.pdf", kirk),
            "The C# match must give the TypeScript matcher's answer where .NET and JavaScript differ."
        );
        Assert(
            !PortableStorage.OutlookSaarCopyNamed(
                new OutlookRecordedIndex { Unreadable = true },
                "Doe_Jane_(ABC)_SAAR_copy_02.pdf"
            )
                && PortableStorage.OutlookSaarCopyOwner(
                    new OutlookRecordedIndex { Unreadable = true },
                    new string('a', 64)
                ) == null,
            "With no open requests read, no attachment is routed or skipped as a stored copy."
        );
    }

    private static Dictionary<string, object> OutlookSaarRun(
        PortableStorage storage,
        string systemId,
        string sender,
        params OutlookIntakeMessage[] messages
    )
    {
        return (Dictionary<string, object>)
            Json.DeserializeObject(storage.ProcessOutlookIntake(systemId, "RAPTOR Intake", messages, new[] { sender }));
    }

    private static Dictionary<string, object> OutlookSaarEntry(
        Dictionary<string, object> result,
        string key,
        string name
    )
    {
        return ((object[])result[key])
            .Cast<Dictionary<string, object>>()
            .FirstOrDefault(entry => Convert.ToString(entry["filename"]) == name);
    }

    private static void RunOutlookSaarRouting(string parent)
    {
        string shared = Path.Combine(parent, "outlook-saar-share"),
            cache = Path.Combine(parent, "outlook-saar", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\outlook-saar", cache))
        {
            Assert(storage.MapForFullSession("osr", shared, "osr-session"), "The routing test needs its own lease.");
            storage.CreateOrganization("osr", "GOV");
            const string sender = "vivian.shaw@example.mil";
            byte[] stored = TaggedPdf("stored copy one"),
                returned = TaggedPdf("returned copy two"),
                canonical = TaggedPdf("canonical saar"),
                stranger = TaggedPdf("other person copy"),
                held = TaggedPdf("held copy three");
            // Two open requests for the same person make the copy name ambiguous; it still counts as a match.
            CommitDatabase(
                storage,
                "osr",
                DatabaseWithRequests(
                    sender,
                    RouteSaarRequest("req-open", "open", Sha256(stored)),
                    RouteSaarRequest("req-second", "open"),
                    RouteSaarRequest("req-closed", "closed")
                )
            );
            string workspace = (string)InvokePrivate(storage, "LocalWorkspaceRoot", "osr"),
                root = Path.Combine(workspace, "Organizations", "GOV"),
                newSaars = Path.Combine(root, "GOV New SAARs");
            const string copyName = "Hale_Robin_(GOV)_SAAR_copy_02.pdf",
                storedName = "Hale_Robin_(GOV)_SAAR_copy_01.pdf",
                canonicalName = "Shaw_Vivian_(GOV)_GEN_SAAR_01DEC2026.pdf",
                strangerName = "Doe_Jane_(GOV)_SAAR_copy_02.pdf",
                heldName = "Hale_Robin_(GOV)_SAAR_copy_03.pdf";
            ShareTouchProbe.Start();
            Dictionary<string, object> first = OutlookSaarRun(
                storage,
                "osr",
                sender,
                FakeOutlookMessage("<copy@example.test>", sender, copyName, returned),
                FakeOutlookMessage("<stored@example.test>", sender, storedName, stored),
                FakeOutlookMessage("<canonical@example.test>", sender, canonicalName, canonical),
                FakeOutlookMessage("<stranger@example.test>", sender, strangerName, stranger),
                FakeOutlookMessage("<held@example.test>", "unknown@example.test", heldName, held)
            );
            Dictionary<string, object> routed = OutlookSaarEntry(first, "saved", copyName),
                storedSkip = OutlookSaarEntry(first, "skipped", storedName),
                canonicalSaved = OutlookSaarEntry(first, "saved", canonicalName),
                strangerSaved = OutlookSaarEntry(first, "saved", strangerName),
                heldEntry = OutlookSaarEntry(first, "skipped", heldName);
            Assert(
                routed != null
                    && Equals(routed["newSaars"], true)
                    && (string)routed["organization"] == "GOV"
                    && File.ReadAllBytes(Path.Combine(newSaars, copyName)).SequenceEqual(returned)
                    && !File.Exists(Path.Combine(root, copyName)),
                "A copy name of an open SAAR request is written to GOV New SAARs, not the organization folder: "
                    + Json.Serialize(first)
            );
            Assert(
                storedSkip != null
                    && Equals(storedSkip["recorded"], true)
                    && Convert.ToString(storedSkip["reason"])
                        == "Already a copy on the SAAR request for Robin Hale (GOV). This exact PDF is already stored on that request, so it was not copied."
                    && !File.Exists(Path.Combine(newSaars, storedName))
                    && !File.Exists(Path.Combine(root, storedName)),
                "An exact copy already stored on an open request is skipped: " + Json.Serialize(storedSkip)
            );
            Assert(
                canonicalSaved != null
                    && !canonicalSaved.ContainsKey("newSaars")
                    && File.Exists(Path.Combine(root, canonicalName))
                    && strangerSaved != null
                    && !strangerSaved.ContainsKey("newSaars")
                    && File.Exists(Path.Combine(root, strangerName))
                    && !File.Exists(Path.Combine(newSaars, strangerName)),
                "A canonical SAAR, and a copy name of no open request, still go to the organization folder for Sync."
            );
            Assert(
                heldEntry != null && heldEntry.ContainsKey("held") && !File.Exists(Path.Combine(newSaars, heldName)),
                "A copy name from an unknown sender is still held in Needs Attention."
            );

            // A re-sent identical copy, by name or by content, is a duplicate of the file already waiting.
            Dictionary<string, object> second = OutlookSaarRun(
                storage,
                "osr",
                sender,
                FakeOutlookMessage("<again@example.test>", sender, "Hale_Robin_(GOV)_SAAR_copy_02 (1).pdf", returned),
                FakeOutlookMessage("<again2@example.test>", sender, copyName, returned)
            );
            Dictionary<string, object> again = OutlookSaarEntry(
                    second,
                    "skipped",
                    "Hale_Robin_(GOV)_SAAR_copy_02 (1).pdf"
                ),
                againSame = OutlookSaarEntry(second, "skipped", copyName);
            Assert(
                ((object[])second["saved"]).Length == 0
                    && again != null
                    && Equals(again["duplicate"], true)
                    && Convert.ToString(again["reason"])
                        == "Duplicate: this exact PDF is already waiting in GOV New SAARs as "
                            + copyName
                            + ", so it was not copied again."
                    && againSame != null
                    && Equals(againSame["duplicate"], true)
                    && !File.Exists(Path.Combine(newSaars, "Hale_Robin_(GOV)_SAAR_copy_02 (1).pdf"))
                    && Directory.GetFiles(newSaars).Length == 1,
                "A re-sent copy is skipped as already waiting in New SAARs: " + Json.Serialize(second)
            );

            // A different file under a name already waiting in New SAARs is held, with New SAARs wording.
            Dictionary<string, object> third = OutlookSaarRun(
                storage,
                "osr",
                sender,
                FakeOutlookMessage("<conflict@example.test>", sender, copyName, TaggedPdf("a different copy two"))
            );
            Dictionary<string, object> conflict = OutlookSaarEntry(third, "skipped", copyName);
            Assert(
                conflict != null
                    && conflict.ContainsKey("held")
                    && Convert.ToString(conflict["reason"])
                        == "A different file with this name is already waiting in GOV New SAARs. Handle it in SAAR Requests first, then choose Retry."
                    && File.ReadAllBytes(Path.Combine(newSaars, copyName)).SequenceEqual(returned),
                "A name clash in New SAARs is held and leaves the waiting file alone: " + Json.Serialize(third)
            );
            // The sender-hold release path runs the same check: a copy name goes to New SAARs.
            string heldId = Convert.ToString(heldEntry["held"]);
            var released =
                (Dictionary<string, object>)
                    Json.DeserializeObject(
                        storage.OutlookIntakeHeld(
                            "osr",
                            "POST",
                            Encoding.UTF8.GetBytes(
                                Json.Serialize(
                                    new Dictionary<string, object> { { "id", heldId }, { "organization", "GOV" } }
                                )
                            )
                        )
                    );
            var assigned = (Dictionary<string, object>)released["assigned"];
            Assert(
                (string)assigned["filename"] == heldName
                    && Equals(assigned["newSaars"], true)
                    && File.ReadAllBytes(Path.Combine(newSaars, heldName)).SequenceEqual(held)
                    && !File.Exists(Path.Combine(root, heldName)),
                "A held copy name released by the operator goes to GOV New SAARs: " + Json.Serialize(released)
            );

            // A held attachment whose bytes became a stored copy meanwhile is not copied anywhere.
            byte[] late = TaggedPdf("stored after hold");
            const string lateName = "Hale_Robin_(GOV)_SAAR_copy_04.pdf";
            Dictionary<string, object> fourth = OutlookSaarRun(
                storage,
                "osr",
                sender,
                FakeOutlookMessage("<late@example.test>", "unknown@example.test", lateName, late)
            );
            string lateId = Convert.ToString(OutlookSaarEntry(fourth, "skipped", lateName)["held"]);
            // The only system-folder operation is the immediate audit line each check and release already wrote.
            string auditLogs = Path.Combine(shared, "System", "Audit Logs");
            string[] touches = ShareTouchProbe.Stop(shared);
            Assert(
                touches.All(touch =>
                    touch.EndsWith(" " + auditLogs, StringComparison.OrdinalIgnoreCase)
                    || touch.IndexOf(" " + auditLogs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        >= 0
                ),
                "Outlook intake and the hold release touch the system folder only for the audit log: "
                    + String.Join("; ", touches)
            );
            CommitDatabase(
                storage,
                "osr",
                DatabaseWithRequests(
                    sender,
                    RouteSaarRequest("req-open", "open", Sha256(stored), Sha256(late)),
                    RouteSaarRequest("req-closed", "closed")
                )
            );
            string refusal = null;
            ShareTouchProbe.Start();
            try
            {
                storage.OutlookIntakeHeld(
                    "osr",
                    "POST",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(new Dictionary<string, object> { { "id", lateId }, { "organization", "GOV" } })
                    )
                );
            }
            catch (InvalidOperationException error)
            {
                refusal = error.Message;
            }
            Assert(
                refusal
                    == "This exact PDF is already a copy on the SAAR request for Robin Hale (GOV). Nothing needs to be copied; Dismiss it."
                    && !File.Exists(Path.Combine(newSaars, lateName))
                    && !File.Exists(Path.Combine(root, lateName)),
                "Releasing a held stored copy is refused: " + (refusal ?? "no refusal")
            );

            touches = ShareTouchProbe.Stop(shared);
            Assert(
                touches.All(touch => touch.IndexOf(auditLogs, StringComparison.OrdinalIgnoreCase) >= 0),
                "A refused hold release makes no system-folder operation: " + String.Join("; ", touches)
            );
            Assert(
                !Directory
                    .EnumerateFileSystemEntries(shared, "*", SearchOption.AllDirectories)
                    .Any(path =>
                        path.IndexOf("New SAARs", StringComparison.OrdinalIgnoreCase) >= 0
                        || path.IndexOf("_SAAR_copy_", StringComparison.OrdinalIgnoreCase) >= 0
                    ),
                "No New SAARs folder or routed copy exists on the system folder."
            );
        }
    }

    // When the working database cannot be read, intake behaves exactly as before: a copy name goes to the
    // organization folder for Sync and no New SAARs folder is created.
    private static void RunOutlookSaarUnreadableDatabase(string parent)
    {
        string shared = Path.Combine(parent, "outlook-saar-unreadable-share"),
            cache = Path.Combine(parent, "outlook-saar-unreadable", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\outlook-saar-unreadable", cache))
        {
            Assert(storage.MapForFullSession("osu", shared, "osu-session"), "The unreadable test needs its own lease.");
            storage.CreateOrganization("osu", "GOV");
            Assert(
                InvokePrivate(storage, "ReadWorkingDatabase", "osu") == null,
                "With nothing published, the working database cannot be read."
            );
            const string sender = "vivian.shaw@example.mil",
                copyName = "Hale_Robin_(GOV)_SAAR_copy_02.pdf";
            Dictionary<string, object> result = OutlookSaarRun(
                storage,
                "osu",
                sender,
                FakeOutlookMessage("<copy@example.test>", sender, copyName, TaggedPdf("unreadable copy"))
            );
            string workspace = (string)InvokePrivate(storage, "LocalWorkspaceRoot", "osu"),
                root = Path.Combine(workspace, "Organizations", "GOV");
            Dictionary<string, object> saved = OutlookSaarEntry(result, "saved", copyName);
            Assert(
                saved != null
                    && !saved.ContainsKey("newSaars")
                    && File.Exists(Path.Combine(root, copyName))
                    && !Directory.Exists(Path.Combine(root, "GOV New SAARs")),
                "An unreadable working database means today's intake: " + Json.Serialize(result)
            );
        }
    }

    private static Dictionary<string, object> OrganizationSaarRequest(string id, string organization)
    {
        Dictionary<string, object> request = RouteSaarRequest(id, "open");
        ((Dictionary<string, object>)request["person"])["organization"] = organization;
        return request;
    }

    private static Dictionary<string, object> ReleaseOutlookHold(
        PortableStorage storage,
        string systemId,
        string id,
        string organization
    )
    {
        return (Dictionary<string, object>)
            Json.DeserializeObject(
                storage.OutlookIntakeHeld(
                    systemId,
                    "POST",
                    Encoding.UTF8.GetBytes(
                        Json.Serialize(
                            new Dictionary<string, object> { { "id", id }, { "organization", organization } }
                        )
                    )
                )
            );
    }

    // An organization whose copy-name part differs from its (ORG) token: "St. Louis" is written St_Louis in a copy name
    // but St._Louis in evidence names, and "ABC (East)" keeps its parentheses, which the (ORG) rewrite on release
    // breaks. Copy names of open requests for them still reach New SAARs, directly, from a sender hold and from an
    // organization hold.
    private static void RunOutlookSaarUnusualOrganizations(string parent)
    {
        RunOutlookSaarLongOrganization();
        string shared = Path.Combine(parent, "oso-share"),
            cache = Path.Combine(parent, "oso", "m.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\outlook-saar-orgs", cache))
        {
            Assert(
                storage.MapForFullSession("oso", shared, "oso-session"),
                "The organization test needs its own lease."
            );
            const string sender = "vivian.shaw@example.mil",
                dotted = "St. Louis",
                bracketed = "ABC (East)",
                dottedCopy = "Hale_Robin_(St_Louis)_SAAR_copy_",
                bracketedCopy = "Hale_Robin_(ABC_(East))_SAAR_copy_",
                unknown = "unknown@example.test";
            storage.CreateOrganization("oso", dotted);
            storage.CreateOrganization("oso", bracketed);
            Dictionary<string, object> requests = DatabaseWithRequests(
                sender,
                OrganizationSaarRequest("req-dotted", dotted),
                OrganizationSaarRequest("req-bracketed", bracketed)
            );
            CommitDatabase(storage, "oso", requests);
            string organizations = Path.Combine(
                (string)InvokePrivate(storage, "LocalWorkspaceRoot", "oso"),
                "Organizations"
            );
            Func<string, string, string> waiting = (organization, name) =>
                Path.Combine(organizations, organization, organization + " New SAARs", name);
            Func<string, string, bool> onlyInNewSaars = (organization, name) =>
                File.Exists(waiting(organization, name))
                && Directory.EnumerateFiles(organizations, name, SearchOption.AllDirectories).Count() == 1;
            string auditLogs = Path.Combine(shared, "System", "Audit Logs");

            ShareTouchProbe.Start();
            Dictionary<string, object> first = OutlookSaarRun(
                storage,
                "oso",
                sender,
                FakeOutlookMessage("<dotted@example.test>", sender, dottedCopy + "02.pdf", TaggedPdf("dotted two")),
                FakeOutlookMessage("<dotted3@example.test>", unknown, dottedCopy + "03.pdf", TaggedPdf("dotted three")),
                FakeOutlookMessage("<east3@example.test>", unknown, bracketedCopy + "03.pdf", TaggedPdf("east three"))
            );
            Dictionary<string, object> dottedSaved = OutlookSaarEntry(first, "saved", dottedCopy + "02.pdf");
            Assert(
                dottedSaved != null
                    && Equals(dottedSaved["newSaars"], true)
                    && (string)dottedSaved["organization"] == dotted
                    && onlyInNewSaars(dotted, dottedCopy + "02.pdf"),
                "A copy name whose (ORG) part is not the organization token goes to that organization's New SAARs: "
                    + Json.Serialize(first)
            );
            foreach (
                var pair in new[]
                {
                    new KeyValuePair<string, string>(dotted, dottedCopy + "03.pdf"),
                    new KeyValuePair<string, string>(bracketed, bracketedCopy + "03.pdf"),
                }
            )
            {
                Dictionary<string, object> heldEntry = OutlookSaarEntry(first, "skipped", pair.Value);
                Assert(
                    heldEntry != null && heldEntry.ContainsKey("held") && (string)heldEntry["organization"] == pair.Key,
                    "A copy name from an unknown sender is held for its request's organization: "
                        + Json.Serialize(heldEntry)
                );
                var assigned =
                    (Dictionary<string, object>)
                        ReleaseOutlookHold(storage, "oso", Convert.ToString(heldEntry["held"]), pair.Key)["assigned"];
                Assert(
                    (string)assigned["filename"] == pair.Value
                        && Equals(assigned["newSaars"], true)
                        && onlyInNewSaars(pair.Key, pair.Value),
                    "A released sender hold keeps its copy name and goes to "
                        + pair.Key
                        + " New SAARs: "
                        + Json.Serialize(assigned)
                );
            }
            string[] touches = ShareTouchProbe.Stop(shared);
            Assert(
                touches.All(touch => touch.IndexOf(auditLogs, StringComparison.OrdinalIgnoreCase) >= 0),
                "Intake and hold release for these organizations touch the system folder only for the audit log: "
                    + String.Join("; ", touches)
            );

            // Checked before its request exists, the copy name names no organization folder and is held for one.
            CommitDatabase(storage, "oso", DatabaseWithRequests(sender));
            Dictionary<string, object> second = OutlookSaarRun(
                storage,
                "oso",
                sender,
                FakeOutlookMessage("<dotted4@example.test>", sender, dottedCopy + "04.pdf", TaggedPdf("dotted four"))
            );
            Dictionary<string, object> dottedHeld = OutlookSaarEntry(second, "skipped", dottedCopy + "04.pdf");
            Assert(
                dottedHeld != null
                    && dottedHeld.ContainsKey("held")
                    && Convert.ToString(dottedHeld["reason"])
                        == "No organization folder named St_Louis exists in this information system. Choose the organization to use."
                    && !File.Exists(waiting(dotted, dottedCopy + "04.pdf")),
                "With no open request, a copy name naming no folder is held for an organization: "
                    + Json.Serialize(second)
            );
            CommitDatabase(storage, "oso", requests);
            ShareTouchProbe.Start();
            var released =
                (Dictionary<string, object>)
                    ReleaseOutlookHold(storage, "oso", Convert.ToString(dottedHeld["held"]), dotted)["assigned"];
            Assert(
                (string)released["filename"] == dottedCopy + "04.pdf"
                    && Equals(released["newSaars"], true)
                    && onlyInNewSaars(dotted, dottedCopy + "04.pdf"),
                "A released organization hold keeps its copy name and goes to St. Louis New SAARs: "
                    + Json.Serialize(released)
            );
            touches = ShareTouchProbe.Stop(shared);
            Assert(
                touches.All(touch => touch.IndexOf(auditLogs, StringComparison.OrdinalIgnoreCase) >= 0),
                "Releasing an organization hold touches the system folder only for the audit log: "
                    + String.Join("; ", touches)
            );
        }
    }

    // An organization name over 40 characters is cut in a copy name. Checked on the routing decisions themselves: on
    // the test machine's temporary folder, its New SAARs path would pass the 260-character Windows limit.
    private static void RunOutlookSaarLongOrganization()
    {
        const string longName = "Synthetic Regional Operations Directorate",
            copy = "Hale_Robin_(Synthetic_Regional_Operations_Directorat)_SAAR_copy_02.pdf";
        Func<string, OutlookSaarRequest> request = organization => new OutlookSaarRequest
        {
            Label = "Robin Hale (" + organization + ")",
            Prefix = PortableStorage.SaarCopyNamePrefix("Hale", "Robin", organization),
            Organization = organization,
        };
        var index = new OutlookRecordedIndex { SaarRequests = new List<OutlookSaarRequest> { request(longName) } };
        string[] organizations = { "GOV", longName };
        Assert(
            PortableStorage.OutlookSaarCopyNamed(index, copy)
                && !PortableStorage.OutlookOrganizationMatches(
                    PortableStorage.OutlookIntakeOrganizationCode(copy),
                    longName
                )
                && PortableStorage.OutlookSaarCopyOrganization(index, copy, organizations) == longName
                && PortableStorage.OutlookSaarCopyOrganization(index, copy, new[] { "GOV" }) == null,
            "A copy name cut at 40 characters is for its request's organization, when that organization has a folder."
        );
        Assert(
            PortableStorage.OutlookSaarKeepsHeldName(index, copy, longName)
                && !PortableStorage.OutlookSaarKeepsHeldName(index, copy, "GOV")
                && !PortableStorage.OutlookSaarKeepsHeldName(index, "..\\" + copy, longName)
                && !PortableStorage.OutlookSaarCopyNamed(
                    index,
                    PortableStorage.OutlookIntakeCorrectedFilename(copy, longName)
                ),
            "A held copy name cut at 40 characters keeps its name on release; the (ORG) rewrite would break it."
        );
        index.SaarRequests.Add(request(longName.Substring(0, 40) + " East"));
        Assert(
            PortableStorage.OutlookSaarCopyOrganization(
                index,
                copy,
                new[] { longName, longName.Substring(0, 40) + " East" }
            ) == null,
            "A copy name matching requests of two organizations names no organization; it is held as before."
        );
    }

    // A New SAARs folder that cannot be listed does not drop the folders after it from the duplicate index.
    private static void RunOutlookSaarUnlistableFolder(string parent)
    {
        string shared = Path.Combine(parent, "outlook-saar-unlistable-share"),
            cache = Path.Combine(parent, "outlook-saar-unlistable", "mappings.json");
        Directory.CreateDirectory(shared);
        using (var storage = new PortableStorage("DOMAIN\\outlook-saar-unlistable", cache))
        {
            Assert(storage.MapForFullSession("osl", shared, "osl-session"), "The unlistable test needs its own lease.");
            storage.CreateOrganization("osl", "AAA");
            storage.CreateOrganization("osl", "ZZZ");
            string organizations = Path.Combine(
                    (string)InvokePrivate(storage, "LocalWorkspaceRoot", "osl"),
                    "Organizations"
                ),
                broken = Path.Combine(organizations, "AAA", "AAA New SAARs"),
                later = Path.Combine(organizations, "ZZZ", "ZZZ New SAARs");
            Directory.CreateDirectory(later);
            byte[] waitingCopy = TaggedPdf("waiting in a later folder");
            File.WriteAllBytes(Path.Combine(later, "Hale_Robin_(ZZZ)_SAAR_copy_01.pdf"), waitingCopy);
            Directory.CreateDirectory(broken);
            var security = Directory.GetAccessControl(broken);
            var deny = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User,
                System.Security.AccessControl.FileSystemRights.ListDirectory,
                System.Security.AccessControl.AccessControlType.Deny
            );
            security.AddAccessRule(deny);
            Directory.SetAccessControl(broken, security);
            try
            {
                OutlookWaitingIndex index = storage.OutlookWaitingEvidence("osl");
                Assert(
                    index.Hashes.ContainsKey(Sha256(waitingCopy)),
                    "A later New SAARs folder still counts when an earlier one cannot be listed."
                );
            }
            finally
            {
                security.RemoveAccessRule(deny);
                Directory.SetAccessControl(broken, security);
            }
        }
    }
}
