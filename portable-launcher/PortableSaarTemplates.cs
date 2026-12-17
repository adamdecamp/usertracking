using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// A system can keep several blank DD 2875 forms while it moves between form revisions, because requests still arrive
/// on the older form. The first form keeps the original Template\DD2875_Blank.pdf/.json pair (id "blank"); each form
/// added after it is Template\DD2875_revN.pdf/.json. Template\DD2875_Templates.json names the default form, which is
/// the one new requests attach. Forms are added, replaced or made the default; none is ever deleted here.
/// </summary>
internal sealed partial class PortableStorage
{
    internal const string SaarTemplateIndexFilename = "DD2875_Templates.json";
    private const int SaarTemplateLabelLimit = 80;

    /// <summary>"blank" or rev2 through rev9999. Checked before any path is built from an id.</summary>
    internal static bool SaarTemplateId(string value)
    {
        return value != null
            && Regex.IsMatch(value, @"^(?:blank|rev(?:[2-9]|[1-9][0-9]{1,3}))\z", RegexOptions.CultureInvariant);
    }

    // An explicit table, not a name derived from the id: the first form keeps the file names it has always had.
    private static string SaarTemplatePdfName(string id)
    {
        return String.Equals(id, "blank", StringComparison.Ordinal) ? SaarFormFilename : "DD2875_" + id + ".pdf";
    }

    private static string SaarTemplateMapName(string id)
    {
        return String.Equals(id, "blank", StringComparison.Ordinal) ? SaarFormMapFilename : "DD2875_" + id + ".json";
    }

