using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>An open SAAR request as Outlook intake needs it: who it is for, its copy-name prefix and its stored copies.</summary>
internal sealed class OutlookSaarRequest
{
    internal string Label,
        Prefix,
        Organization;
    internal readonly HashSet<string> Copies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Outlook intake and open SAAR requests. A returned SAAR that RAPTOR sent out under its copy attachment name goes to
/// the organization's local "&lt;ORG&gt; New SAARs" folder instead of the organization folder, so Sync never offers it
/// for REWORK; an exact copy already stored on an open request is skipped. The requests come from the working database
/// that OutlookRecordedEvidence already reads; when it cannot be read, nothing here applies and intake works as before.
/// The copy name is rebuilt for each request and compared, never parsed, with the same rules as
/// app/domain/saar-request-returns.ts and the shared vectors in tests/fixtures/saar/copy-name-vectors.json.
/// Everything here is local: the New SAARs folder is in the local workspace and is never published.
/// </summary>
internal sealed partial class PortableStorage
{
    // JavaScript's \s and String.prototype.trim set, so a name trims exactly as in the TypeScript matcher.
    private static readonly char[] SaarCopyNameTrim =
        "\t\n\v\f\r \u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF".ToCharArray();
    private static readonly Regex SaarCopyNameSymbols = new Regex("[^A-Za-z0-9 ()-]+", RegexOptions.CultureInvariant);
    private static readonly Regex SaarCopyNameSpaces = new Regex(" +", RegexOptions.CultureInvariant);

    // Case-insensitive letters are spelled out and digits are ASCII only, so no culture or non-ASCII digit or letter
    // can match where the TypeScript matcher would not; \z because .NET's $ also matches before a final newline.
    private static readonly Regex SaarCopyNameSuffix = new Regex(
        "^[0-9]{2}(?:_[0-9]{1,3}| ?\\([0-9]{1,3}\\))?(?:_[Rr][A-Za-z0-9]{1,16})?\\.[Pp][Dd][Ff]\\z",
        RegexOptions.CultureInvariant
    );
    private static readonly Regex SaarCopyNameRework = new Regex(
        "^(?:[Rr][Ee][Ww][Oo][Rr][Kk][_ -])+",
        RegexOptions.CultureInvariant
    );

    /// <summary>One part of a copy attachment name: symbols other than ( ) and - become spaces, spaces become _, 40 characters at most.</summary>
    internal static string SaarCopyNamePart(string value)
    {
        string part = SaarCopyNameSpaces
            .Replace(SaarCopyNameSymbols.Replace(value ?? "", " "), " ")
            .Trim(' ')
            .Replace(' ', '_');
        if (part.Length > 40)
            part = part.Substring(0, 40);
        return part.Length > 0 ? part : "X";
    }

    /// <summary>"Last_First_(ORG)_SAAR_copy_": the start of every copy attachment name for this person.</summary>
    internal static string SaarCopyNamePrefix(string last, string first, string organization)
    {
        return SaarCopyNamePart(last)
            + "_"
            + SaarCopyNamePart(first)
            + "_("
            + SaarCopyNamePart(organization)
            + ")_SAAR_copy_";
    }

    /// <summary>True when the name, without its folder or leading REWORK_ markers, is a copy attachment name with this prefix.</summary>
    internal static bool MatchesSaarCopyName(string filename, string prefix)
    {
        string path = (filename ?? "").Replace('\\', '/'),
            name = SaarCopyNameRework.Replace(path.Substring(path.LastIndexOf('/') + 1).Trim(SaarCopyNameTrim), "");
        if (prefix == null || name.Length <= prefix.Length)
            return false;
        for (int index = 0; index < prefix.Length; index++)
            if (!SaarCopyNameCharEquals(name[index], prefix[index]))
                return false;
        return SaarCopyNameSuffix.IsMatch(name.Substring(prefix.Length));
    }

    // JavaScript's toLowerCase compared with an ASCII prefix: ASCII letters fold, and of all other characters only the
    // Kelvin sign lowers to a single ASCII letter (k).
    private static bool SaarCopyNameCharEquals(char name, char prefix)
    {
        char wanted = SaarCopyNameLower(prefix);
        return name == '\u212A' ? wanted == 'k' : SaarCopyNameLower(name) == wanted;
    }

    private static char SaarCopyNameLower(char value)
    {
        return value >= 'A' && value <= 'Z' ? (char)(value + 32) : value;
    }

