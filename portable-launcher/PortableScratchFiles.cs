using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

/// <summary>
/// Scratch state that only this Windows user needs stays on this computer and is never published:
/// the Document Renamer's resumable queue lives in the protected local workspace (DPAPI), and a
/// Full Rescan keeps its Sync Index and retention-sweep marker in the local performance cache keyed
/// by the system folder. A Full Rescan still reads the system folder; it no longer writes these
/// files there. Daily, targeted and Legacy Sync already run on the local copy and keep theirs in
/// the local copy's System folder.
/// </summary>
internal sealed partial class PortableStorage
{
    private const string RenamerQueueLocalFilename = "document-renamer-queue.json.dpapi";

    private static string RenamerQueuePath(string workspaceRoot)
    {
        string system = Path.Combine(workspaceRoot, SystemDirectoryName);
        Directory.CreateDirectory(system);
        return Path.Combine(system, RenamerQueueLocalFilename);
    }

    public string ReadRenamerQueue(string systemId)
    {
        lock (RootLock(systemId))
        {
            string path = RenamerQueuePath(LocalWorkspaceRoot(systemId));
            if (!File.Exists(path))
                return "null";
            string text = ReadProtectedLocalJson(path, "renamer-queue", RenamerQueueLimit);
            if (!(json.DeserializeObject(text) is Dictionary<string, object>))
                throw new InvalidDataException("The saved Document Renamer queue is invalid.");
            return text;
        }
    }

    public string SaveRenamerQueue(string systemId, byte[] bytes)
    {
        if (bytes == null || bytes.LongLength == 0 || bytes.LongLength > RenamerQueueLimit)
            throw new InvalidDataException("The Document Renamer queue is empty or exceeds the 20 MB limit.");
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("The Document Renamer queue is not valid UTF-8 JSON.");
        }
        var value = json.DeserializeObject(text) as Dictionary<string, object>;
        object rawVersion,
            rawItems;
        if (
            value == null
            || !value.TryGetValue("version", out rawVersion)
            || Convert.ToInt32(rawVersion, CultureInfo.InvariantCulture) != 1
            || !value.TryGetValue("items", out rawItems)
            || !(rawItems is object[])
            || ((object[])rawItems).Length > 10000
        )
            throw new InvalidDataException("The Document Renamer queue has an invalid structure.");
        lock (RootLock(systemId))
            WriteProtectedLocalJson(RenamerQueuePath(LocalWorkspaceRoot(systemId)), "renamer-queue", text);
        return "{\"saved\":true}";
    }

    public string ClearRenamerQueue(string systemId)
    {
        lock (RootLock(systemId))
            TryDelete(RenamerQueuePath(LocalWorkspaceRoot(systemId)));
        return "{\"cleared\":true}";
    }

    // Where a Sync run keeps its index shards. A Full Rescan (sharedRoot) uses the local performance cache, so
    // it writes and deletes nothing in the system folder's System\Sync Index.
    private string SyncIndexDirectory(string root, bool sharedRoot)
    {
        return sharedRoot
            ? LocalPerformanceCacheDirectory(root, "Full Rescan Sync Index")
            : Path.Combine(root, SystemDirectoryName, SyncIndexDirectoryName);
    }

    // Where the once-a-day retention sweep marker lives. A Full Rescan (sharedRoot) keeps it local as well.
    private string RetentionMarkerDirectory(string root, bool sharedRoot)
    {
        return sharedRoot
            ? LocalPerformanceCacheDirectory(root, "Full Rescan Markers")
            : Path.Combine(root, SystemDirectoryName);
    }
}
