using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

/// <summary>
/// Every SAAR Requests open, DD 2875 Form open and Outlook draft needs the status of the stored forms. Reading and
/// hashing each 25 MB form from the system folder every time made those slow, so each form's status, and its checked
/// bytes while they fit the memory limit, is kept per system folder. An entry is used only while the PDF keeps the
/// length and last write time it had when it was hashed and its map file keeps the same SHA-256; otherwise the form
/// is read and hashed again. Bytes handed out are always hashed again against the SHA-256 in the map. Add, Replace and
/// Make Default still write straight to the system folder and clear that folder's entries.
/// </summary>
internal sealed partial class PortableStorage
{
    private const long SaarTemplateCacheByteLimit = 64L * 1024 * 1024;
    private readonly object saarTemplateCacheLock = new object();
    private readonly Dictionary<string, SaarTemplateCacheEntry> saarTemplateCache = new Dictionary<
        string,
        SaarTemplateCacheEntry
    >(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many times a form's PDF was read in full from the system folder. Tests count reads with it.</summary>
    internal int SaarTemplatePdfReads;

    private sealed class SaarTemplateCacheEntry
    {
        public long Length;
        public DateTime WrittenUtc;
        public string MapSha256;
        public Dictionary<string, object> Status;
        public byte[] Bytes;
    }

    private string SaarTemplateCacheFolder(string systemId)
    {
        return Path.GetFullPath(Path.Combine(Root(systemId), TemplateDirectoryName))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>Forgets every form kept for this system folder, after a form or the default is written.</summary>
    private void ClearSaarTemplateCache(string systemId)
    {
        string prefix = SaarTemplateCacheFolder(systemId) + Path.DirectorySeparatorChar;
        lock (saarTemplateCacheLock)
            foreach (
                string key in saarTemplateCache
                    .Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList()
            )
                saarTemplateCache.Remove(key);
    }

    private byte[] ReadSaarTemplatePdf(string path)
    {
        Interlocked.Increment(ref SaarTemplatePdfReads);
        return File.ReadAllBytes(path);
    }

    private Dictionary<string, object> ReadSaarTemplateStatus(string systemId, string id)
    {
        byte[] ignored;
        return ReadSaarTemplate(systemId, id, false, out ignored);
    }

    /// <summary>
    /// One stored form's status; a usable form also carries its label, which the top level leaves out. With
    /// wantBytes, bytes is the form's PDF for a usable form (the caller hashes it against the status SHA-256), else null.
    /// </summary>
    private Dictionary<string, object> ReadSaarTemplate(string systemId, string id, bool wantBytes, out byte[] bytes)
    {
        bytes = null;
        string pdfName = SaarTemplatePdfName(id),
            pdfPath = SaarFormReadPath(systemId, pdfName),
            mapPath = SaarFormReadPath(systemId, SaarTemplateMapName(id)),
            key = SaarTemplateCacheFolder(systemId) + Path.DirectorySeparatorChar + id;
        if (!File.Exists(pdfPath) || !File.Exists(mapPath))
            return new Dictionary<string, object> { { "configured", false } };
        var info = new FileInfo(pdfPath);
        if (info.Length <= 0 || info.Length > SaarFormLimit)
            return SaarFormProblem(
                "Template\\" + pdfName + " is empty or exceeds the 25 MB limit. Set up the form again."
            );
        long length = info.Length;
        DateTime written = info.LastWriteTimeUtc;
        byte[] mapBytes = File.ReadAllBytes(mapPath);
        string mapHash = Sha256Bytes(mapBytes);
        SaarTemplateCacheEntry entry;
        lock (saarTemplateCacheLock)
            saarTemplateCache.TryGetValue(key, out entry);
        if (
            entry != null
            && entry.Length == length
            && entry.WrittenUtc == written
            && String.Equals(entry.MapSha256, mapHash, StringComparison.Ordinal)
        )
        {
            if (wantBytes && Equals(entry.Status["configured"], true))
                bytes = entry.Bytes != null ? (byte[])entry.Bytes.Clone() : ReadSaarTemplatePdf(pdfPath);
            return entry.Status;
        }
        Dictionary<string, object> stored;
        try
        {
            using (var reader = new StreamReader(new MemoryStream(mapBytes, false), Encoding.UTF8, true))
                stored = json.DeserializeObject(reader.ReadToEnd()) as Dictionary<string, object>;
        }
        catch (Exception)
        {
            stored = null;
        }
        if (stored == null || !stored.ContainsKey("sha256") || !stored.ContainsKey("map"))
            return SaarFormProblem(
                "The DD 2875 signature map for Template\\" + pdfName + " is unreadable. Set up the form again."
            );
        byte[] pdf = ReadSaarTemplatePdf(pdfPath);
        Dictionary<string, object> status = SaarTemplateStatusFromBytes(pdfName, pdf, stored);
        bool usable = Equals(status["configured"], true);
        lock (saarTemplateCacheLock)
        {
            long kept = saarTemplateCache
                .Where(item => !String.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase))
                .Sum(item => item.Value.Bytes == null ? 0L : item.Value.Bytes.LongLength);
            saarTemplateCache[key] = new SaarTemplateCacheEntry
            {
                Length = length,
                WrittenUtc = written,
                MapSha256 = mapHash,
                Status = status,
                Bytes = usable && kept + pdf.LongLength <= SaarTemplateCacheByteLimit ? (byte[])pdf.Clone() : null,
            };
        }
        if (wantBytes && usable)
            bytes = pdf;
        return status;
    }

    private Dictionary<string, object> SaarTemplateStatusFromBytes(
        string pdfName,
        byte[] pdf,
        Dictionary<string, object> stored
    )
    {
        string hash = Sha256Bytes(pdf);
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
            { "size", pdf.LongLength },
            {
                "saved",
                stored.ContainsKey("saved") ? Convert.ToString(stored["saved"], CultureInfo.InvariantCulture) : ""
            },
            { "map", map },
            { "label", StoredSaarTemplateLabel(stored) },
        };
    }
}