    /// <summary>
    /// The open SAAR requests in the working database OutlookRecordedEvidence has already read (every system record in
    /// it, as the New SAARs routes read them), or null when they cannot be read, so intake then works as before.
    /// </summary>
    private static List<OutlookSaarRequest> OutlookOpenSaarRequests(Dictionary<string, object> database)
    {
        try
        {
            var open = new List<OutlookSaarRequest>();
            foreach (Dictionary<string, object> request in NewSaarRequests(database))
            {
                object value;
                var person = request.TryGetValue("person", out value) ? value as Dictionary<string, object> : null;
                if (NewSaarText(request, "status") != "open" || person == null)
                    continue;
                string last = NewSaarText(person, "last") ?? "",
                    first = NewSaarText(person, "first") ?? "",
                    organization = NewSaarText(person, "organization") ?? "";
                var item = new OutlookSaarRequest
                {
                    Label =
                        CleanLine((first.Trim() + " " + last.Trim()).Trim(), 100)
                        + " ("
                        + CleanLine(organization, 80)
                        + ")",
                    Prefix = SaarCopyNamePrefix(last, first, organization),
                    Organization = organization.Trim(),
                };
                foreach (Dictionary<string, object> copy in NewSaarList(request, "copies"))
                {
                    string sha256 = NewSaarText(copy, "sha256");
                    if (IsSha256((sha256 ?? "").ToLowerInvariant()))
                        item.Copies.Add(sha256);
                }
                open.Add(item);
            }
            return open;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Who the open request(s) holding this exact PDF as a stored copy are for, or null when none does.</summary>
    internal static string OutlookSaarCopyOwner(OutlookRecordedIndex index, string pdfSha256)
    {
        if (index == null || index.SaarRequests == null || String.IsNullOrEmpty(pdfSha256))
            return null;
        string[] owners = index
            .SaarRequests.Where(request => request.Copies.Contains(pdfSha256))
            .Select(request => request.Label)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (owners.Length == 0)
            return null;
        return owners.Length == 1
            ? owners[0]
            : owners[0] + " and " + (owners.Length - 1) + " other open request" + (owners.Length == 2 ? "" : "s");
    }

    /// <summary>True when the name is a copy attachment name of at least one open request (more than one still counts).</summary>
    internal static bool OutlookSaarCopyNamed(OutlookRecordedIndex index, string filename)
    {
        return index != null
            && index.SaarRequests != null
            && index.SaarRequests.Any(request => MatchesSaarCopyName(filename, request.Prefix));
    }

    /// <summary>
    /// The organization folder of a copy name whose (ORG) part names no folder: the copy name keeps ( ), turns . + and '
    /// into _ and cuts at 40 characters, so "St. Louis" is written St_Louis. It comes from the person.organization of
    /// the open request(s) the name matches; null when none matches, they name different organizations, or one names
    /// no organization folder, so the attachment is then held for an organization as before.
    /// </summary>
    internal static string OutlookSaarCopyOrganization(
        OutlookRecordedIndex index,
        string filename,
        string[] organizations
    )
    {
        if (index == null || index.SaarRequests == null || organizations == null)
            return null;
        string found = null;
        foreach (OutlookSaarRequest request in index.SaarRequests)
        {
            if (!MatchesSaarCopyName(filename, request.Prefix))
                continue;
            string folder = OutlookSaarRequestFolder(request.Organization, organizations);
            if (folder == null || (found != null && !String.Equals(found, folder, StringComparison.OrdinalIgnoreCase)))
                return null;
            found = folder;
        }
        return found;
    }

    // The organization folder named by a request's organization, as written or as its folder name.
    private static string OutlookSaarRequestFolder(string organization, string[] organizations)
    {
        string name = (organization ?? "").Trim();
        if (name.Length == 0)
            return null;
        string folder = SafePart(name, 80);
        return organizations.FirstOrDefault(value =>
            String.Equals(value, name, StringComparison.OrdinalIgnoreCase)
            || String.Equals(value, folder, StringComparison.OrdinalIgnoreCase)
        );
    }

    /// <summary>
    /// True when a held attachment released with no typed filename keeps its own name: it is a plain file name and a
    /// copy name of an open request for the chosen organization. Rewriting its (ORG) part with the organization token
    /// would break the copy name (St_Louis becomes St._Louis), and it would then wait for Sync instead.
    /// </summary>
    internal static bool OutlookSaarKeepsHeldName(OutlookRecordedIndex index, string heldName, string chosen)
    {
        string value = heldName ?? "";
        return index != null
            && index.SaarRequests != null
            && chosen != null
            && value.Length > 0
            && value.Length <= 180
            && SafePart(value, 180) == value
            && value.IndexOf("..", StringComparison.Ordinal) < 0
            && index.SaarRequests.Any(request =>
                MatchesSaarCopyName(value, request.Prefix)
                && OutlookSaarRequestFolder(request.Organization, new[] { chosen }) != null
            );
    }

    /// <summary>The skip for an attachment whose exact bytes are already a copy on an open SAAR request.</summary>
    private static Dictionary<string, object> OutlookSaarCopySkip(
        string filename,
        string organization,
        string sender,
        string received,
        string owner
    )
    {
        var entry = OutlookIntakeEntry(
            filename,
            organization,
            sender,
            received,
            "Already a copy on the SAAR request for "
                + owner
                + ". This exact PDF is already stored on that request, so it was not copied."
        );
        entry["recorded"] = true;
        return entry;
    }

    /// <summary>"&lt;ORG&gt; New SAARs": the folder name the operator sees for an organization folder name.</summary>
    internal static string OutlookNewSaarsName(string organization)
    {
        return SafePart(organization, 80) + NewSaarsSuffix;
    }

    /// <summary>
    /// Where an attachment taken in for this organization goes: its New SAARs folder for a copy of an open request,
    /// else the organization folder Sync reads. Both are local; the organization folder is created as it always was.
    /// Called under RootLock.
    /// </summary>
    private string OutlookIntakeDestination(string systemId, string organization, bool newSaars)
    {
        string intake = LocalIntakeDirectory(systemId, organization);
        return newSaars ? LocalNewSaarsDirectory(systemId, organization) : intake;
    }

    /// <summary>The New SAARs folders that exist under the local organization folders, by organization folder name.</summary>
    private static IEnumerable<KeyValuePair<string, string>> OutlookNewSaarsFolders(string organizationsRoot)
    {
        if (!Directory.Exists(organizationsRoot))
            yield break;
        foreach (string organizationRoot in Directory.EnumerateDirectories(organizationsRoot))
        {
            string organization = Path.GetFileName(organizationRoot),
                folder = Path.Combine(organizationRoot, OutlookNewSaarsName(organization));
            if (Directory.Exists(folder))
                yield return new KeyValuePair<string, string>(organization, folder);
        }
    }
}
