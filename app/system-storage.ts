// The information system's database, backups, Sync index and job checkpoints, Document Renamer queue,
// and startup storage verification, for both launcher and browser folders. Moved unchanged from app/page.tsx.
import {verifyBrowserAudit} from './browser-audit';
import {notify} from './components/NotificationCenter';
import type {RestoreCandidate} from './components/RecoveryPanel';
import {
  backupSnapshotLimit,
  buildCompressedBackupSnapshot,
  checksumFilename,
  checksumFromText,
  sha256Bytes,
  sha256Hex,
  verifyStoredBackupSnapshot,
  type BackupDatabase
} from './backup-utils';
import {oneLineText as oneLine} from './error-utils';
import {lastLogonFromAudit} from './last-logon-utils';
import {artifactKinds, artifactStorageFolder} from './filename-utils';
import {newSaarsDirectory} from './domain/new-saars-folder.ts';
import {withOperationTimeout} from './operation-timeout';
import {PortableStorageBusyError} from './portable-request-utils';
import {
  createSyncIndex,
  readSyncIndex,
  syncIndexChecksumFilename,
  syncIndexFilename,
  syncIndexKey,
  throwIfSyncCancelled,
  type SyncIndexEntry
} from './sync-utils';
import {applicationVersion, complianceRuleSetVersion, evidenceValidationCacheVersion} from './version';
import {decodeTrackerManifest, stripDemoData} from './application/manifest-service';
import {currentManifestVersion} from './data-migrations';
import type {
  DirectoryWithEntries,
  EvidenceHandle,
  PortableFileRef,
  RenamerItem,
  RenamerQueuePayload,
  StorageRoot
} from './tracker-workflow-types';
import {decodeRenamerQueuePayload} from './application/renamer-queue-service';
import {decodeSyncJobCheckpoint, type SyncJobCheckpoint} from './application/sync-job-state';
import {decodeJsonResponse} from './infrastructure/runtime-decoders';
import {decodeSyncJobEnvelope} from './infrastructure/launcher-response-decoders';
import {launcherPost} from './infrastructure/launcher-session-client';
import {flushQueuedErrorReports} from './application/error-report-delivery';
import {
  decodeLastLogonRecord,
  decodeStorageVerificationResponse,
  type LastLogonRecord,
  type StorageVerificationResponse as StorageVerificationResult
} from './infrastructure/portable-contracts';
import {
  appendAudits,
  browserOperationalDirectory,
  browserSupportDirectory,
  isPortableRoot,
  lastAuditError,
  manifestChecksumFilename,
  manifestFilename,
  pendingAudits,
  pendingErrorReports,
  portableRequest,
  readLease,
  renamerQueueFilename,
  reportOperationalError,
  requireActiveLease,
  rootFor,
  trackerWindow,
  writeErrorReport,
  writeLease
} from './storage-session';

export const renamerCandidateLimit = 10000,
  renamerBatchSize = 12,
  renamerReadConcurrency = 3;
export const saarReadTimeoutMs = 30000,
  saarReadConcurrency = 4;