    private static int SaarTemplateOrder(string id)
    {
        return String.Equals(id, "blank", StringComparison.Ordinal)
            ? 0
            : Int32.Parse(id.Substring(3), NumberStyles.None, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The stored forms: each whose PDF or map is in Template under the name RAPTOR writes, "blank" first, then revN in
    /// number order. revN names must match exactly; the original pair is matched as Windows always opened it.
    /// </summary>
    private List<string> SaarTemplateIds(string systemId)
    {
        string directory = Path.Combine(Root(systemId), TemplateDirectoryName);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(directory))
            foreach (string path in Directory.GetFiles(directory, "DD2875_*"))
            {
                string name = Path.GetFileName(path);
                if (
                    String.Equals(name, SaarFormFilename, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(name, SaarFormMapFilename, StringComparison.OrdinalIgnoreCase)
                )
                {
                    ids.Add("blank");
                    continue;
                }
                string id = Path.GetFileNameWithoutExtension(name).Substring("DD2875_".Length);
                if (
                    !String.Equals(id, "blank", StringComparison.Ordinal)
                    && SaarTemplateId(id)
                    && (
                        String.Equals(name, SaarTemplatePdfName(id), StringComparison.Ordinal)
                        || String.Equals(name, SaarTemplateMapName(id), StringComparison.Ordinal)
                    )
                )
                    ids.Add(id);
            }
        return ids.OrderBy(SaarTemplateOrder).ToList();
    }

    /// <summary>The id DD2875_Templates.json names, or null when it is missing, unreadable or names no valid id.</summary>
    private string ReadSaarTemplateIndex(string systemId)
    {
        string path = SaarFormReadPath(systemId, SaarTemplateIndexFilename);
        if (!File.Exists(path))
            return null;
        try
        {
            var index = json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
            if (index == null || !index.ContainsKey("version") || !Equals(index["version"], 1))
                return null;
            string id = index.ContainsKey("default") ? index["default"] as string : null;
            return SaarTemplateId(id) ? id : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private bool SaarTemplateUsable(string systemId, string id, Dictionary<string, Dictionary<string, object>> cache)
    {
        return Equals(SaarTemplateStatus(systemId, id, cache)["configured"], true);
    }

    /// <summary>
    /// The default form: the one DD2875_Templates.json names when it is usable, else "blank" when usable, else the
    /// lowest usable revN; null when no form is usable. indexed is what ReadSaarTemplateIndex returned.
    /// </summary>
    private string SaarDefaultTemplateId(
        string systemId,
        List<string> ids,
        string indexed,
        Dictionary<string, Dictionary<string, object>> cache
    )
    {
        if (indexed != null && ids.Contains(indexed) && SaarTemplateUsable(systemId, indexed, cache))
            return indexed;
        return ids.FirstOrDefault(id => SaarTemplateUsable(systemId, id, cache));
    }

    /// <summary>
    /// The GET reply: the default form's status at the top level, exactly as the single-form release reported it,
    /// then "default" and one row per stored form. A form is read and hashed again only when it or its map changed
    /// (PortableSaarTemplateCache.cs).
    /// </summary>
    private Dictionary<string, object> SaarTemplatesStatus(string systemId)
    {
        var cache = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        List<string> ids = SaarTemplateIds(systemId);
        string indexed = ReadSaarTemplateIndex(systemId),
            defaultId = SaarDefaultTemplateId(systemId, ids, indexed, cache);
        List<string> listed = ids;
        if (indexed != null && !ids.Contains(indexed))
            listed = ids.Concat(new[] { indexed }).OrderBy(SaarTemplateOrder).ToList();
        var rows = new List<object>();
        foreach (string id in listed)
        {
            bool stored = ids.Contains(id);
            Dictionary<string, object> status = stored
                ? SaarTemplateStatus(systemId, id, cache)
                : new Dictionary<string, object> { { "configured", false } };
            string pdfName = SaarTemplatePdfName(id);
            if (Equals(status["configured"], true))
            {
                rows.Add(
                    new Dictionary<string, object>
                    {
                        { "id", id },
                        { "label", status["label"] },
                        { "filename", status["filename"] },
                        { "sha256", status["sha256"] },
                        { "size", status["size"] },
                        { "saved", status["saved"] },
                        { "map", status["map"] },
                        { "default", String.Equals(id, defaultId, StringComparison.Ordinal) },
                    }
                );
                continue;
            }
            string problem = status.ContainsKey("problem")
                ? Convert.ToString(status["problem"], CultureInfo.InvariantCulture)
                : "Template\\"
                    + (File.Exists(SaarFormReadPath(systemId, pdfName)) ? SaarTemplateMapName(id) : pdfName)
                    + " is missing. Set up the form again.";
            if (String.Equals(id, indexed, StringComparison.Ordinal))
            {
                string note =
                    "Template\\"
                    + SaarTemplateIndexFilename
                    + " names this form as the default, but it is not "
                    + (stored ? "usable" : "stored")
                    + (defaultId == null ? "." : ", so " + SaarTemplatePdfName(defaultId) + " is the default instead.");
                problem = stored ? note + " " + problem : note;
            }
            rows.Add(
                new Dictionary<string, object>
                {
                    { "id", id },
                    { "filename", pdfName },
                    { "problem", problem },
                }
            );
        }
        Dictionary<string, object> result = LegacySaarFormStatus(
            SaarTemplateStatus(systemId, defaultId ?? "blank", cache)
        );
        result["default"] = defaultId;
        result["templates"] = rows;
        return result;
    }

    private static string RequestedSaarTemplateId(Dictionary<string, object> request, bool required)
    {
        if (!request.ContainsKey("id") || request["id"] == null)
        {
            if (required)
                throw new InvalidDataException("The DD 2875 form request must name the form.");
            return null;
        }
        string id = request["id"] as string;
        if (!SaarTemplateId(id))
            throw new InvalidDataException("The DD 2875 form id is invalid.");
        return id;
    }

    /// <summary>
    /// POST: add a form (the original Blank pair when no form is stored yet, else the next revN), replace one stored
    /// form by id, or make a usable stored form the default. A form already stored under another id is refused.
    /// </summary>
    private void SaarTemplateOperation(string systemId, Dictionary<string, object> request)
    {
        if (request.ContainsKey("op"))
        {
            if (!String.Equals(request["op"] as string, "default", StringComparison.Ordinal))
                throw new InvalidDataException("The DD 2875 form request names an unknown operation.");
            string chosen = RequestedSaarTemplateId(request, true);
            lock (RootLock(systemId))
            {
                var cache = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
                if (!SaarTemplateIds(systemId).Contains(chosen) || !SaarTemplateUsable(systemId, chosen, cache))
                    throw new InvalidDataException("Only a stored DD 2875 form with no problem can be the default.");
                WriteSaarTemplateDefault(
                    systemId,
                    chosen,
                    Convert.ToString(SaarTemplateStatus(systemId, chosen, cache)["label"], CultureInfo.InvariantCulture)
                );
            }
            return;
        }
        string hash;
        byte[] bytes = ValidSaarFormUpload(request, out hash);
        Dictionary<string, object> map = ValidSaarFieldMap(request["map"]);
        string requested = RequestedSaarTemplateId(request, false),
            label = "";
        if (request.ContainsKey("label") && request["label"] != null)
        {
            label = request["label"] as string;
            if (label == null || !ValidSaarTemplateLabel(label))
                throw new InvalidDataException("A DD 2875 form label can be up to 80 printable characters, with no semicolon.");
            label = label.Trim();
        }
        if (request.ContainsKey("makeDefault") && !(request["makeDefault"] is bool))
            throw new InvalidDataException("The DD 2875 form request has an invalid default choice.");
        bool makeDefault = request.ContainsKey("makeDefault") && (bool)request["makeDefault"];
        lock (RootLock(systemId))
        {
            var cache = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            List<string> ids = SaarTemplateIds(systemId);
            string indexed = ReadSaarTemplateIndex(systemId);
            // Replace on the row of a form the index names but that has no files fills that form in.
            bool filling = requested != null && !ids.Contains(requested);
            if (filling && !String.Equals(requested, indexed, StringComparison.Ordinal))
                throw new InvalidDataException("That DD 2875 form is not stored, so it cannot be replaced.");
            string id = requested ?? NextSaarTemplateId(systemId, ids, indexed);
            if (id == null)
                throw new InvalidDataException("This system already stores the most DD 2875 forms RAPTOR allows.");
            foreach (string other in ids.Where(other => !String.Equals(other, id, StringComparison.Ordinal)).ToList())
            {
                string otherPath = SaarFormPath(systemId, SaarTemplatePdfName(other));
                if (
                    !File.Exists(otherPath)
                    || new FileInfo(otherPath).Length > SaarFormLimit
                    || !String.Equals(
                        Sha256Bytes(File.ReadAllBytes(otherPath)),
                        hash,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    continue;
                Dictionary<string, object> otherStatus = SaarTemplateStatus(systemId, other, cache);
                if (!Equals(otherStatus["configured"], true))
                {
                    if (requested != null)
                        throw new InvalidDataException(
                            "This form is already stored as "
                                + SaarTemplatePdfName(other)
                                + ", which is not usable. Use Replace on that form."
                        );
                    // An earlier add stopped after writing the PDF: complete that pair instead of storing the form twice.
                    id = other;
                    break;
                }
                string otherLabel = otherStatus.ContainsKey("label")
                    ? Convert.ToString(otherStatus["label"], CultureInfo.InvariantCulture)
                    : "";
                throw new InvalidDataException(
                    "This form is already stored as "
                        + (otherLabel.Length > 0 ? otherLabel : SaarTemplatePdfName(other))
                        + "."
                );
            }
            var stored = new Dictionary<string, object>
            {
                { "version", 1 },
                { "sha256", hash },
                { "saved", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                { "map", map },
            };
            if (label.Length > 0)
                stored["label"] = label;
            string pdfName = SaarTemplatePdfName(id);
            // The map names the form it describes by hash, so a form replaced by hand is never read with another form's map.
            AtomicWrite(SaarFormPath(systemId, pdfName), bytes);
            AtomicWrite(
                SaarFormPath(systemId, SaarTemplateMapName(id)),
                Encoding.UTF8.GetBytes(json.Serialize(stored))
            );
            ClearSaarTemplateCache(systemId);
            AppendAudit(
                systemId,
                "DD 2875 TEMPLATE "
                    + (requested == null || filling ? "ADDED" : "REPLACED")
                    + ": Template\\"
                    + pdfName
                    + "; label "
                    + (label.Length > 0 ? CleanLine(label, SaarTemplateLabelLimit) : "(none)")
                    + "; SHA-256 "
                    + hash
                    + "; signature stages "
                    + String.Join(
                        ", ",
                        SaarStageKeys
                            .Where(map.ContainsKey)
                            .Select(key =>
                                key + "=" + CleanLine(Convert.ToString(map[key], CultureInfo.InvariantCulture), 120)
                            )
                    )
            );
            if (makeDefault)
                WriteSaarTemplateDefault(systemId, id, label);
        }
    }

    /// <summary>
    /// A new form's id: "blank" when none is stored, else the revN after every stored form and after the form the index
    /// names (so an add never silently becomes the default), skipping any revN whose PDF or map is in Template under any
    /// letter case. Null when rev9999 is taken.
    /// </summary>
    private string NextSaarTemplateId(string systemId, List<string> ids, string indexed)
    {
        if (ids.Count == 0)
            return "blank";
        int next = Math.Max(2, SaarTemplateOrder(ids.Last()) + 1);
        if (indexed != null)
            next = Math.Max(next, SaarTemplateOrder(indexed) + 1);
        for (; next <= 9999; next++)
        {
            string id = "rev" + next.ToString(CultureInfo.InvariantCulture);
            if (
                !File.Exists(SaarFormPath(systemId, SaarTemplatePdfName(id)))
                && !File.Exists(SaarFormPath(systemId, SaarTemplateMapName(id)))
            )
                return id;
        }
        return null;
    }

    private void WriteSaarTemplateDefault(string systemId, string id, string label)
    {
        AtomicWrite(
            SaarFormPath(systemId, SaarTemplateIndexFilename),
            Encoding.UTF8.GetBytes(
                json.Serialize(new Dictionary<string, object> { { "version", 1 }, { "default", id } })
            )
        );
        ClearSaarTemplateCache(systemId);
        AppendAudit(
            systemId,
            "DD 2875 DEFAULT TEMPLATE: Template\\"
                + SaarTemplatePdfName(id)
                + (String.IsNullOrEmpty(label) ? "" : " (" + CleanLine(label, SaarTemplateLabelLimit) + ")")
        );
    }

    /// <summary>
    /// The bytes of one stored form (null id = the default), after checking they still match the SHA-256 recorded when
    /// the form was set up. The id is checked before any path is built from it. The bytes come from the form cache when
    /// the form is unchanged, and are hashed against the recorded SHA-256 every time either way.
    /// </summary>
    private byte[] ReadSaarTemplateBytes(string systemId, string id, out string filename)
    {
        if (id != null && !SaarTemplateId(id))
            throw new InvalidDataException("The DD 2875 form id is invalid.");
        lock (RootLock(systemId))
        {
            var cache = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            List<string> ids = SaarTemplateIds(systemId);
            string chosen =
                id ?? SaarDefaultTemplateId(systemId, ids, ReadSaarTemplateIndex(systemId), cache) ?? "blank";
            byte[] blank = null;
            Dictionary<string, object> status = ids.Contains(chosen)
                ? ReadSaarTemplate(systemId, chosen, true, out blank)
                : new Dictionary<string, object> { { "configured", false } };
            if (!Equals(status["configured"], true))
                throw new InvalidDataException(
                    status.ContainsKey("problem") ? Convert.ToString(status["problem"], CultureInfo.InvariantCulture)
                    : id == null ? "Set up this system's DD 2875 form in System Tools first."
                    : "That DD 2875 form is not stored on this system."
                );
            filename = Convert.ToString(status["filename"], CultureInfo.InvariantCulture);
            if (
                blank == null
                || !String.Equals(
                    Sha256Bytes(blank),
                    Convert.ToString(status["sha256"], CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new InvalidDataException("The DD 2875 form changed while it was read. Try again.");
            return blank;
        }
    }

    /// <summary>New requests attach the default form, under its own file name.</summary>
    private string StageSaarFormAttachment(string systemId)
    {
        string filename;
        byte[] bytes = ReadSaarTemplateBytes(systemId, null, out filename);
        return StageOutlookAttachmentBytes(bytes, filename);
    }

    /// <summary>The file name an Outlook draft's "saar-form" attachment is reported under: the default form's.</summary>
    public string SaarFormAttachmentName(string systemId)
    {
        try
        {
            lock (RootLock(systemId))
            {
                Dictionary<string, object> status = SaarFormStatus(systemId);
                return Equals(status["configured"], true)
                    ? Convert.ToString(status["filename"], CultureInfo.InvariantCulture)
                    : SaarFormFilename;
            }
        }
        catch (IOException)
        {
            // Only the reported name depends on this read; the draft itself already staged the hash-checked form.
            return SaarFormFilename;
        }
        catch (UnauthorizedAccessException)
        {
            return SaarFormFilename;
        }
    }
}
