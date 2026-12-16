using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// The blank DD 2875 (SAAR) forms one information system fills in. The operator supplies each official form; RAPTOR
/// keeps them in Template\ beside the other managed templates, each with the operator-confirmed map from each signature
/// stage to the form's signature field. Stage tracking reads only the mapped fields, so it never guesses at a form
/// revision. PortableSaarTemplates.cs keeps the set of forms and which one is the default.
/// </summary>
internal sealed partial class PortableStorage
{
    internal const string SaarFormFilename = "DD2875_Blank.pdf",
        SaarFormMapFilename = "DD2875_Blank.json";
    internal const long SaarFormLimit = 25L * 1024 * 1024;
    internal static readonly string[] SaarStageKeys =
    {
        "requester",
        "supervisor",
        "informationOwner",
        "isso",
        "securityManager",
        "accountCreated",
    };

    /// <summary>Only the Information Owner block may be left out: many systems have no separate owner signature.</summary>
    internal static bool SaarStageOptional(string key)
    {
        return String.Equals(key, "informationOwner", StringComparison.Ordinal);
    }

    internal static Dictionary<string, object> ValidSaarFieldMap(object value)
    {
        var map = value as Dictionary<string, object>;
        if (map == null)
            throw new InvalidDataException("The DD 2875 signature map is missing.");
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object> entry in map)
        {
            if (Array.IndexOf(SaarStageKeys, entry.Key) < 0)
                throw new InvalidDataException("The DD 2875 signature map names an unknown stage.");
            string field = Convert.ToString(entry.Value, CultureInfo.InvariantCulture) ?? "";
            if (field.Length == 0 && SaarStageOptional(entry.Key))
                continue;
            if (field.Trim().Length == 0 || field.Length > 300 || field.Any(Char.IsControl))
                throw new InvalidDataException(
                    "Each DD 2875 signature stage needs one signature field name of up to 300 characters."
                );
            if (!used.Add(field))
                throw new InvalidDataException("A DD 2875 signature field can mark only one stage.");
            result[entry.Key] = field;
        }
        foreach (string key in SaarStageKeys)
            if (!SaarStageOptional(key) && !result.ContainsKey(key))
                throw new InvalidDataException("The DD 2875 signature map has no field for the " + key + " stage.");
        return result;
    }

    // Printable only: no control, format (bidi or zero-width), separator, surrogate, private-use or unassigned
    // character, and no ';', which separates the fields of the audit line the label is written into.
    private static bool ValidSaarTemplateLabel(string label)
    {
        string trimmed = label.Trim();
        return trimmed.Length <= SaarTemplateLabelLimit
            && trimmed.All(character =>
            {
                switch (Char.GetUnicodeCategory(character))
                {
                    case UnicodeCategory.Control:
                    case UnicodeCategory.Format:
                    case UnicodeCategory.LineSeparator:
                    case UnicodeCategory.ParagraphSeparator:
                    case UnicodeCategory.Surrogate:
                    case UnicodeCategory.PrivateUse:
                    case UnicodeCategory.OtherNotAssigned:
                        return false;
                }
                return character != ';';
            });
    }

    private static string StoredSaarTemplateLabel(Dictionary<string, object> stored)
    {
        string label = stored.ContainsKey("label") ? stored["label"] as string : null;
        return label != null && ValidSaarTemplateLabel(label) ? label.Trim() : "";
    }

    // Reads never create the Template folder; every write goes through AtomicWrite, which creates it.
    private string SaarFormPath(string systemId, string filename)
    {
        return Path.Combine(Root(systemId), TemplateDirectoryName, filename);
    }

    /// <summary>
    /// GET returns the default form's status at the top level, plus every stored form; POST (Full Access) adds or
    /// replaces one form with its signature map, or makes a stored form the default.
    /// </summary>
    public string SaarFormSetting(string systemId, string method, byte[] requestBody)
    {
        if (String.Equals(method, "POST", StringComparison.Ordinal))
            SaarTemplateOperation(systemId, ReadSaarFormRequest(requestBody));
        lock (RootLock(systemId))
            return json.Serialize(SaarTemplatesStatus(systemId));
    }

    private Dictionary<string, object> ReadSaarFormRequest(byte[] requestBody)
    {
        Dictionary<string, object> request;
        try
        {
            request =
                json.DeserializeObject(Encoding.UTF8.GetString(requestBody ?? new byte[0]))
                as Dictionary<string, object>;
        }
        catch (Exception error)
        {
            throw new InvalidDataException("The DD 2875 form request is not valid JSON.", error);
        }
        if (request == null)
            throw new InvalidDataException("The DD 2875 form request is not valid JSON.");
        return request;
    }

    /// <summary>Checks an uploaded form as the first setup always has: base64, size, hash and PDF shape.</summary>
    private byte[] ValidSaarFormUpload(Dictionary<string, object> request, out string hash)
    {
        if (!request.ContainsKey("pdf") || !request.ContainsKey("sha256") || !request.ContainsKey("map"))
            throw new InvalidDataException(
                "The DD 2875 form request must include the PDF, its SHA-256, and the signature map."
            );
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(Convert.ToString(request["pdf"], CultureInfo.InvariantCulture) ?? "");
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("The DD 2875 form is not valid base64.", error);
        }
        if (bytes.Length == 0 || bytes.LongLength > SaarFormLimit)
            throw new InvalidDataException("The DD 2875 form is empty or exceeds the 25 MB limit.");
        hash = Sha256Bytes(bytes);
        if (
            !String.Equals(
                hash,
                Convert.ToString(request["sha256"], CultureInfo.InvariantCulture),
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidDataException("The DD 2875 form changed in transit. Choose the form again.");
        using (var memory = new MemoryStream(bytes, false))
            ValidatePdfStream(memory, "The DD 2875 form", bytes.Length);
        return bytes;
    }

    /// <summary>
    /// The default form's status in the shape the single-form release returned: configured, filename, sha256, size,
    /// saved and map, or configured false with an optional problem.
    /// </summary>
    internal Dictionary<string, object> SaarFormStatus(string systemId)
    {
        var cache = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        string id = SaarDefaultTemplateId(systemId, SaarTemplateIds(systemId), cache);
        return LegacySaarFormStatus(SaarTemplateStatus(systemId, id ?? "blank", cache));
    }

    private static Dictionary<string, object> LegacySaarFormStatus(Dictionary<string, object> status)
    {
        return status
            .Where(entry => !String.Equals(entry.Key, "label", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
    }

    private Dictionary<string, object> SaarTemplateStatus(
        string systemId,
        string id,
        Dictionary<string, Dictionary<string, object>> cache
    )
    {
        Dictionary<string, object> status;
        if (cache.TryGetValue(id, out status))
            return status;
        status = ReadSaarTemplateStatus(systemId, id);
        cache[id] = status;
        return status;
    }

    /// <summary>One stored form's status; a usable form also carries its label, which the top level leaves out.</summary>
    private Dictionary<string, object> ReadSaarTemplateStatus(string systemId, string id)
    {
        string pdfName = SaarTemplatePdfName(id),
            pdfPath = SaarFormPath(systemId, pdfName),
            mapPath = SaarFormPath(systemId, SaarTemplateMapName(id));
        if (!File.Exists(pdfPath) || !File.Exists(mapPath))
            return new Dictionary<string, object> { { "configured", false } };
        var info = new FileInfo(pdfPath);
        if (info.Length <= 0 || info.Length > SaarFormLimit)
            return SaarFormProblem(
                "Template\\" + pdfName + " is empty or exceeds the 25 MB limit. Set up the form again."
            );
        Dictionary<string, object> stored;
        try
        {
            stored = json.DeserializeObject(File.ReadAllText(mapPath, Encoding.UTF8)) as Dictionary<string, object>;
        }
        catch (Exception)
        {
            stored = null;
        }
        if (stored == null || !stored.ContainsKey("sha256") || !stored.ContainsKey("map"))
            return SaarFormProblem(
                "The DD 2875 signature map for Template\\" + pdfName + " is unreadable. Set up the form again."
            );
        string hash = Sha256Bytes(File.ReadAllBytes(pdfPath));
        if (
            !String.Equals(
                hash,
                Convert.ToString(stored["sha256"], CultureInfo.InvariantCulture),
                StringComparison.OrdinalIgnoreCase
            )
        )
            return SaarFormProblem(
                "Template\\"
                    + pdfName
                    + " changed after it was set up, so its signature map no longer applies. Set up the form again."
            );
        Dictionary<string, object> map;
        try
        {
            map = ValidSaarFieldMap(stored["map"]);
        }
        catch (InvalidDataException error)
        {
            return SaarFormProblem(error.Message + " Set up the form again.");
        }
        return new Dictionary<string, object>
        {
            { "configured", true },
            { "filename", pdfName },
            { "sha256", hash },
            { "size", info.Length },
            {
                "saved",
                stored.ContainsKey("saved") ? Convert.ToString(stored["saved"], CultureInfo.InvariantCulture) : ""
            },
            { "map", map },
            { "label", StoredSaarTemplateLabel(stored) },
        };
    }

    private static Dictionary<string, object> SaarFormProblem(string message)
    {
        return new Dictionary<string, object> { { "configured", false }, { "problem", message } };
    }
}