export const safeFilePart = (value: string, maxLength = 80) =>
  oneLine(value)
    .replace(/[<>:"/\\|?*]/g, '_')
    .replace(/[. ]+$/g, '')
    .slice(0, maxLength) || 'Unknown';
export const scanPathKey = (path: string) => path.replaceAll('\\', '/').toUpperCase();
export const isPortableFile = (file: EvidenceHandle): file is PortableFileRef => file.kind === 'portable';
export const shutdownLeaseReleaseTimeoutMs = 15_000;
export async function persistSyncJob(root: StorageRoot, job: SyncJobCheckpoint) {
  if (!isPortableRoot(root)) return;
  await portableRequest(root, 'sync-job', {
    method: 'POST',
    headers: {'Content-Type': 'application/json'},
    body: JSON.stringify(job)
  });
}
export async function readSyncJob(root: StorageRoot) {
  if (!isPortableRoot(root)) return null;
  const response = await portableRequest(root, 'sync-job');
  return decodeSyncJobCheckpoint(
    (await decodeJsonResponse(response, 'Sync checkpoint', decodeSyncJobEnvelope)).checkpoint ?? null
  );
}
export async function portableFile(ref: PortableFileRef, signal?: AbortSignal) {
  const response = await portableRequest(
      {kind: 'portable', systemId: ref.systemId, name: ''},
      `file?path=${encodeURIComponent(ref.path)}`,
      {signal}
    ),
    bytes = await response.arrayBuffer();
  return new File([bytes], ref.name);
}
export let backupWriteChain = Promise.resolve();
export function trackedBackupWrite<T>(
  operation: (signal: AbortSignal) => Promise<T>,
  externalSignal?: AbortSignal,
  timeoutMs = 120000
) {
  const limit = timeoutMs > 120000 ? `${Math.ceil(timeoutMs / 60000)} minutes` : 'two minutes',
    queued = backupWriteChain.then(() =>
      withOperationTimeout(
        async signal => {
          if (trackerWindow().__portableHost) await launcherPost('/api/backup-dirty', true);
          try {
            const result = await operation(signal);
            if (trackerWindow().__portableHost) await launcherPost('/api/backup-complete', true);
            return result;
          } catch (error) {
            if (trackerWindow().__portableHost) await launcherPost('/api/backup-failed', true);
            throw error;
          }
        },
        {
          timeoutMs,
          maxTimeoutMs: timeoutMs,
          message: `The records and backup operation did not finish within ${limit}. The write queue was released; verify storage before making another change.`,
          signal: externalSignal
        }
      )
    );
  backupWriteChain = queued.then(
    () => undefined,
    () => undefined
  );
  return queued;
}
export async function releaseLease(root: StorageRoot, sessionId: string, signal?: AbortSignal) {
  if (isPortableRoot(root)) {
    await portableRequest(root, `lease-release?session=${encodeURIComponent(sessionId)}`, {method: 'POST', signal});
    return;
  }
  const current = await readLease(root);
  if (current?.sessionId === sessionId)
    await writeLease(root, {...current, updated: new Date().toISOString(), released: true});
}
export function warnAuditFailure(ok: boolean) {
  if (!ok)
    notify(
      `The action completed, but the tamper-evident audit log could not be verified or extended. Stop making changes and check the system folder.${lastAuditError ? `\n\nDetails: ${lastAuditError}` : ''}`,
      'error',
      'Audit Log Needs Attention'
    );
}
/** Writes audit actions recorded before this system's folder was mapped, with the time each was taken. */
export async function flushPendingAudits(systemId: string) {
  if (!rootFor(systemId)) return;
  const mine = pendingAudits.filter(item => item.systemId === systemId);
  if (!mine.length) return;
  for (const item of mine) pendingAudits.splice(pendingAudits.indexOf(item), 1);
  if (
    !(await appendAudits(
      mine.map(item => `${item.action} (taken ${item.atUtc}, before the system folder was mapped)`),
      systemId
    ))
  )
    pendingAudits.unshift(...mine);
}
/** Called whenever a system folder is mapped or restored: writes queued audit actions and error reports to it. */
export async function flushPendingErrorReports(systemId: string) {
  void flushPendingAudits(systemId);
  if (!rootFor(systemId) || !pendingErrorReports.length) return;
  // Each report keeps its Report ID; only a definite failure is queued again, so a write that may have landed is not.
  const requeue = await flushQueuedErrorReports(pendingErrorReports.splice(0), report =>
    writeErrorReport(`Deferred: ${report.context}`, report.detail, systemId, report.reportId)
  );
  pendingErrorReports.unshift(...requeue);
}
export async function writeTextFile(directory: FileSystemDirectoryHandle, name: string, text: string) {
  const file = await directory.getFileHandle(name, {create: true}),
    writer = await file.createWritable();
  await writer.write(text);
  await writer.close();
}
export async function writeBinaryFile(directory: FileSystemDirectoryHandle, name: string, bytes: Uint8Array) {
  const copy = new Uint8Array(bytes.byteLength);
  copy.set(bytes);
  const file = await directory.getFileHandle(name, {create: true}),
    writer = await file.createWritable();
  await writer.write(copy.buffer);
  await writer.close();
}
export function parseRenamerQueue(value: unknown, systemId: string) {
  return decodeRenamerQueuePayload(value, systemId, complianceRuleSetVersion, renamerCandidateLimit);
}
export async function readRenamerQueue(root: StorageRoot, systemId: string) {
  try {
    let value: unknown;
    if (isPortableRoot(root)) {
      const response = await portableRequest(root, 'renamer-queue');
      value = await response.json();
    } else {
      const directory = await browserOperationalDirectory(root),
        handle = await directory.getFileHandle(renamerQueueFilename),
        file = await handle.getFile();
      if (file.size > 20 * 1024 * 1024) return;
      value = JSON.parse(await file.text());
    }
    return parseRenamerQueue(value, systemId);
  } catch (error) {
    if (error instanceof DOMException && error.name === 'NotFoundError') return;
    void reportOperationalError('Saved Document Renamer queue recovery failed.', error, systemId, {audit: false});
    return;
  }
}
export async function saveRenamerQueue(root: StorageRoot, systemId: string, items: RenamerItem[]) {
  const payload: RenamerQueuePayload = {
    version: 1,
    ruleSetVersion: complianceRuleSetVersion,
    systemId,
    savedAtUtc: new Date().toISOString(),
    items: items.map(item => {
      const {ref, ...saved} = item;
      void ref;
      return saved;
    })
  };
  const text = JSON.stringify(payload);
  if (new TextEncoder().encode(text).byteLength > 20 * 1024 * 1024)
    throw new Error('The resumable Document Renamer queue exceeds the 20 MB safety limit.');
  // The launcher keeps the queue in the protected local copy and checks the Full Access lease it holds in memory,
  // so saving it renews nothing and touches nothing in the system folder.
  if (isPortableRoot(root)) {
    await portableRequest(root, 'renamer-queue', {
      method: 'POST',
      headers: {'Content-Type': 'application/json'},
      body: text
    });
    return;
  }
  await requireActiveLease(root);
  await writeTextFile(await browserOperationalDirectory(root), renamerQueueFilename, text);
}
export async function clearRenamerQueue(root: StorageRoot) {
  if (isPortableRoot(root)) {
    await portableRequest(root, 'renamer-queue', {method: 'DELETE'});
    return;
  }
  await requireActiveLease(root);
  const directory = await browserOperationalDirectory(root);
  await directory.removeEntry(renamerQueueFilename).catch(error => {
    if (!(error instanceof DOMException && error.name === 'NotFoundError')) throw error;
  });
}
export async function commitSyncRuns(root: StorageRoot, runIds: string[]) {
  if (!isPortableRoot(root)) return;
  for (const runId of Array.from(new Set(runIds.filter(Boolean))))
    await portableRequest(root, `sync-commit?run=${encodeURIComponent(runId)}`, {method: 'POST'});
}
export async function readBrowserSyncIndex(root: FileSystemDirectoryHandle, forceFull: boolean) {
  if (forceFull) return new Map<string, SyncIndexEntry>();
  try {
    const directory = await browserOperationalDirectory(root),
      indexHandle = await directory.getFileHandle(syncIndexFilename),
      indexFile = await indexHandle.getFile();
    if (indexFile.size <= 0 || indexFile.size > 50 * 1024 * 1024) return new Map<string, SyncIndexEntry>();
    const text = await indexFile.text(),
      checksumHandle = await directory.getFileHandle(syncIndexChecksumFilename),
      checksumFile = await checksumHandle.getFile();
    if (checksumFile.size <= 0 || checksumFile.size > 1024) return new Map<string, SyncIndexEntry>();
    const expected = checksumFromText(await checksumFile.text(), syncIndexFilename);
    if (!expected || (await sha256Bytes(new TextEncoder().encode(text))) !== expected)
      return new Map<string, SyncIndexEntry>();
    const parsed = readSyncIndex(JSON.parse(text), evidenceValidationCacheVersion);
    return new Map((parsed?.files ?? []).map(entry => [syncIndexKey(entry.path), entry]));
  } catch (error) {
    if (!(error instanceof DOMException && error.name === 'NotFoundError'))
      void reportOperationalError(
        'Shared Sync index recovery failed; evidence will be revalidated.',
        error,
        trackerWindow().__activeSystemId,
        {audit: false}
      );
    return new Map<string, SyncIndexEntry>();
  }
}
export async function writeBrowserSyncIndex(root: FileSystemDirectoryHandle, files: SyncIndexEntry[]) {
  const text = JSON.stringify(createSyncIndex(evidenceValidationCacheVersion, files)),
    bytes = new TextEncoder().encode(text);
  if (bytes.byteLength > 50 * 1024 * 1024) throw new Error('The shared Sync index exceeds the 50 MB safety limit.');
  const directory = await browserOperationalDirectory(root);
  await writeTextFile(directory, syncIndexFilename, text);
  try {
    const hash = await sha256Bytes(bytes);
    await writeTextFile(directory, syncIndexChecksumFilename, `${hash}  ${syncIndexFilename}\n`);
  } catch (error) {
    await directory.removeEntry(syncIndexFilename).catch(() => undefined);
    throw error;
  }
}
export async function snapshotNames(directory: FileSystemDirectoryHandle) {
  const names: string[] = [];
  for await (const [name, entry] of (directory as DirectoryWithEntries).entries())
    if (entry.kind === 'file' && /^user-tracker-\d{4}-\d{2}-\d{2}T.+Z\.json(?:\.gz)?$/.test(name)) names.push(name);
  return names.sort().reverse();
}
export async function writeVersionedBackup(directory: FileSystemDirectoryHandle, database: BackupDatabase) {
  const snapshot = await buildCompressedBackupSnapshot(database),
    names = await snapshotNames(directory),
    latest = names[0];
  if (latest?.endsWith('.json.gz') && latest.includes(snapshot.envelope.created.slice(0, 10))) {
    try {
      const file = await directory.getFileHandle(latest),
        bytes = new Uint8Array(await (await file.getFile()).arrayBuffer()),
        checksum = await directory.getFileHandle(checksumFilename(latest)),
        expected = checksumFromText(await (await checksum.getFile()).text(), latest);
      if (
        expected &&
        (await verifyStoredBackupSnapshot(bytes, latest, expected)).contentHash === snapshot.envelope.contentHash
      )
        return;
    } catch {}
  }
  await writeBinaryFile(directory, snapshot.filename, snapshot.bytes);
  try {
    await writeTextFile(directory, checksumFilename(snapshot.filename), snapshot.checksumText);
  } catch (error) {
    await directory.removeEntry(snapshot.filename).catch(() => undefined);
    throw error;
  }
}
export async function readVerifiedBackup(root: FileSystemDirectoryHandle, filename: string, systemId: string) {
  const directory = await browserSupportDirectory(root, 'backup'),
    handle = await directory.getFileHandle(filename),
    file = await handle.getFile();
  if (file.size > 50 * 1024 * 1024) throw new Error('The backup exceeds the 50 MB safety limit.');
  const bytes = new Uint8Array(await file.arrayBuffer()),
    checksumHandle = await directory.getFileHandle(checksumFilename(filename)),
    checksumFile = await checksumHandle.getFile();
  if (checksumFile.size > 1024) throw new Error('The backup checksum file is invalid.');
  const expected = checksumFromText(await checksumFile.text(), filename);
  if (!expected) throw new Error('The matching SHA-256 checksum file is missing or invalid.');
  const envelope = await verifyStoredBackupSnapshot(bytes, filename, expected),
    normalized = decodeTrackerManifest(envelope.database);
  if (!normalized || normalized.systems.length !== 1 || normalized.systems[0]?.id !== systemId)
    throw new Error('The backup does not contain valid records for the selected information system.');
  return {created: envelope.created, contentHash: envelope.contentHash, data: stripDemoData(normalized)};
}
export async function listRestoreCandidates(root: FileSystemDirectoryHandle, systemId: string) {
  const directory = await browserSupportDirectory(root, 'backup'),
    names = (await snapshotNames(directory)).slice(0, backupSnapshotLimit),
    items: RestoreCandidate[] = [];
  for (const filename of names) {
    try {
      const backup = await readVerifiedBackup(root, filename, systemId),
        system = backup.data.systems[0];
      // stripDemoData can remove the only system (when its id and name both match an old demo system). The old
      // `system.name` then threw this TypeError, which the catch below lists as an invalid backup; that is kept
      // as it was.
      if (system === undefined) throw new TypeError("Cannot read properties of undefined (reading 'name')");
      items.push({
        filename,
        created: backup.created,
        systemName: system.name,
        userCount: backup.data.users.length,
        valid: true
      });
    } catch (error) {
      items.push({
        filename,
        valid: false,
        error: error instanceof Error ? error.message : 'The backup could not be verified.'
      });
    }
  }
  return items;
}
export function withStorageMutationTimeout<T>(
  label: string,
  operation: (signal: AbortSignal) => Promise<T>,
  signal?: AbortSignal
) {
  return withOperationTimeout(operation, {
    timeoutMs: 120000,
    message: `${label} did not finish within two minutes. Processing continued with the file recorded in the error report for reconciliation.`,
    signal
  });
}
export function organizationIncomingDirectory(name: string) {
  const value = name.trim().toLowerCase();
  return value === 'incoming' || value.endsWith(' incoming');
}
export function organizationArtifactDirectory(name: string) {
  const value = name.trim().toLowerCase();
  // "<ORG> New SAARs" holds unprocessed SAARs, never filed SAAR evidence.
  if (newSaarsDirectory(value)) return false;
  return artifactKinds.some(kind => {
    const folder = artifactStorageFolder(kind)?.trim().toLowerCase();
    return !!folder && (value === folder || value.endsWith(` ${folder}`));
  });
}
export async function verifyBrowserManifestChecksum(
  directory: FileSystemDirectoryHandle,
  text: string,
  required = false
) {
  try {
    const handle = await directory.getFileHandle(manifestChecksumFilename),
      file = await handle.getFile();
    if (file.size <= 0 || file.size > 1024) throw new Error('The records file integrity checksum file is invalid.');
    const expected = checksumFromText(await file.text(), manifestFilename);
    if (!expected) throw new Error('The records file integrity checksum file is invalid.');
    const actual = await sha256Hex(text);
    if (actual !== expected)
      throw new Error(
        'The records file failed its SHA-256 integrity check. Full Access is blocked until an operator restores a verified backup.'
      );
    return actual;
  } catch (error) {
    if (error instanceof DOMException && error.name === 'NotFoundError' && !required) return;
    throw error;
  }
}
export async function hydrateBrowserManifest(directory: FileSystemDirectoryHandle, text: string) {
  const raw = JSON.parse(text) as Record<string, unknown>;
  if (raw.storageFormat !== 'organization-sharded-v1') return raw;
  const references = Array.isArray(raw.userShards) ? raw.userShards : [],
    expectedTotal = Number(raw.userCount);
  if (
    ![2, 3, 4, 5].includes(Number(raw.version)) ||
    (Number(raw.version) >= 3 &&
      (typeof raw.minimumApplicationVersion !== 'string' || typeof raw.lastWriterVersion !== 'string')) ||
    (Number(raw.version) >= 4 && !Array.isArray(raw.recognitionAliases)) ||
    !Array.isArray(raw.systems) ||
    typeof raw.stateHash !== 'string' ||
    !/^[a-f0-9]{64}$/i.test(raw.stateHash) ||
    references.length > 1000 ||
    !Number.isSafeInteger(expectedTotal) ||
    expectedTotal < 0 ||
    expectedTotal > 100000
  )
    throw new Error('The records catalog is invalid.');
  const positionedUsers = new Map<number, unknown>();
  for (const value of references) {
    if (!value || typeof value !== 'object') throw new Error('A records section reference is invalid.');
    const reference = value as Record<string, unknown>,
      organization = String(reference.organization ?? ''),
      path = String(reference.file ?? ''),
      expectedHash = String(reference.sha256 ?? ''),
      expectedRecords = Number(reference.records);
    if (
      !organization ||
      organization.length > 200 ||
      !/^Database Shards\/org-[a-f0-9]{24}-[a-f0-9]{24}\.json$/i.test(path) ||
      !/^[a-f0-9]{64}$/i.test(expectedHash) ||
      !Number.isSafeInteger(expectedRecords) ||
      expectedRecords < 0 ||
      expectedRecords > 100000
    )
      throw new Error('A records section reference is invalid.');
    let parent = directory;
    const segments = path.split('/');
    for (const segment of segments.slice(0, -1)) parent = await parent.getDirectoryHandle(segment);
    const handle = await parent.getFileHandle(segments.at(-1)!),
      file = await handle.getFile();
    if (file.size <= 0 || file.size > 50 * 1024 * 1024)
      throw new Error('A records section is empty or exceeds the safety limit.');
    const bytes = new Uint8Array(await file.arrayBuffer());
    if ((await sha256Bytes(bytes)) !== expectedHash.toLowerCase())
      throw new Error('A records section failed its SHA-256 integrity check.');
    const shard = JSON.parse(new TextDecoder('utf-8', {fatal: true}).decode(bytes)) as Record<string, unknown>,
      shardUsers = Array.isArray(shard.users) ? shard.users : [],
      positions = Array.isArray(shard.positions) ? shard.positions : [];
    if (
      shard.version !== 1 ||
      String(shard.organization ?? '').toUpperCase() !== organization.toUpperCase() ||
      shardUsers.length !== expectedRecords ||
      positions.length !== expectedRecords
    )
      throw new Error('A records section has an invalid envelope.');
    for (let index = 0; index < shardUsers.length; index++) {
      const position = Number(positions[index]),
        user = shardUsers[index] as Record<string, unknown>,
        userOrganization = String(user?.organization ?? '').trim() || 'Unassigned';
      if (
        !Number.isSafeInteger(position) ||
        position < 0 ||
        position >= expectedTotal ||
        positionedUsers.has(position) ||
        userOrganization.toUpperCase() !== organization.toUpperCase()
      )
        throw new Error('A records section has an invalid record position or organization.');
      positionedUsers.set(position, user);
    }
  }
  if (positionedUsers.size !== expectedTotal)
    throw new Error('The records catalog user count does not match its records sections.');
  const users = Array.from({length: expectedTotal}, (_, index) => positionedUsers.get(index));
  const recognitionAliases = Number(raw.version) >= 4 ? raw.recognitionAliases : [],
    logical = {
      version: currentManifestVersion,
      minimumApplicationVersion: Number(raw.version) >= 3 ? String(raw.minimumApplicationVersion) : applicationVersion,
      lastWriterVersion: Number(raw.version) >= 3 ? String(raw.lastWriterVersion) : applicationVersion,
      updated: String(raw.updated ?? ''),
      systems: raw.systems,
      users,
      recognitionAliases
    };
  const hashedLogical =
    Number(raw.version) >= 4
      ? {systems: logical.systems, users: logical.users, recognitionAliases}
      : {systems: logical.systems, users: logical.users};
  if ((await sha256Hex(JSON.stringify(hashedLogical))) !== String(raw.stateHash).toLowerCase())
    throw new Error('The records catalog content hash does not match its records.');
  return logical;
}
export async function readManifest(root: StorageRoot, signal?: AbortSignal, localOnly = false) {
  throwIfSyncCancelled(signal);
  if (isPortableRoot(root)) {
    const response = await portableRequest(root, localOnly ? 'local-manifest' : 'manifest', {signal}),
      value = await response.json();
    throwIfSyncCancelled(signal);
    if (value === null) return null;
    const normalized = decodeTrackerManifest(value);
    if (!normalized) throw new Error('The records file is invalid.');
    return stripDemoData(normalized);
  }
  try {
    const directory = await browserOperationalDirectory(root),
      handle = await directory.getFileHandle(manifestFilename),
      file = await handle.getFile();
    throwIfSyncCancelled(signal);
    if (file.size > 50 * 1024 * 1024) throw new Error('The records file exceeds the 50 MB safety limit.');
    const text = await file.text();
    await verifyBrowserManifestChecksum(directory, text);
    const normalized = decodeTrackerManifest(await hydrateBrowserManifest(directory, text));
    throwIfSyncCancelled(signal);
    if (!normalized) throw new Error('The records file is invalid.');
    return stripDemoData(normalized);
  } catch (error) {
    if (error instanceof DOMException && error.name === 'NotFoundError') return null;
    throw error;
  }
}
export async function readManifestReadOnly(root: StorageRoot) {
  if (isPortableRoot(root)) return readManifest(root);
  try {
    const directory = await root.getDirectoryHandle('System'),
      handle = await directory.getFileHandle(manifestFilename),
      file = await handle.getFile();
    if (file.size > 50 * 1024 * 1024) throw new Error('The records file exceeds the 50 MB safety limit.');
    const text = await file.text();
    await verifyBrowserManifestChecksum(directory, text);
    const normalized = decodeTrackerManifest(await hydrateBrowserManifest(directory, text));
    if (!normalized) throw new Error('The records file is invalid.');
    return stripDemoData(normalized);
  } catch (error) {
    if (error instanceof DOMException && error.name === 'NotFoundError') return null;
    throw error;
  }
}
export async function readManifestAfterStorageSettles(root: StorageRoot) {
  for (let attempt = 0; attempt < 3; attempt++)
    try {
      return await readManifest(root);
    } catch (error) {
      if (!(error instanceof PortableStorageBusyError) || attempt === 2) throw error;
      await new Promise(resolve => window.setTimeout(resolve, 1000 * (attempt + 1)));
    }
  return null;
}
export async function verifyBrowserStorageHealth(
  root: FileSystemDirectoryHandle,
  systemId: string,
  allowChecksumBootstrap = true
): Promise<StorageVerificationResult> {
  const operational = await browserOperationalDirectory(root),
    manifestHandle = await operational.getFileHandle(manifestFilename),
    manifestFile = await manifestHandle.getFile();
  if (manifestFile.size <= 0 || manifestFile.size > 50 * 1024 * 1024)
    throw new Error('The current records file is empty or exceeds the 50 MB safety limit.');
  const text = await manifestFile.text(),
    raw = (await hydrateBrowserManifest(operational, text)) as BackupDatabase,
    normalized = decodeTrackerManifest(raw);
  if (!normalized || normalized.systems.length !== 1 || normalized.systems[0]?.id !== systemId)
    throw new Error('The current records file is invalid or belongs to another information system.');
  const backupDirectory = await browserSupportDirectory(root, 'backup'),
    names = await snapshotNames(backupDirectory),
    auditDirectory = await browserSupportDirectory(root, 'Audit Logs'),
    audit = await verifyBrowserAudit(auditDirectory);
  let manifestSha256 = await verifyBrowserManifestChecksum(operational, text),
    checksumInitialized = false,
    latestName = '',
    latest: Awaited<ReturnType<typeof readVerifiedBackup>> | undefined,
    skippedBackupCount = 0,
    backupRebuilt = false;
  for (const name of names.slice(0, backupSnapshotLimit)) {
    try {
      latest = await readVerifiedBackup(root, name, systemId);
      latestName = name;
      break;
    } catch {
      skippedBackupCount++;
    }
  }
  if (!latest && manifestSha256) {
    await writeVersionedBackup(backupDirectory, raw);
    const replacementNames = await snapshotNames(backupDirectory);
    latestName = replacementNames[0] ?? '';
    if (latestName) latest = await readVerifiedBackup(root, latestName, systemId);
    backupRebuilt = true;
  }
  if (!latest)
    throw new Error(
      manifestSha256
        ? 'A replacement backup could not be verified after the records file and audit chain passed integrity checks.'
        : 'No verified backup snapshot is available. The checksum for the records file cannot be initialized safely without a matching verified backup.'
    );
  if (!manifestSha256) {
    if (!allowChecksumBootstrap) throw new Error('The records file integrity checksum is missing.');
    const currentContentHash = await sha256Hex(
      JSON.stringify({systems: raw.systems, users: raw.users, recognitionAliases: raw.recognitionAliases ?? []})
    );
    if (currentContentHash !== latest.contentHash)
      throw new Error(
        'The records file has no integrity checksum and does not match the newest verified backup. Full Access is blocked until an operator restores a verified backup.'
      );
    manifestSha256 = await sha256Hex(text);
    await writeTextFile(operational, manifestChecksumFilename, `${manifestSha256}  ${manifestFilename}\n`);
    checksumInitialized = true;
  }
  const backupRecoveryWarning =
    skippedBackupCount === 0 && !backupRebuilt
      ? undefined
      : backupRebuilt
        ? 'The backup set contained no usable snapshot. A new checked backup was made from the checked records after the audit log passed its check.'
        : `${skippedBackupCount} newer or invalid backup snapshot(s) were skipped; the newest valid verified backup was used.`;
  return {
    saved: new Date(manifestFile.lastModified).toISOString(),
    backup: latest.created,
    filename: latestName,
    auditEntries: audit.entries,
    auditHeadHash: audit.headHash,
    manifestSha256,
    lastLogon: lastLogonFromAudit(audit.recent),
    checksumInitialized,
    manifest: stripDemoData(normalized),
    backupRecoveryWarning,
    skippedBackupCount,
    backupRebuilt
  };
}
/**
 * startup 'quick': checks before the answer only what Full Access needs to open, and the launcher runs the other checks
 * in the background (the launch and Switch to Full Access). true: the complete check of a start (Map System Folder and
 * Reconnect). false: the complete check with every audit file read (Verify Storage and the restore).
 */
export async function verifyMappedStorageHealth(
  root: StorageRoot,
  systemId: string,
  allowChecksumBootstrap = true,
  startup: boolean | 'quick' = false
): Promise<StorageVerificationResult> {
  if (isPortableRoot(root)) {
    const response = await portableRequest(
      root,
      `verify?logical=${encodeURIComponent(systemId)}&audit=${startup === 'quick' ? 'quick' : startup ? 'startup' : 'manual'}`
    );
    return decodeJsonResponse(response, 'Storage verification', decodeStorageVerificationResponse);
  }
  return verifyBrowserStorageHealth(root, systemId, allowChecksumBootstrap);
}
export async function readLastLogon(root: StorageRoot): Promise<LastLogonRecord> {
  if (isPortableRoot(root)) {
    const response = await portableRequest(root, 'last-logon');
    return decodeJsonResponse(response, 'Last logon', decodeLastLogonRecord);
  }
  const audit = await verifyBrowserAudit(await browserSupportDirectory(root, 'Audit Logs'));
  return lastLogonFromAudit(audit.recent);
}
