export const syncIndexVersion = 1;
export const syncIndexFilename = 'tracker-sync-index.json';
export const syncIndexChecksumFilename = `${syncIndexFilename}.sha256`;
/** The longest error text a saved index entry keeps; a longer one would make readSyncIndex reject the whole index. */
export const syncIndexErrorLength = 300;

export type SyncIndexEntry = {
  path: string;
  name: string;
  size: number;
  lastModifiedUnixMs: number;
  accepted: boolean;
  error: string;
  encryptedPdf?: boolean | undefined;
};

export type SyncIndexEnvelope = {
  version: typeof syncIndexVersion;
  ruleSetVersion: string;
  generatedAtUtc: string;
  files: SyncIndexEntry[];
};

export function unpackPortableScan<T>(payload: unknown): {
  items: T[];
  runId?: string | undefined;
  resumedFiles?: number | undefined;
} {
  if (Array.isArray(payload)) return {items: payload as T[]};
  if (payload && typeof payload === 'object') {
    const envelope = payload as {items?: unknown; runId?: unknown; resumedFiles?: unknown};
    if (Array.isArray(envelope.items))
      return {
        items: envelope.items as T[],
        runId: typeof envelope.runId === 'string' && envelope.runId ? envelope.runId : undefined,
        resumedFiles:
          typeof envelope.resumedFiles === 'number' &&
          Number.isSafeInteger(envelope.resumedFiles) &&
          envelope.resumedFiles >= 0
            ? envelope.resumedFiles
            : undefined
      };
  }
  throw new Error('The portable scan response has an invalid structure.');
}

export function syncIndexKey(path: string) {
  return path.replaceAll('\\', '/').toLowerCase();
}

export function syncIndexEntryMatches(
  previous: SyncIndexEntry,
  current: Pick<SyncIndexEntry, 'path' | 'name' | 'size' | 'lastModifiedUnixMs'>
) {
  return (
    syncIndexKey(previous.path) === syncIndexKey(current.path) &&
    previous.name.toLowerCase() === current.name.toLowerCase() &&
    previous.size === current.size &&
    previous.lastModifiedUnixMs === current.lastModifiedUnixMs
  );
}

export function readSyncIndex(value: unknown, expectedRuleSetVersion: string) {
  if (!value || typeof value !== 'object') return;
  const envelope = value as Partial<SyncIndexEnvelope>;
  if (
    envelope.version !== syncIndexVersion ||
    envelope.ruleSetVersion !== expectedRuleSetVersion ||
    typeof envelope.generatedAtUtc !== 'string' ||
    !Number.isFinite(Date.parse(envelope.generatedAtUtc)) ||
    !Array.isArray(envelope.files) ||
    envelope.files.length > 100000
  )
    return;
  const files: SyncIndexEntry[] = [];
  for (const item of envelope.files) {
    if (!item || typeof item !== 'object') return;
    const entry = item as Partial<SyncIndexEntry>;
    if (
      typeof entry.path !== 'string' ||
      !entry.path ||
      entry.path.length > 32767 ||
      entry.path.includes('\0') ||
      typeof entry.name !== 'string' ||
      !entry.name ||
      entry.name.length > 500 ||
      typeof entry.size !== 'number' ||
      !Number.isSafeInteger(entry.size) ||
      entry.size < 0 ||
      typeof entry.lastModifiedUnixMs !== 'number' ||
      !Number.isSafeInteger(entry.lastModifiedUnixMs) ||
      entry.lastModifiedUnixMs < 0 ||
      typeof entry.accepted !== 'boolean' ||
      typeof entry.error !== 'string' ||
      entry.error.length > syncIndexErrorLength ||
      (entry.encryptedPdf !== undefined && typeof entry.encryptedPdf !== 'boolean')
    )
      return;
    files.push(entry as SyncIndexEntry);
  }
  return {...envelope, files} as SyncIndexEnvelope;
}

/**
 * The index Sync saves for its next run. Rejection messages are kept up to 500 characters while Sync runs, so the saved
 * copy clips each to `syncIndexErrorLength`; the entries Sync is still using keep the whole message.
 */
export function createSyncIndex(
  ruleSetVersion: string,
  files: SyncIndexEntry[],
  generatedAtUtc = new Date().toISOString()
): SyncIndexEnvelope {
  return {
    version: syncIndexVersion,
    ruleSetVersion,
    generatedAtUtc,
    files: files.map(file =>
      file.error.length > syncIndexErrorLength ? {...file, error: file.error.slice(0, syncIndexErrorLength)} : file
    )
  };
}

export function throwIfSyncCancelled(signal?: AbortSignal) {
  if (signal?.aborted) throw new DOMException('Sync stopped by the operator.', 'AbortError');
}

export function isSyncCancellation(error: unknown) {
  return error instanceof DOMException && error.name === 'AbortError';
}

/** Another program (a PDF viewer, Explorer's preview pane) holds the file open; Windows sharing violation. */
export function isFileInUseError(detail: string) {
  return /being used by another process|sharing violation|0x80070020/i.test(detail);
}

export const fileInUseReason =
  'File in use: close it in the PDF viewer or Explorer preview pane, then run Sync again. Its name was not changed.';
