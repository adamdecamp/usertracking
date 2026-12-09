using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

internal sealed partial class PortableStorage
{
    // Manifest v12 adds optional per-system organization notice policies: an organization whose users are not
    // emailed directly, and the 1-4 group email addresses its notices go to instead.
    internal static void ValidateSystemOrganizationNoticePolicies(Dictionary<string, object> system)
    {
        if (!system.ContainsKey("organizationNoticePolicies"))
            return;
        object[] policies = system["organizationNoticePolicies"] as object[];
        if (policies == null || policies.Length > 500)
            throw new InvalidDataException("A system record has an invalid organizationNoticePolicies list.");
        var organizations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (object raw in policies)
        {
            Dictionary<string, object> policy = raw as Dictionary<string, object>;
            if (policy == null || policy.Keys.Any(key => key != "organization" && key != "groupEmails"))
                throw new InvalidDataException("An organization notice policy is invalid.");
            string organization = RequiredBoundedString(
                policy,
                "organization",
                200,
                false,
                "organization notice policy"
            );
            if (String.IsNullOrWhiteSpace(organization) || !organizations.Add(organization.Trim()))
                throw new InvalidDataException("The organization notice policies name an organization twice.");
            object[] emails = policy.ContainsKey("groupEmails") ? policy["groupEmails"] as object[] : null;
            if (emails == null || emails.Length < 1 || emails.Length > 4)
                throw new InvalidDataException(
                    "An organization notice policy must have between 1 and 4 group email addresses."
                );
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object emailRaw in emails)
            {
                string email = emailRaw as string;
                if (
                    email == null
                    || email.Length > 254
                    || !Regex.IsMatch(
                        email,
                        @"^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
                    )
                    || !seen.Add(email)
                )
                    throw new InvalidDataException("An organization notice policy has an invalid group email address.");
            }
        }
    }
}
