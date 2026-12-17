using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

// The per-system storage queue: one slot per information system. The launcher's request router takes it for every
// serialized action, workspace-publish included, and so does the background Commit worker
// (PortableCommitJobWorker.cs), so a background publish never runs beside an HTTP mutation of the same system. The
// queue lives here, beside the storage it guards, so the worker and the router share the same slot.
internal sealed partial class PortableStorage
{
    private readonly Dictionary<string, SemaphoreSlim> storageOperations = new Dictionary<string, SemaphoreSlim>(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, string> activeStorageOperationNames = new Dictionary<string, string>(
        StringComparer.Ordinal
    );
    private readonly object storageOperationsGate = new object();

    internal SemaphoreSlim StorageQueue(string systemId)
    {
        lock (storageOperationsGate)
        {
            SemaphoreSlim queue;
            if (!storageOperations.TryGetValue(systemId, out queue))
            {
                queue = new SemaphoreSlim(1, 1);
                storageOperations[systemId] = queue;
            }
            return queue;
        }
    }

    // Every queue created so far, ordered by system id.
    internal KeyValuePair<string, SemaphoreSlim>[] StorageQueues()
    {
        lock (storageOperationsGate)
            return storageOperations.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
    }

    internal void SetActiveStorageOperation(string systemId, string operation)
    {
        lock (storageOperationsGate)
            activeStorageOperationNames[systemId] = operation;
    }

    internal void ClearActiveStorageOperation(string systemId)
    {
        lock (storageOperationsGate)
            activeStorageOperationNames.Remove(systemId);
    }

    internal string ActiveStorageOperation(string systemId)
    {
        lock (storageOperationsGate)
        {
            string value;
            return activeStorageOperationNames.TryGetValue(systemId, out value) ? value : "";
        }
    }

    internal string ActiveStorageOperationSummary()
    {
        lock (storageOperationsGate)
            return activeStorageOperationNames.Values.FirstOrDefault() ?? "";
    }
}
