using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// Reads and writes the background Commit job file (PortableCommitJob.cs holds the record and its checks).
//
// Reading a job never deletes or rewrites the file. "No job" is reported only on proof that the file is absent: a
// file or folder that cannot be listed, opened, unprotected or checked is reported as unreadable, never as no job.
//
// The file is replaced only by File.Replace or File.Move in its own folder, never by copying over it, so the file on
// disk is always the complete old job or the complete new one. A replace that keeps failing fails the save and keeps
// the old job.
internal sealed partial class PortableStorage
{
    private const int CommitJobReplaceAttempts = 6;

    // Marks the error of a save that failed after the new file was in place.
    private const string CommitJobPlacedKey = "raptor-commit-job-placed";
    private readonly object commitJobGate = new object();
#if RAPTOR_E2E
    // Called with the job file's path when a save has put it in place, before it is read back.
    internal static Action<string> CommitJobFilePlacedForTests;
#endif

    internal sealed class CommitJobScanResult
    {
        // Local copies that hold a job file.
        public string[] Roots = new string[0];

        // Folders that could not be listed, so they may hold a job the scan cannot see.
        public string[] UnreadableRoots = new string[0];
    }

    private static byte[] CommitJobEntropy()
    {
        return Encoding.UTF8.GetBytes("RAPTOR background commit job v1");
    }

    internal string CommitJobPath(string systemId)
    {
        ValidateSystemId(systemId);
        return Path.Combine(LocalWorkspaceRoot(systemId), CommitJobFilename);
    }

    // Bounds the job first (see BoundCommitJob), so the caller's object then matches what was stored.
    internal void SaveCommitJob(CommitJob job)
    {
        if (job == null)
            throw new InvalidDataException("The background Commit job is missing.");
        BoundCommitJob(job);
        ValidateCommitJob(job, job.SystemId);
        byte[] headerBytes = CommitJobHeaderBytes(job);
        var clear = new byte[headerBytes.LongLength + 1 + job.Envelope.LongLength];
        Buffer.BlockCopy(headerBytes, 0, clear, 0, headerBytes.Length);
        clear[headerBytes.Length] = (byte)'\n';
        Buffer.BlockCopy(job.Envelope, 0, clear, headerBytes.Length + 1, job.Envelope.Length);
        byte[] encrypted = ProtectedData.Protect(clear, CommitJobEntropy(), DataProtectionScope.CurrentUser);
        string path = CommitJobPath(job.SystemId);
        lock (commitJobGate)
            ReplaceCommitJobFile(path, encrypted);
    }

    internal CommitJobLoadResult LoadCommitJob(string systemId)
    {
        return LoadCommitJobAt(Path.GetDirectoryName(CommitJobPath(systemId)), systemId);
    }

    // For the startup scan, expectedSystemId may be null: the job then names its own system.
    internal CommitJobLoadResult LoadCommitJobAt(string workspaceRoot, string expectedSystemId)
    {
        string path = Path.Combine(workspaceRoot, CommitJobFilename);
        byte[] protectedBytes;
        lock (commitJobGate)
        {
            if (CommitJobFileIsAbsent(path))
                return new CommitJobLoadResult { Status = CommitJobLoadStatus.None };
            try
            {
                protectedBytes = ReadCommitJobFile(path);
            }
            catch (Exception error)
            {
                if (
                    (error is FileNotFoundException || error is DirectoryNotFoundException)
                    && CommitJobFileIsAbsent(path)
                )
                    return new CommitJobLoadResult { Status = CommitJobLoadStatus.None };
                return UnreadableCommitJob("The job file could not be read. " + CleanLine(error.Message, 300));
            }
        }
        byte[] clear;
        try
        {
            clear = ProtectedData.Unprotect(protectedBytes, CommitJobEntropy(), DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            return UnreadableCommitJob(
                "The job file could not be unprotected for this Windows user. Sign in with the profile that started the Commit."
            );
        }
        try
        {
            CommitJob job = ParseCommitJob(clear);
            ValidateCommitJob(job, expectedSystemId);
            return new CommitJobLoadResult { Status = CommitJobLoadStatus.Loaded, Job = job };
        }
        catch (Exception error)
        {
            return UnreadableCommitJob("The job file is malformed. " + CleanLine(error.Message, 300));
        }
    }

    private static CommitJobLoadResult UnreadableCommitJob(string reason)
    {
        return new CommitJobLoadResult { Status = CommitJobLoadStatus.Unreadable, Reason = reason };
    }

    // A missing file is fine; a file that cannot be deleted throws, so the caller never believes it is gone.
    internal void DeleteCommitJob(string systemId)
    {
        string path = CommitJobPath(systemId);
        lock (commitJobGate)
        {
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException) { }
        }
    }

