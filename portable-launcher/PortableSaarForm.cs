using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// The blank DD 2875 (SAAR) one information system fills in. The operator supplies the official form; RAPTOR keeps it
/// in Template\ beside the other managed templates, with the operator-confirmed map from each signature stage to the
/// form's signature field. Stage tracking reads only the mapped fields, so it never guesses at a form revision.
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

    private string SaarFormPath(string systemId, string filename)
    {
        string directory = Path.Combine(Root(systemId), TemplateDirectoryName);
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, filename);
    }

    /// <summary>GET returns the form's status; POST (Full Access) replaces the form and its signature map.</summary>
    public string SaarFormSetting(string systemId, string method, byte[] requestBody)
    {
        if (String.Equals(method, "POST", StringComparison.Ordinal))
            StoreSaarForm(systemId, requestBody);
        lock (RootLock(systemId))
            return json.Serialize(SaarFormStatus(systemId));
    }

    private void StoreSaarForm(string systemId, byte[] requestBody)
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
        if (
            request == null
            || !request.ContainsKey("pdf")
            || !request.ContainsKey("sha256")
            || !request.ContainsKey("map")
        )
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
        string hash = Sha256Bytes(bytes);
        if (
            !String.Equals(
                hash,
                Convert.ToString(request["sha256"], CultureInfo.InvariantCulture),
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidDataException("The DD 2875 form changed in transit. Choose the form again.");
        using (var memory = new MemoryStream(bytes, false))
            ValidatePdfStream(memory, SaarFormFilename, bytes.Length);
        Dictionary<string, object> map = ValidSaarFieldMap(request["map"]);
        lock (RootLock(systemId))
        {
            string pdfPath = SaarFormPath(systemId, SaarFormFilename),
                mapPath = SaarFormPath(systemId, SaarFormMapFilename),
                saved = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            // The map names the form it describes by hash, so a form replaced by hand is never read with another form's map.
            AtomicWrite(pdfPath, bytes);
            AtomicWrite(
                mapPath,
                Encoding.UTF8.GetBytes(
                    json.Serialize(
                        new Dictionary<string, object>
                        {
                            { "version", 1 },
                            { "sha256", hash },
                            { "saved", saved },
                            { "map", map },
                        }
                    )
                )
            );
            AppendAudit(
                systemId,
                "DD 2875 FORM SET: Template\\"
                    + SaarFormFilename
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
        }
    }

    internal Dictionary<string, object> SaarFormStatus(string systemId)
    {
        string pdfPath = SaarFormPath(systemId, SaarFormFilename),
            mapPath = SaarFormPath(systemId, SaarFormMapFilename);
        if (!File.Exists(pdfPath) || !File.Exists(mapPath))
            return new Dictionary<string, object> { { "configured", false } };
        var info = new FileInfo(pdfPath);
        if (info.Length <= 0 || info.Length > SaarFormLimit)
            return SaarFormProblem(
                "The DD 2875 form in Template is empty or exceeds the 25 MB limit. Set up the form again."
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
            return SaarFormProblem("The DD 2875 signature map in Template is unreadable. Set up the form again.");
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
                    + SaarFormFilename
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
            { "filename", SaarFormFilename },
            { "sha256", hash },
            { "size", info.Length },
            {
                "saved",
                stored.ContainsKey("saved") ? Convert.ToString(stored["saved"], CultureInfo.InvariantCulture) : ""
            },
            { "map", map },
        };
    }

    private static Dictionary<string, object> SaarFormProblem(string message)
    {
        return new Dictionary<string, object> { { "configured", false }, { "problem", message } };
    }
}
