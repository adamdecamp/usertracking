using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

internal sealed partial class PortableStorage
{
    // Manifest v7 adds an optional per-system IANA time zone that decides Due and Overdue dates.
    // .NET Framework only knows Windows zone IDs, so check the name's shape here; the client verifies it with Intl.
    private static void ValidateSystemTimeZone(Dictionary<string, object> system)
    {
        if (!system.ContainsKey("timeZone")) return;
        string value = system["timeZone"] as string;
        if (value == null || value.Length > 64 || !Regex.IsMatch(value, @"^(?:UTC|[A-Za-z][A-Za-z0-9_+\-]*(?:/[A-Za-z0-9_+\-]+){1,2})$", RegexOptions.CultureInvariant)) throw new InvalidDataException("A system record has an invalid timeZone field.");
    }

    // Manifest v8 adds optional per-system organization contacts: position, name, and 1-4 email or phone entries.
    internal static void ValidateSystemOrganizationContacts(Dictionary<string, object> system)
    {
        if (!system.ContainsKey("organizationContacts")) return;
        object[] contacts = system["organizationContacts"] as object[];
        if (contacts == null || contacts.Length > 500) throw new InvalidDataException("A system record has an invalid organizationContacts list.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (object raw in contacts)
        {
            Dictionary<string, object> contact = raw as Dictionary<string, object>;
            if (contact == null) throw new InvalidDataException("An organization contact is invalid.");
            string id = RequiredBoundedString(contact, "id", 100, false, "organization contact");
            if (!ids.Add(id)) throw new InvalidDataException("The organization contacts contain a duplicate ID.");
            foreach (string key in new[] { "organization", "position", "name" })
            {
                string value = RequiredBoundedString(contact, key, key == "organization" ? 200 : key == "position" ? 80 : 120, false, "organization contact");
                if (String.IsNullOrWhiteSpace(value)) throw new InvalidDataException("An organization contact is missing its " + key + ".");
            }
            object[] methods = contact.ContainsKey("methods") ? contact["methods"] as object[] : null;
            if (methods == null || methods.Length < 1 || methods.Length > 4) throw new InvalidDataException("An organization contact must have between 1 and 4 email addresses or phone numbers.");
            foreach (object methodRaw in methods)
            {
                Dictionary<string, object> method = methodRaw as Dictionary<string, object>;
                string type = method != null && method.ContainsKey("type") ? method["type"] as string : null, value = method != null && method.ContainsKey("value") ? method["value"] as string : null;
                bool valid = type == "Email" ? value != null && value.Length <= 254 && Regex.IsMatch(value, @"^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                    : type == "Phone" && value != null && value.Length <= 40 && Regex.IsMatch(value, @"^\+?[0-9().\-\s]{7,30}(?:\s*(?:x|ext\.?)\s*[0-9]{1,6})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && value.Count(Char.IsDigit) >= 7;
                if (!valid) throw new InvalidDataException("An organization contact has an invalid email address or phone number.");
            }
        }
    }

    // Manifest v9 adds optional per-system pendingEvidenceMoves: file moves that record changes queued for Session Commit.
    internal static void ValidateSystemPendingEvidenceMoves(Dictionary<string, object> system)
    {
        if (!system.ContainsKey("pendingEvidenceMoves")) return;
        object[] moves = system["pendingEvidenceMoves"] as object[];
        if (moves == null || moves.Length > 5000) throw new InvalidDataException("A system record has an invalid pendingEvidenceMoves list.");
        var ids = new HashSet<string>(StringComparer.Ordinal);var works = new HashSet<string>(new[] { "archive-user", "restore-saar", "relabel-user", "archive-file", "archive-deleted-user" }, StringComparer.Ordinal);
        foreach (object raw in moves)
        {
            Dictionary<string, object> move = raw as Dictionary<string, object>;
            if (move == null) throw new InvalidDataException("A pending evidence move is invalid.");
            if (!ids.Add(RequiredBoundedString(move, "id", 100, false, "pending evidence move"))) throw new InvalidDataException("The pending evidence moves contain a duplicate ID.");
            string work = RequiredBoundedString(move, "work", 30, false, "pending evidence move"), userId = RequiredBoundedString(move, "userId", 100, false, "pending evidence move"), requestedAt = RequiredBoundedString(move, "requestedAt", 50, false, "pending evidence move");
            RequiredBoundedString(move, "userLabel", 300, true, "pending evidence move");RequiredBoundedString(move, "requestedBy", 500, false, "pending evidence move");
            DateTime parsed;if (!works.Contains(work) || !DateTime.TryParse(requestedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed)) throw new InvalidDataException("A pending evidence move is invalid.");
            if (move.ContainsKey("file") != (work == "archive-file") || move.ContainsKey("user") != (work == "archive-deleted-user")) throw new InvalidDataException("A pending evidence move has fields that do not match its work.");
            if (move.ContainsKey("file"))
            {
                Dictionary<string, object> file = move["file"] as Dictionary<string, object>;
                if (file == null || !file.ContainsKey("path")) throw new InvalidDataException("A pending evidence move is missing its file.");
                ValidateArtifactRecord(file);
            }
            if (move.ContainsKey("user"))
            {
                Dictionary<string, object> user = move["user"] as Dictionary<string, object>;
                if (user == null || !String.Equals(RequiredBoundedString(user, "id", 100, false, "pending evidence move"), userId, StringComparison.Ordinal)) throw new InvalidDataException("A pending evidence move names a different user.");
                RequiredBoundedString(user, "last", 100, true, "pending evidence move");RequiredBoundedString(user, "first", 100, true, "pending evidence move");RequiredBoundedString(user, "organization", 200, true, "pending evidence move");RequiredBoolean(user, "disabled", "pending evidence move");
                object[] artifacts = user.ContainsKey("artifacts") ? user["artifacts"] as object[] : null;
                if (artifacts == null || artifacts.Length > 100) throw new InvalidDataException("A pending evidence move has an invalid artifact list.");
                foreach (object artifact in artifacts) { Dictionary<string, object> item = artifact as Dictionary<string, object>;if (item == null) throw new InvalidDataException("A pending evidence move has an invalid artifact.");ValidateArtifactRecord(item); }
            }
        }
    }

    // Manifest v11 adds an optional per-system requirementPolicy: which built-in evidence types the system requires,
    // from whom, and how many months until each is due again. The client applies it; this keeps a damaged or hostile
    // policy out of the shared database. The SAAR stays required for every user and never expires.
    internal static readonly string[] RequirementEvidenceKinds = { "SAAR", "DoD Cyber Cert", "User Agreement", "8140 Cert Memo", "Privileged User Training Cert", "DTA Training" };
    internal const int MaxRenewalMonths = 120, MaxDueSoonDays = 180, DefaultRetentionYears = 5, MaxRetentionYears = 50;

    // Archive moves send evidence older than the system's retention period to Superseded. The period is read from the
    // database the archive works against: the local workspace copy when there is one, otherwise the shared catalog.
    // It is cached by that file's size and write time, so the database is parsed again only after it changes.
    private readonly Dictionary<string, Tuple<string, int>> retentionCache = new Dictionary<string, Tuple<string, int>>(StringComparer.Ordinal);
    private readonly object retentionGate = new object();
    internal int RetentionYearsFor(string systemId)
    {
        try
        {
            string workspace = LocalWorkspaceRoot(systemId), localPath = LocalWorkspaceManifestPath(workspace);bool local = File.Exists(localPath);
            string path = local ? localPath : Path.Combine(Root(systemId), SystemDirectoryName, ManifestFilename);
            if (!File.Exists(path)) return DefaultRetentionYears;
            var info = new FileInfo(path);string stamp = path + "|" + info.Length.ToString(CultureInfo.InvariantCulture) + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            Tuple<string, int> cached;
            lock (retentionGate) if (retentionCache.TryGetValue(systemId, out cached) && cached.Item1 == stamp) return cached.Item2;
            Dictionary<string, object> database = local ? ReadLocalWorkspaceDatabase(workspace) : ObjectDictionary(json.DeserializeObject(File.ReadAllText(path, System.Text.Encoding.UTF8).TrimStart('\uFEFF')));
            int years = RetentionYearsIn(database, systemId);
            lock (retentionGate) retentionCache[systemId] = Tuple.Create(stamp, years);
            return years;
        }
        catch (Exception) { return DefaultRetentionYears; }
    }

    // The system the request names, or the only system in a mapped folder's database.
    internal static int RetentionYearsIn(Dictionary<string, object> database, string systemId)
    {
        object[] systems = database != null && database.ContainsKey("systems") ? database["systems"] as object[] : null;
        if (systems == null) return DefaultRetentionYears;
        Dictionary<string, object> system = systems.OfType<Dictionary<string, object>>().FirstOrDefault(item => item.ContainsKey("id") && String.Equals(item["id"] as string, systemId, StringComparison.Ordinal)) ?? (systems.Length == 1 ? systems[0] as Dictionary<string, object> : null);
        Dictionary<string, object> policy = system != null && system.ContainsKey("requirementPolicy") ? system["requirementPolicy"] as Dictionary<string, object> : null;
        object years = policy != null && policy.ContainsKey("retentionYears") ? policy["retentionYears"] : null;
        return years is int && (int)years >= 1 && (int)years <= MaxRetentionYears ? (int)years : DefaultRetentionYears;
    }
    internal static void ValidateSystemRequirementPolicy(Dictionary<string, object> system)
    {
        if (!system.ContainsKey("requirementPolicy")) return;
        Dictionary<string, object> policy = system["requirementPolicy"] as Dictionary<string, object>;
        object[] requirements = policy != null && policy.ContainsKey("requirements") && policy.Keys.All(key => key == "requirements" || key == "dueSoonDays" || key == "retentionYears" || key == "customTypes" || key == "noticeWording" || key == "typeLabels" || key == "roleLabels") ? policy["requirements"] as object[] : null;
        List<string> customNames = ValidateCustomTypes(policy == null ? null : policy.ContainsKey("customTypes") ? policy["customTypes"] : null, policy != null && policy.ContainsKey("customTypes"));
        if (requirements == null || requirements.Length < 1 || requirements.Length > RequirementEvidenceKinds.Length + customNames.Count) throw new InvalidDataException("A system record has an invalid requirementPolicy.");
        if (policy.ContainsKey("dueSoonDays") && !(policy["dueSoonDays"] is int && (int)policy["dueSoonDays"] >= 1 && (int)policy["dueSoonDays"] <= MaxDueSoonDays)) throw new InvalidDataException("A system record has an invalid Due Soon window.");
        if (policy.ContainsKey("retentionYears") && !(policy["retentionYears"] is int && (int)policy["retentionYears"] >= 1 && (int)policy["retentionYears"] <= MaxRetentionYears)) throw new InvalidDataException("A system record has an invalid archive retention period.");
        var allowedKeys = new HashSet<string>(new[] { "kind", "audience", "onlyForPrivilegedTypes", "exceptWhenOnlyPrivilegedTypes", "renewalMonths" }, StringComparer.Ordinal);
        var kinds = new HashSet<string>(StringComparer.Ordinal);bool saar = false;
        foreach (object raw in requirements)
        {
            Dictionary<string, object> requirement = raw as Dictionary<string, object>;
            if (requirement == null || requirement.Keys.Any(key => !allowedKeys.Contains(key))) throw new InvalidDataException("An evidence requirement is invalid.");
            string kind = requirement.ContainsKey("kind") ? requirement["kind"] as string : null, audience = requirement.ContainsKey("audience") ? requirement["audience"] as string : null;
            if (kind == null || Array.IndexOf(RequirementEvidenceKinds, kind) < 0 && !customNames.Contains(kind) || !kinds.Add(kind)) throw new InvalidDataException("An evidence requirement names an unknown or repeated evidence type.");
            if (audience != "All Users" && audience != "Privileged Users") throw new InvalidDataException("An evidence requirement has an invalid audience.");
            bool conditions = requirement.ContainsKey("onlyForPrivilegedTypes") || requirement.ContainsKey("exceptWhenOnlyPrivilegedTypes");
            if (conditions && audience == "All Users") throw new InvalidDataException("A requirement for all users cannot depend on privileged types.");
            foreach (string key in new[] { "onlyForPrivilegedTypes", "exceptWhenOnlyPrivilegedTypes" })
            {
                if (!requirement.ContainsKey(key)) continue;
                object[] types = requirement[key] as object[];
                if (types == null || types.Length < 1 || types.Length > 20 || types.Any(type => !(type is string) || ((string)type).Trim().Length < 1 || ((string)type).Length > 100 || ((string)type).Any(Char.IsControl))) throw new InvalidDataException("An evidence requirement has an invalid privileged-type list.");
            }
            if (requirement.ContainsKey("renewalMonths"))
            {
                object months = requirement["renewalMonths"];
                if (!(months is int) || (int)months < 1 || (int)months > MaxRenewalMonths) throw new InvalidDataException("An evidence requirement has an invalid renewal period.");
            }
            if (kind == "SAAR") { saar = true;if (audience != "All Users" || requirement.ContainsKey("renewalMonths")) throw new InvalidDataException("The SAAR must stay required for every user and never expire."); }
        }
        if (!saar) throw new InvalidDataException("The SAAR must stay required for every user and never expire.");
        if (policy.ContainsKey("noticeWording")) ValidateNoticeWording(policy["noticeWording"], customNames);
        if (policy.ContainsKey("typeLabels")) ValidateTypeLabels(policy["typeLabels"], customNames);
        if (policy.ContainsKey("roleLabels")) ValidateRoleLabels(policy["roleLabels"]);
        foreach (string name in customNames) KnownCustomTypeNames[name] = name;
    }

    // Display names for built-in evidence types. Records, filenames, folders, and the audit log keep the built-in names,
    // so the launcher only checks the shape and that no two types would read the same.
    private static void ValidateTypeLabels(object raw, List<string> customNames)
    {
        object[] labels = raw as object[];
        if (labels == null || labels.Length < 1 || labels.Length > RequirementEvidenceKinds.Length) throw new InvalidDataException("A system record has an invalid display-name list.");
        var kinds = new HashSet<string>(StringComparer.Ordinal);var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);var taken = new HashSet<string>(RequirementEvidenceKinds.Concat(customNames), StringComparer.OrdinalIgnoreCase);
        foreach (object item in labels)
        {
            Dictionary<string, object> entry = item as Dictionary<string, object>;
            string kind = entry != null && entry.ContainsKey("kind") ? entry["kind"] as string : null, label = entry != null && entry.ContainsKey("label") ? entry["label"] as string : null;
            bool shape = label != null && Regex.IsMatch(label, @"^[A-Za-z0-9][A-Za-z0-9 ()/.&'-]{1,39}$", RegexOptions.CultureInvariant) && label == label.Trim() && label.IndexOf("  ", StringComparison.Ordinal) < 0;
            if (entry == null || entry.Count != 2 || kind == null || Array.IndexOf(RequirementEvidenceKinds, kind) < 0 || !kinds.Add(kind) || !shape || !String.Equals(label, kind, StringComparison.OrdinalIgnoreCase) && taken.Contains(label) || !shown.Add(label)) throw new InvalidDataException("A display name for an evidence type is invalid.");
        }
    }

    // Display names for the General and Privileged roles. Stored roles keep the built-in names, so the two names only
    // need the display-name shape and must not take each other's name.
    private static readonly Regex DisplayNameShape = new Regex(@"^[A-Za-z0-9][A-Za-z0-9 ()/.&'-]{1,39}$", RegexOptions.CultureInvariant);
    private static void ValidateRoleLabels(object raw)
    {
        Dictionary<string, object> labels = raw as Dictionary<string, object>;
        if (labels == null || labels.Count < 1 || labels.Keys.Any(key => key != "General" && key != "Privileged")) throw new InvalidDataException("A system record has invalid role names.");
        foreach (KeyValuePair<string, object> pair in labels)
        {
            string label = pair.Value as string, other = pair.Key == "General" ? "Privileged" : "General", otherShown = labels.ContainsKey(other) ? labels[other] as string ?? other : other;
            if (label == null || !DisplayNameShape.IsMatch(label) || label != label.Trim() || label.IndexOf("  ", StringComparison.Ordinal) >= 0 || String.Equals(label, other, StringComparison.OrdinalIgnoreCase) || String.Equals(label, otherShown, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("A role name is invalid.");
        }
    }

    // A system's notice wording: a greeting, a closing, and per-type instructions, each one plain line of bounded length.
    // Outlook drafts are HTML-encoded line by line, so the text cannot add markup or links.
    internal const int MaxGreetingLength = 60, MaxClosingLength = 300, MaxInstructionLength = 600;
    private static bool NoticeText(object value, int max) { string text = value as string;return text != null && text.Length >= 1 && text.Length <= max && text == text.Trim() && !text.Any(Char.IsControl); }
    private static void ValidateNoticeWording(object raw, List<string> customNames)
    {
        Dictionary<string, object> wording = raw as Dictionary<string, object>;
        if (wording == null || wording.Count < 1 || wording.Keys.Any(key => key != "greeting" && key != "closing" && key != "instructions")) throw new InvalidDataException("A system record has invalid notice wording.");
        if (wording.ContainsKey("greeting") && !NoticeText(wording["greeting"], MaxGreetingLength) || wording.ContainsKey("closing") && !NoticeText(wording["closing"], MaxClosingLength)) throw new InvalidDataException("A notice greeting or closing is invalid.");
        if (!wording.ContainsKey("instructions")) return;
        object[] instructions = wording["instructions"] as object[];var kinds = new HashSet<string>(StringComparer.Ordinal);
        if (instructions == null || instructions.Length < 1 || instructions.Length > RequirementEvidenceKinds.Length + customNames.Count) throw new InvalidDataException("A system record has an invalid notice instruction list.");
        foreach (object item in instructions)
        {
            Dictionary<string, object> instruction = item as Dictionary<string, object>;
            string kind = instruction != null && instruction.ContainsKey("kind") ? instruction["kind"] as string : null;
            if (instruction == null || instruction.Count != 2 || kind == null || Array.IndexOf(RequirementEvidenceKinds, kind) < 0 && !customNames.Contains(kind) || !kinds.Add(kind) || !instruction.ContainsKey("text") || !NoticeText(instruction["text"], MaxInstructionLength)) throw new InvalidDataException("A notice instruction is invalid.");
        }
    }

    // Custom evidence types: up to 10 per system, each a display name (also its folder, "<ORG> <name>") and a filename
    // code. The launcher only needs the names, to accept their folders; the client decides what a filename means.
    internal const int MaxCustomTypes = 10;
    private static readonly string[] ReservedCustomTypeNames = { "INCOMING", "COMPLETE", "ARCHIVE", "SAAR ARCHIVE", "REWORK", "SUPERSEDED", "ARCHIVE REVIEW", "PENDING UPLOAD" };
    // Every custom type name a validated database has defined, so folders named for one are recognized in any operation.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> KnownCustomTypeNames = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    internal static string[] AllArtifactDirectoryNames() { return ArtifactDirectoryNames.Concat(KnownCustomTypeNames.Values.OrderBy(name => name, StringComparer.Ordinal)).ToArray(); }
    internal static string KnownCustomTypeName(string name) { string known;return name != null && KnownCustomTypeNames.TryGetValue(name.Trim(), out known) ? known : null; }

    private static List<string> ValidateCustomTypes(object raw, bool present)
    {
        var names = new List<string>();if (!present) return names;
        object[] types = raw as object[];
        if (types == null || types.Length < 1 || types.Length > MaxCustomTypes) throw new InvalidDataException("A system record has an invalid custom evidence type list.");
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (object item in types)
        {
            Dictionary<string, object> type = item as Dictionary<string, object>;
            string name = type != null && type.ContainsKey("name") ? type["name"] as string : null, code = type != null && type.ContainsKey("code") ? type["code"] as string : null;
            bool validName = name != null && Regex.IsMatch(name, @"^[A-Za-z][A-Za-z0-9 -]{1,38}[A-Za-z0-9]$", RegexOptions.CultureInvariant) && name.IndexOf("  ", StringComparison.Ordinal) < 0;
            bool validCode = code != null && code.Length >= 2 && code.Length <= 40 && Regex.IsMatch(code, @"^[A-Za-z0-9]+(?:_[A-Za-z0-9]+)*$", RegexOptions.CultureInvariant) && code.Any(Char.IsLetter);
            bool builtIn = name != null && (RequirementEvidenceKinds.Concat(ArtifactDirectoryNames).Any(value => String.Equals(value, name, StringComparison.OrdinalIgnoreCase)) || ReservedCustomTypeNames.Contains(name.ToUpperInvariant()));
            if (type == null || type.Count != 2 || !validName || !validCode || builtIn || names.Any(value => String.Equals(value, name, StringComparison.OrdinalIgnoreCase)) || !codes.Add(code)) throw new InvalidDataException("A system record has an invalid custom evidence type.");
            names.Add(name);
        }
        return names;
    }

    // A cached read of the shared database skips validation, so learn its custom type names from the small catalog.
    private void RememberCustomTypesFromCatalog(string catalogPath)
    {
        try
        {
            Dictionary<string, object> catalog = ObjectDictionary(json.DeserializeObject(File.ReadAllText(catalogPath, System.Text.Encoding.UTF8).TrimStart('\uFEFF')));
            object[] systems = catalog.ContainsKey("systems") ? catalog["systems"] as object[] : null;
            if (systems != null) foreach (Dictionary<string, object> system in systems.OfType<Dictionary<string, object>>()) ValidateSystemRequirementPolicy(system);
        }
        catch (Exception) { }
    }

    internal const int ComplianceLogLimit = 500;

    // Manifest v10 adds optional per-user complianceLog: the calendar days a user became compliant or stopped being
    // compliant. Days are real YYYY-MM-DD dates in strictly increasing order.
    internal static void ValidateUserComplianceLog(Dictionary<string, object> user)
    {
        if (!user.ContainsKey("complianceLog")) return;
        object[] log = user["complianceLog"] as object[];
        if (log == null || log.Length > ComplianceLogLimit) throw new InvalidDataException("A user has an invalid complianceLog list.");
        string previous = null;
        foreach (object raw in log)
        {
            Dictionary<string, object> entry = raw as Dictionary<string, object>;
            string on = entry != null && entry.ContainsKey("on") ? entry["on"] as string : null;DateTime parsed;
            if (entry == null || entry.Count != 2 || on == null || !entry.ContainsKey("compliant") || !(entry["compliant"] is bool) || !DateTime.TryParseExact(on, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) || (previous != null && String.CompareOrdinal(on, previous) <= 0)) throw new InvalidDataException("A user has an invalid complianceLog entry.");
            previous = on;
        }
    }

    private static void ValidateExtractionProvenance(Dictionary<string, object> provenance)
    {
        var keys = new HashSet<string>(new[] { "identity", "organization", "officialEmail", "designation", "accountType" }, StringComparer.Ordinal);var sources = new HashSet<string>(new[] { "Filename", "Organization Folder", "SAAR AcroForm", "DD2875 XFA", "Selectable PDF Text", "Operator" }, StringComparer.Ordinal);if (provenance.Count > keys.Count) throw new InvalidDataException("A user extraction-provenance record exceeds its field limit.");
        foreach (KeyValuePair<string, object> pair in provenance) { if (!keys.Contains(pair.Key)) throw new InvalidDataException("A user extraction-provenance record contains an unsupported field.");Dictionary<string, object> item = ObjectDictionary(pair.Value);string source = RequiredBoundedString(item, "source", 50, false, "extraction provenance"), timestamp = RequiredBoundedString(item, "verifiedAtUtc", 50, false, "extraction provenance");RequiredBoundedString(item, "detail", 500, true, "extraction provenance");OptionalBoundedString(item, "filename", 500, "extraction provenance");DateTime parsed;if (!sources.Contains(source) || !DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed)) throw new InvalidDataException("A user extraction-provenance record is invalid."); }
    }
}