    // For the startup scan. Lists only this user's local folders, and reports any folder it could not list.
    internal CommitJobScanResult ScanCommitJobWorkspaces()
    {
        string parent = LocalWorkspaceParentDirectory();
        var roots = new List<string>();
        var unreadable = new List<string>();
        // A local copy with a job to finish is not moved (PortableLocalCopyPlace.cs), so a job can be at the old place.
        foreach (string folder in new[] { OlderLocalCopyDirectoryName, LocalCopyDirectoryName })
        {
            string directory = Path.Combine(parent, folder);
            string[] workspaces;
            try
            {
                workspaces = Directory.GetDirectories(directory);
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception)
            {
                unreadable.Add(directory);
                continue;
            }
            foreach (string workspace in workspaces)
            {
                try
                {
                    if (
                        Directory
                            .EnumerateFiles(workspace, CommitJobFilename, SearchOption.TopDirectoryOnly)
                            .Any(file =>
                                String.Equals(
                                    Path.GetFileName(file),
                                    CommitJobFilename,
                                    StringComparison.OrdinalIgnoreCase
                                )
                            )
                    )
                        roots.Add(workspace);
                }
                catch (DirectoryNotFoundException) { }
                catch (Exception)
                {
                    unreadable.Add(workspace);
                }
            }
        }
        return new CommitJobScanResult
        {
            Roots = roots.OrderBy(root => root, StringComparer.OrdinalIgnoreCase).ToArray(),
            UnreadableRoots = unreadable.OrderBy(root => root, StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }

    // For the startup resume: the system this computer has mapped, read from the saved mapping list without touching
    // the system folder, or null when none is saved.
    internal KeyValuePair<string, string>? SavedCommitJobMapping()
    {
        lock (mapGate)
        {
            if (cachedRoots.Count == 0)
                return null;
            string systemId =
                !String.IsNullOrEmpty(lastSystemId) && cachedRoots.ContainsKey(lastSystemId)
                    ? lastSystemId
                    : cachedRoots.Keys.First();
            return new KeyValuePair<string, string>(systemId, cachedRoots[systemId]);
        }
    }

    // True only on proof: the folder lists without the file, or the folder itself does not exist. A folder or file
    // that cannot be read right now is not proof that the job is gone.
    private static bool CommitJobFileIsAbsent(string path)
    {
        try
        {
            string name = Path.GetFileName(path);
            return !Directory
                .EnumerateFiles(Path.GetDirectoryName(path), name, SearchOption.TopDirectoryOnly)
                .Any(file => String.Equals(Path.GetFileName(file), name, StringComparison.OrdinalIgnoreCase));
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] ReadCommitJobFile(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length > CommitJobFileLimit)
                        throw new InvalidDataException("The job file exceeds its size limit.");
                    var bytes = new byte[stream.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0)
                            throw new IOException("The job file ended early.");
                        offset += read;
                    }
                    return bytes;
                }
            }
            catch (FileNotFoundException)
            {
                throw;
            }
            catch (DirectoryNotFoundException)
            {
                throw;
            }
            catch (IOException)
            {
                // A scanner or backup agent can hold the file for a moment.
                if (attempt + 1 >= 3)
                    throw;
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    // Writes the new job beside the old one, flushed to disk, then swaps it in with File.Replace (or File.Move when
    // there is no job yet). A file held open by another process is retried with backoff; if it stays held, the save
    // fails and the old job stays. There is no copy-over fallback: that could leave a truncated job file.
    private static void ReplaceCommitJobFile(string path, byte[] bytes)
    {
        string directory = Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, ".isut-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (
                var stream = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    81920,
                    FileOptions.WriteThrough
                )
            )
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (CommitJobFileIsAbsent(path))
                        File.Move(temporary, path);
                    else
                        File.Replace(temporary, path, null, true);
                    break;
                }
                catch (Exception error)
                {
                    if (
                        !(error is IOException || error is UnauthorizedAccessException)
                        || attempt + 1 >= CommitJobReplaceAttempts
                    )
                        throw new IOException(
                            "The background Commit job could not be saved; the previous job file was kept. "
                                + CleanLine(error.Message, 300),
                            error
                        );
                    Thread.Sleep(100 * (1 << attempt));
                }
            }
        }
        finally
        {
            TryDelete(temporary);
        }
        try
        {
#if RAPTOR_E2E
            if (CommitJobFilePlacedForTests != null)
                CommitJobFilePlacedForTests(path);
#endif
            if (
                !String.Equals(
                    Sha256Bytes(ReadCommitJobFile(path)),
                    Sha256Bytes(bytes),
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new IOException("The background Commit job was saved but failed its SHA-256 verification.");
        }
        catch (Exception error)
        {
            error.Data[CommitJobPlacedKey] = true;
            throw;
        }
    }
}
