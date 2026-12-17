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
        if (!system.ContainsKey("timeZone"))
            return;
        string value = system["timeZone"] as string;
        if (
            value == null
            || value.Length > 64
            || !Regex.IsMatch(
                value,
                @"^(?:UTC|[A-Za-z][A-Za-z0-9_+\-]*(?:/[A-Za-z0-9_+\-]+){1,2})$",
                RegexOptions.CultureInvariant
            )
        )
            throw new InvalidDataException("A system record has an invalid timeZone field.");
    }

    // Manifest v8 adds optional per-system organization contacts: position, name, and 1-4 email or phone entries.
    internal static void ValidateSystemOrganizationContacts(Dictionary<string, object> system)
    {
        if (!system.ContainsKey("organizationContacts"))
            return;
        object[] contacts = system["organizationContacts"] as object[];
        if (contacts == null || contacts.Length > 500)
            throw new InvalidDataException("A system record has an invalid organizationContacts list.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (object raw in contacts)
        {
            Dictionary<string, object> contact = raw as Dictionary<string, object>;
            if (contact == null)
                throw new InvalidDataException("An organization contact is invalid.");
            string id = RequiredBoundedString(contact, "id", 100, false, "organization contact");
            if (!ids.Add(id))
                throw new InvalidDataException("The organization contacts contain a duplicate ID.");
            foreach (string key in new[] { "organization", "position", "name" })
            {
                string value = RequiredBoundedString(
                    contact,
                    key,
                    key == "organization" ? 200
                        : key == "position" ? 80
                        : 120,
                    false,
                    "organization contact"
                );
                if (String.IsNullOrWhiteSpace(value))
                    throw new InvalidDataException("An organization contact is missing its " + key + ".");
            }
            object[] methods = contact.ContainsKey("methods") ? contact["methods"] as object[] : null;
            if (methods == null || methods.Length < 1 || methods.Length > 4)
                throw new InvalidDataException(
                    "An organization contact must have between 1 and 4 email addresses or phone numbers."
                );
            foreach (object methodRaw in methods)
            {
                Dictionary<string, object> method = methodRaw as Dictionary<string, object>;
                string type = method != null && method.ContainsKey("type") ? method["type"] as string : null,
                    value = method != null && method.ContainsKey("value") ? method["value"] as string : null;
                bool valid =
                    type == "Email"
                        ? value != null
                            && value.Length <= 254
                            && Regex.IsMatch(
                                value,
                                @"^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$",
                                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
                            )
                        : type == "Phone"
                            && value != null
                            && value.Length <= 40
                            && Regex.IsMatch(
                                value,
                                @"^\+?[0-9().\-\s]{7,30}(?:\s*(?:x|ext\.?)\s*[0-9]{1,6})?$",
                                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
                            )
                            && value.Count(Char.IsDigit) >= 7;
                if (!valid)
                    throw new InvalidDataException(
                        "An organization contact has an invalid email address or phone number."
                    );
            }
        }
    }

    // Manifest v9 adds optional per-system pendingEvidenceMoves: file moves that record changes queued for Session Commit.
    internal static void ValidateSystemPendingEvidenceMoves(Dictionary<string, object> system)
    {
        if (!system.ContainsKey("pendingEvidenceMoves"))
            return;
        object[] moves = system["pendingEvidenceMoves"] as object[];
        if (moves == null || moves.Length > 5000)
            throw new InvalidDataException("A system record has an invalid pendingEvidenceMoves list.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var works = new HashSet<string>(
            new[] { "archive-user", "restore-saar", "relabel-user", "archive-file", "archive-deleted-user" },
            StringComparer.Ordinal
        );
        foreach (object raw in moves)
        {
            Dictionary<string, object> move = raw as Dictionary<string, object>;
            if (move == null)
                throw new InvalidDataException("A pending evidence move is invalid.");
            if (!ids.Add(RequiredBoundedString(move, "id", 100, false, "pending evidence move")))
                throw new InvalidDataException("The pending evidence moves contain a duplicate ID.");
            string work = RequiredBoundedString(move, "work", 30, false, "pending evidence move"),
                userId = RequiredBoundedString(move, "userId", 100, false, "pending evidence move"),
                requestedAt = RequiredBoundedString(move, "requestedAt", 50, false, "pending evidence move");
            RequiredBoundedString(move, "userLabel", 300, true, "pending evidence move");
            RequiredBoundedString(move, "requestedBy", 500, false, "pending evidence move");
            DateTime parsed;
            if (
                !works.Contains(work)
                || !DateTime.TryParse(
                    requestedAt,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out parsed
                )
            )
                throw new InvalidDataException("A pending evidence move is invalid.");
            if (
                move.ContainsKey("file") != (work == "archive-file")
                || move.ContainsKey("user") != (work == "archive-deleted-user")
            )
                throw new InvalidDataException("A pending evidence move has fields that do not match its work.");
            if (move.ContainsKey("file"))
            {
                Dictionary<string, object> file = move["file"] as Dictionary<string, object>;
                if (file == null || !file.ContainsKey("path"))
                    throw new InvalidDataException("A pending evidence move is missing its file.");
                ValidateArtifactRecord(file);
            }
            if (move.ContainsKey("user"))
            {
                Dictionary<string, object> user = move["user"] as Dictionary<string, object>;
                if (
                    user == null
                    || !String.Equals(
                        RequiredBoundedString(user, "id", 100, false, "pending evidence move"),
                        userId,
                        StringComparison.Ordinal
                    )
                )
                    throw new InvalidDataException("A pending evidence move names a different user.");
                RequiredBoundedString(user, "last", 100, true, "pending evidence move");
                RequiredBoundedString(user, "first", 100, true, "pending evidence move");
                RequiredBoundedString(user, "organization", 200, true, "pending evidence move");
                RequiredBoolean(user, "disabled", "pending evidence move");
                object[] artifacts = user.ContainsKey("artifacts") ? user["artifacts"] as object[] : null;
                if (artifacts == null || artifacts.Length > 100)
                    throw new InvalidDataException("A pending evidence move has an invalid list of Documents.");
                foreach (object artifact in artifacts)
                {
                    Dictionary<string, object> item = artifact as Dictionary<string, object>;
                    if (item == null)
                        throw new InvalidDataException("A pending evidence move has an invalid Document record.");
                    ValidateArtifactRecord(item);
                }
            }
        }
    }

    internal const int SaarRequestLimit = 2000;

    // Manifest v11 adds optional per-system saarRequests: DD 2875 requests in progress, their returned copies, the Outlook
    // drafts prepared for them, and how each ended. Every string is bounded and every value is checked against its kind.
    internal static void ValidateSystemSaarRequests(Dictionary<string, object> system)
    {
        if (!system.ContainsKey("saarRequests"))
            return;
        object[] requests = system["saarRequests"] as object[];
        if (requests == null || requests.Length > SaarRequestLimit)
            throw new InvalidDataException("A system record has an invalid saarRequests list.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (object raw in requests)
        {
            Dictionary<string, object> request = raw as Dictionary<string, object>;
            if (request == null || !ids.Add(RequiredBoundedString(request, "id", 100, false, "SAAR request")))
                throw new InvalidDataException("A SAAR request is invalid or repeats an ID.");
            SaarInstant(request, "created");
            RequiredBoundedString(request, "createdBy", 500, false, "SAAR request");
            OptionalBoundedString(request, "userId", 100, "SAAR request");
            Dictionary<string, object> person = request.ContainsKey("person")
                ? request["person"] as Dictionary<string, object>
                : null;
            if (person == null)
                throw new InvalidDataException("A SAAR request is missing the person it is for.");
            RequiredBoundedString(person, "last", 100, false, "SAAR request");
            RequiredBoundedString(person, "first", 100, false, "SAAR request");
            RequiredBoundedString(person, "middle", 10, true, "SAAR request");
            RequiredBoundedString(person, "organization", 200, false, "SAAR request");
            SaarEmail(RequiredBoundedString(person, "email", 254, false, "SAAR request"));
            string designation = RequiredBoundedString(person, "designation", 3, false, "SAAR request"),
                accountType = RequiredBoundedString(request, "accountType", 10, false, "SAAR request");
            if (designation != "MIL" && designation != "CIV" && designation != "CTR")
                throw new InvalidDataException("A SAAR request has an unsupported designation.");
            if (accountType != "General" && accountType != "Privileged")
                throw new InvalidDataException("A SAAR request has an unsupported account type.");
            ValidateStringArray(request, "privilegedTypes", 50, 200, "SAAR request");
            if ((accountType == "General") != (ObjectArray(request["privilegedTypes"]).Length == 0))
                throw new InvalidDataException("A SAAR request's privileged types do not match its account type.");
            if (request.ContainsKey("delegatedTo"))
            {
                Dictionary<string, object> delegation = request["delegatedTo"] as Dictionary<string, object>;
                if (
                    delegation == null
                    || delegation.Count != 2
                    || String.IsNullOrWhiteSpace(
                        RequiredBoundedString(delegation, "organization", 200, false, "SAAR request")
                    )
                )
                    throw new InvalidDataException("A SAAR request names an invalid delegated organization.");
                SaarEmail(RequiredBoundedString(delegation, "email", 254, false, "SAAR request"));
            }
            string justification = RequiredBoundedString(request, "justification", 2000, false, "SAAR request");
            if (justification.Trim().Length == 0)
                throw new InvalidDataException("A SAAR request is missing its justification.");
            string stage = RequiredBoundedString(request, "stage", 20, false, "SAAR request");
            if (stage != "complete" && Array.IndexOf(SaarStageKeys, stage) < 0)
                throw new InvalidDataException("A SAAR request names an unknown stage.");
            SaarInstant(request, "stageSince");
            string status = RequiredBoundedString(request, "status", 10, false, "SAAR request");
            if (status != "open" && status != "closed" && status != "cancelled")
                throw new InvalidDataException("A SAAR request has an unsupported status.");
            bool open = status == "open";
            if (open == request.ContainsKey("ended") || open == request.ContainsKey("endedBy"))
                throw new InvalidDataException("A SAAR request's end does not match its status.");
            if (!open)
            {
                SaarInstant(request, "ended");
                RequiredBoundedString(request, "endedBy", 500, false, "SAAR request");
            }
            if (
                request.ContainsKey("endReason")
                && (
                    status != "cancelled"
                    || String.IsNullOrWhiteSpace(
                        RequiredBoundedString(request, "endReason", 500, false, "SAAR request")
                    )
                )
            )
                throw new InvalidDataException("Only a cancelled SAAR request has a reason.");
            if (request.ContainsKey("closedArtifact") != (status == "closed"))
                throw new InvalidDataException("Only a closed SAAR request names its filed SAAR.");
            if (request.ContainsKey("closedArtifact"))
                RequiredBoundedString(request, "closedArtifact", 260, false, "SAAR request");
            object[] copies = RequiredArray(request, "copies", 50, "SAAR request"),
                drafts = RequiredArray(request, "drafts", 100, "SAAR request");
            foreach (object copyRaw in copies)
            {
                Dictionary<string, object> copy = copyRaw as Dictionary<string, object>;
                if (copy == null || !IsSha256(RequiredBoundedString(copy, "sha256", 64, false, "SAAR request copy")))
                    throw new InvalidDataException("A SAAR request copy is invalid.");
                RequiredBoundedString(copy, "filename", 180, false, "SAAR request copy");
                SaarInstant(copy, "received");
                OptionalBoundedString(copy, "evidence", 260, "SAAR request copy");
                // The DD 2875 template the copy matched when it was added; copies added before it was kept have none.
                if (copy.ContainsKey("matchedTemplateId") && !SaarTemplateId(copy["matchedTemplateId"] as string))
                    throw new InvalidDataException("A SAAR request copy names an invalid DD 2875 template.");
                // The SHA-256 of that template's blank PDF when the copy matched it; only kept with the template id.
                if (
                    copy.ContainsKey("matchedTemplateSha256")
                    && (!copy.ContainsKey("matchedTemplateId") || !IsSha256(copy["matchedTemplateSha256"] as string))
                )
                    throw new InvalidDataException("A SAAR request copy names an invalid DD 2875 template SHA-256.");
                if (copy.ContainsKey("size"))
                {
                    long size;
                    if (
                        !(copy["size"] is int || copy["size"] is long)
                        || (size = Convert.ToInt64(copy["size"], CultureInfo.InvariantCulture)) < 1
                        || size > 25L * 1024 * 1024
                    )
                        throw new InvalidDataException("A SAAR request copy has an invalid size.");
                }
                RequiredBoundedString(copy, "receivedBy", 500, false, "SAAR request copy");
                ValidateStringArray(copy, "signedStages", SaarStageKeys.Length, 20, "SAAR request copy");
                string[] signed = ObjectArray(copy["signedStages"])
                    .Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))
                    .ToArray();
                if (
                    signed.Any(value => Array.IndexOf(SaarStageKeys, value) < 0)
                    || signed.Distinct(StringComparer.Ordinal).Count() != signed.Length
                )
                    throw new InvalidDataException("A SAAR request copy names an unknown or repeated stage.");
            }
            foreach (object draftRaw in drafts)
            {
                Dictionary<string, object> draft = draftRaw as Dictionary<string, object>;
                if (
                    draft == null
                    || Array.IndexOf(
                        SaarStageKeys,
                        RequiredBoundedString(draft, "stage", 20, false, "SAAR request draft")
                    ) < 0
                )
                    throw new InvalidDataException("A SAAR request draft is invalid.");
                SaarEmail(RequiredBoundedString(draft, "to", 254, false, "SAAR request draft"));
                SaarInstant(draft, "at");
                RequiredBoundedString(draft, "by", 500, false, "SAAR request draft");
            }
        }
    }

    private static void SaarInstant(Dictionary<string, object> value, string key)
    {
        DateTime parsed;
        if (
            !DateTime.TryParse(
                RequiredBoundedString(value, key, 50, false, "SAAR request"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out parsed
            )
        )
            throw new InvalidDataException("A SAAR request has an invalid " + key + " time.");
    }

    private static void SaarEmail(string value)
    {
        if (
            !Regex.IsMatch(
                value,
                @"^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
            )
        )
            throw new InvalidDataException("A SAAR request has an invalid email address.");
    }

    internal const int ComplianceLogLimit = 500;

    // Manifest v10 adds optional per-user complianceLog: the calendar days a user became compliant or stopped being
    // compliant. Days are real YYYY-MM-DD dates in strictly increasing order.
    internal static void ValidateUserComplianceLog(Dictionary<string, object> user)
    {
        if (!user.ContainsKey("complianceLog"))
            return;
        object[] log = user["complianceLog"] as object[];
        if (log == null || log.Length > ComplianceLogLimit)
            throw new InvalidDataException("A user has an invalid complianceLog list.");
        string previous = null;
        foreach (object raw in log)
        {
            Dictionary<string, object> entry = raw as Dictionary<string, object>;
            string on = entry != null && entry.ContainsKey("on") ? entry["on"] as string : null;
            DateTime parsed;
            if (
                entry == null
                || entry.Count != 2
                || on == null
                || !entry.ContainsKey("compliant")
                || !(entry["compliant"] is bool)
                || !DateTime.TryParseExact(
                    on,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out parsed
                )
                || (previous != null && String.CompareOrdinal(on, previous) <= 0)
            )
                throw new InvalidDataException("A user has an invalid complianceLog entry.");
            previous = on;
        }
    }

    private static void ValidateExtractionProvenance(Dictionary<string, object> provenance)
    {
        var keys = new HashSet<string>(
            new[] { "identity", "organization", "officialEmail", "designation", "accountType" },
            StringComparer.Ordinal
        );
        var sources = new HashSet<string>(
            new[]
            {
                "Filename",
                "Organization Folder",
                "SAAR AcroForm",
                "DD2875 XFA",
                "Selectable PDF Text",
                "Operator",
            },
            StringComparer.Ordinal
        );
        if (provenance.Count > keys.Count)
            throw new InvalidDataException("A user extraction-provenance record exceeds its field limit.");
        foreach (KeyValuePair<string, object> pair in provenance)
        {
            if (!keys.Contains(pair.Key))
                throw new InvalidDataException("A user extraction-provenance record contains an unsupported field.");
            Dictionary<string, object> item = ObjectDictionary(pair.Value);
            string source = RequiredBoundedString(item, "source", 50, false, "extraction provenance"),
                timestamp = RequiredBoundedString(item, "verifiedAtUtc", 50, false, "extraction provenance");
            RequiredBoundedString(item, "detail", 500, true, "extraction provenance");
            OptionalBoundedString(item, "filename", 500, "extraction provenance");
            DateTime parsed;
            if (
                !sources.Contains(source)
                || !DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed)
            )
                throw new InvalidDataException("A user extraction-provenance record is invalid.");
        }
    }

    // Manifest v14 adds an optional per-user accountStatus: "inProgress" while the account is being created through
    // an open SAAR request. It is the only value, and a disabled record never carries it. The shared catalog always
    // stores catalog v7, so its version alone cannot stop an older release from opening the share and dropping the
    // field: a records file with an In Progress user must also require MinimumApplicationVersionForAccountStatus,
    // which every older release refuses. These checks run when a records file is read and when it is saved.
    internal static void ValidateUserAccountStatus(Dictionary<string, object> user, string minimumApplicationVersion)
    {
        if (!user.ContainsKey("accountStatus"))
            return;
        if (!"inProgress".Equals(user["accountStatus"] as string, StringComparison.Ordinal))
            throw new InvalidDataException("A user has an unsupported accountStatus.");
        if (!(user.ContainsKey("disabled") && user["disabled"] is bool && !(bool)user["disabled"]))
            throw new InvalidDataException("A disabled user cannot have an In Progress accountStatus.");
        if (CompareApplicationVersions(minimumApplicationVersion, MinimumApplicationVersionForAccountStatus) < 0)
            throw new InvalidDataException(
                "A records file with an In Progress user must require R.A.P.T.O.R. "
                    + MinimumApplicationVersionForAccountStatus
                    + " or newer, so that older releases refuse it."
            );
    }
}
