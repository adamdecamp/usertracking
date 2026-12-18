using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Background Commit, BG-6: Windows Offline Files (client-side caching, CSC). When Offline Files serves the system folder
// from this computer's cache (offline, or slow-link mode, where reads and writes go to the cache and sync later), a
// background Commit would take its Full Access lock and write its files in the cache: no exclusion for other operators,
// and nothing published until the cache syncs. Background Commit is refused then (plan 4.7).
//
// How it is detected, with what .NET Framework and Windows already have:
// 1. OfflineFilesQueryStatus (cscapi.dll) says whether the Offline Files service runs on this computer. When it does not
//    (Windows Home answers "not active"; editions without cscapi.dll have no Offline Files), nothing can be cached and
//    nothing more is asked. When the call fails, step 2 runs.
// 2. A handle to the system folder is asked for its remote protocol (GetFileInformationByHandleEx with
//    FileRemoteProtocolInfo). REMOTE_PROTOCOL_FLAG_OFFLINE in the answer means the handle is served from the offline
//    cache. Opening the handle is a system-folder operation, so it is made at commit-start and before each run of the
//    job; workspace-status reads only the last answer (local first), and an answer older than 10 minutes is not used.
// Reliability: on the development computer, step 1 answers "not active", and step 2 answers for a loopback SMB share
// online (SMB, offline flag clear) and refuses a local folder (it is not remote). Neither was checked against a folder
// actually served from the Offline Files cache or in slow-link mode; that needs the target image. So it is
// conservative: while Offline Files runs, a network folder counts as cached unless its handle opens and answers
// without the offline flag. The answer can change at any moment (a link can turn slow mid-Commit); the check before
// each run catches that only between runs.
internal sealed partial class PortableStorage
{
    internal static readonly TimeSpan OfflineFilesAnswerLifetime = TimeSpan.FromMinutes(10);

    internal enum OfflineFilesAnswer
    {
        NotCached,
        Cached,
        Unknown,
    }

    internal interface IOfflineFilesDetector
    {
        // Whether the Offline Files service runs on this computer; true when that cannot be told.
        bool ServiceActive();

        // How a handle to the folder is served. Opens the folder.
        OfflineFilesAnswer Probe(string folder);
    }

    // Tests replace these.
    internal IOfflineFilesDetector OfflineFiles = new WindowsOfflineFiles();
    internal Func<DateTime> OfflineFilesClock = () => DateTime.UtcNow;

    // By system: the folder probed, when, and the answer.
    private readonly Dictionary<string, Tuple<string, DateTime, OfflineFilesAnswer>> offlineFilesAnswers =
        new Dictionary<string, Tuple<string, DateTime, OfflineFilesAnswer>>(StringComparer.Ordinal);

    // Null when Offline Files does not stand in the way of a background Commit in the system folder; otherwise the
    // reason, one sentence. probe true opens the folder to ask (commit-start and each run); false uses only local answers:
    // the service state and the last answer for this folder, and with no recent answer it does not refuse (commit-start
    // then asks).
    internal string OfflineFilesRefusal(string systemId, bool probe)
    {
        string root = Root(systemId);
        bool active;
        try
        {
            active = OfflineFiles.ServiceActive();
        }
        catch
        {
            active = true;
        }
        if (!active)
            return null;
        OfflineFilesAnswer answer;
        DateTime now = OfflineFilesClock();
        if (probe)
        {
            try
            {
                answer = OfflineFiles.Probe(root);
            }
            catch
            {
                answer = OfflineFilesAnswer.Unknown;
            }
            lock (offlineFilesAnswers)
                offlineFilesAnswers[systemId] = Tuple.Create(root, now, answer);
        }
        else
        {
            Tuple<string, DateTime, OfflineFilesAnswer> last;
            lock (offlineFilesAnswers)
                if (!offlineFilesAnswers.TryGetValue(systemId, out last))
                    return null;
            if (
                !String.Equals(last.Item1, root, StringComparison.OrdinalIgnoreCase)
                || now - last.Item2 > OfflineFilesAnswerLifetime
                || now < last.Item2
            )
                return null;
            answer = last.Item3;
        }
        return answer == OfflineFilesAnswer.NotCached ? null
            : answer == OfflineFilesAnswer.Cached
                ? "Windows Offline Files is serving the system folder from this computer's offline cache (offline or slow-link mode)."
            : "Windows Offline Files runs on this computer, and R.A.P.T.O.R. could not confirm that the system folder is reached on the network rather than through the offline cache.";
    }

    // For workspace-status: local answers only (see OfflineFilesRefusal).
    internal bool OfflineFilesAllowBackgroundCommit(string systemId)
    {
        try
        {
            return OfflineFilesRefusal(systemId, false) == null;
        }
        catch
        {
            return false;
        }
    }

    internal sealed class WindowsOfflineFiles : IOfflineFilesDetector
    {
        private const uint FileReadAttributes = 0x80;
        private const uint ShareAll = 0x7;
        private const uint OpenExisting = 3;
        private const uint BackupSemantics = 0x02000000;
        private const int FileRemoteProtocolInfo = 13;
        private const int RemoteProtocolInfoSize = 116;
        private const int RemoteProtocolFlagsOffset = 16;
        private const uint RemoteProtocolFlagOffline = 0x2;

        [DllImport("cscapi.dll")]
        private static extern int OfflineFilesQueryStatus(out bool active, out bool enabled);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string name,
            uint access,
            uint share,
            IntPtr security,
            uint disposition,
            uint flags,
            IntPtr template
        );

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(
            SafeFileHandle file,
            int informationClass,
            byte[] information,
            uint size
        );

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveType(string root);

        public bool ServiceActive()
        {
            try
            {
                bool active,
                    enabled;
                return OfflineFilesQueryStatus(out active, out enabled) != 0 || active;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        public OfflineFilesAnswer Probe(string folder)
        {
            // A folder on a local disk (fixed, removable, optical or RAM) is never cached; anything else may be.
            bool network = folder.StartsWith(@"\\", StringComparison.Ordinal);
            if (!network)
            {
                uint type = GetDriveType(Path.GetPathRoot(Path.GetFullPath(folder)));
                network = type != 2 && type != 3 && type != 5 && type != 6;
            }
            OfflineFilesAnswer unanswered = network ? OfflineFilesAnswer.Unknown : OfflineFilesAnswer.NotCached;
            using (
                SafeFileHandle handle = CreateFile(
                    folder,
                    FileReadAttributes,
                    ShareAll,
                    IntPtr.Zero,
                    OpenExisting,
                    BackupSemantics,
                    IntPtr.Zero
                )
            )
            {
                if (handle.IsInvalid)
                    return unanswered;
                var information = new byte[RemoteProtocolInfoSize];
                // A local folder answers ERROR_INVALID_PARAMETER: it has no remote protocol.
                if (!GetFileInformationByHandleEx(handle, FileRemoteProtocolInfo, information, RemoteProtocolInfoSize))
                    return unanswered;
                return (BitConverter.ToUInt32(information, RemoteProtocolFlagsOffset) & RemoteProtocolFlagOffline) != 0
                    ? OfflineFilesAnswer.Cached
                    : OfflineFilesAnswer.NotCached;
            }
        }
    }
}
