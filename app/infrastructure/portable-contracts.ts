import {
  RuntimeDecodeError,
  booleanValue,
  numberValue,
  objectValue,
  optionalBoolean,
  optionalNumber,
  optionalString,
  stringArrayValue,
  stringValue,
  type RuntimeDecoder
} from './runtime-decoders.ts';

const sha256 = (value: string) => /^[a-f0-9]{64}$/i.test(value);

export type LeaseHolder = {actor: string; computer: string; startedAtUtc: string};
/**
 * The shared "Commit pending" marker of a background Commit that has not finished (PortableCommitJobMarker.cs).
 * readable is false when the marker exists but could not be read; the other text fields are then empty.
 */
export type PendingPublication = {
  readable: boolean;
  actor: string;
  computer: string;
  jobId: string;
  startedUtc: string;
  heartbeatUtc: string;
  phase: string;
  heartbeatAgeSeconds: number;
  stale: boolean;
};
export function decodePendingPublication(value: unknown, context: string, path: string): PendingPublication {
  const record = objectValue(value, context, path);
  return {
    readable: booleanValue(record.readable, context, `${path}.readable`),
    actor: stringValue(record.actor, context, `${path}.actor`, 500),
    computer: stringValue(record.computer, context, `${path}.computer`, 255),
    jobId: stringValue(record.jobId, context, `${path}.jobId`, 64),
    startedUtc: stringValue(record.startedUtc, context, `${path}.startedUtc`, 64),
    heartbeatUtc: stringValue(record.heartbeatUtc, context, `${path}.heartbeatUtc`, 64),
    phase: stringValue(record.phase, context, `${path}.phase`, 40),
    heartbeatAgeSeconds: numberValue(record.heartbeatAgeSeconds, context, `${path}.heartbeatAgeSeconds`, 0, 1e10),
    stale: booleanValue(record.stale, context, `${path}.stale`)
  };
}
/** GET pending-publication: none, present (with the marker), or unknown (could not be read; ask again later). */
export type PendingPublicationStatus =
  {state: 'none'} | {state: 'unknown'} | {state: 'present'; pendingPublication: PendingPublication};
export const decodePendingPublicationStatus: RuntimeDecoder<PendingPublicationStatus> = value => {
  const context = 'Commit pending status',
    record = objectValue(value, context),
    state = stringValue(record.state, context, '$.state', 20);
  if (state === 'none' || state === 'unknown') return {state};
  if (state !== 'present') throw new Error(`${context} returned an unknown state.`);
  return {
    state,
    pendingPublication: decodePendingPublication(record.pendingPublication, context, '$.pendingPublication')
  };
};
/** The launcher's own stages of taking Full Access, in milliseconds and in order (PortableLeaseTimes.cs). */
export const leaseAcquireStages = [
  'preparation',
  'open',
  'marker',
  'readRecord',
  'write',
  'replace',
  'readBack',
  'tidyUp',
  'lockDetails'
] as const;
export type LeaseAcquireStageMilliseconds = Record<(typeof leaseAcquireStages)[number], number>;
const lockRecordWays = ['rename', 'replace', 'copy', 'move'] as const;
export type LockRecordPlacedBy = (typeof lockRecordWays)[number];
/** Sent by the launcher when this request took the lock; they are shown and never decide anything. */
export type LeaseAcquireTimes = {
  stageMilliseconds?: LeaseAcquireStageMilliseconds | undefined;
  /** Which try of writing the lock record succeeded, when it was not the first. */
  writeAttempt?: number | undefined;
  /** The launcher had to copy the new lock record over the old one in at least one try. */
  copyFallback?: boolean | undefined;
  /** How the new lock record was put in place in the end; a move is a record put where there was none. */
  placedBy?: LockRecordPlacedBy | undefined;
  /** The Windows error of a rename that failed, after which the launcher used another way. */
  renameError?: number | undefined;
};
/**
 * Reads the times with the limits of the storage check's times (a day a stage). They only inform, so a missing or
 * malformed value is left out and never refuses the answer: Full Access was taken, and the page must know it. Without
 * all nine stages none is kept, and the other fields are kept only with the stages they belong to.
 */
function decodeLeaseAcquireTimes(record: Record<string, unknown>, context: string): LeaseAcquireTimes {
  const known = <T>(read: () => T) => {
      try {
        return read();
      } catch {
        return undefined;
      }
    },
    stageMilliseconds = known(() => {
      const stages = objectValue(record.stageMilliseconds, context, '$.stageMilliseconds');
      return Object.fromEntries(
        leaseAcquireStages.map(key => [
          key,
          numberValue(stages[key], context, `$.stageMilliseconds.${key}`, 0, 24 * 60 * 60 * 1000)
        ])
      ) as LeaseAcquireStageMilliseconds;
    });
  if (!stageMilliseconds) return {};
  const writeAttempt = known(() => numberValue(record.writeAttempt, context, '$.writeAttempt', 2, 100)),
    placedBy = lockRecordWays.find(way => way === record.placedBy),
    renameError = known(() => numberValue(record.renameError, context, '$.renameError', 1, 99_999));
  return {
    stageMilliseconds,
    ...(writeAttempt === undefined ? {} : {writeAttempt}),
    ...(record.copyFallback === true ? {copyFallback: true} : {}),
    ...(placedBy ? {placedBy} : {}),
    ...(renameError === undefined ? {} : {renameError})
  };
}
export type LeaseAcquireResponse = LeaseAcquireTimes & {
  acquired: boolean;
  holder?: LeaseHolder | undefined;
  /** Set when a background Commit's marker refused the lease. */
  pendingPublication?: PendingPublication | undefined;
  /** Set once after an acquire that cleared a stale marker (no activity for 7 days): whose pending Commit was taken over. */
  takenOver?: PendingPublication | undefined;
};
export const decodeLeaseAcquireResponse: RuntimeDecoder<LeaseAcquireResponse> = value => {
  const context = 'Lease acquisition',
    record = objectValue(value, context),
    acquired = booleanValue(record.acquired, context, '$.acquired'),
    pendingPublication =
      record.pendingPublication === undefined || record.pendingPublication === null
        ? undefined
        : decodePendingPublication(record.pendingPublication, context, '$.pendingPublication'),
    takenOver =
      record.takenOver === undefined || record.takenOver === null
        ? undefined
        : decodePendingPublication(record.takenOver, context, '$.takenOver');
  let holder: LeaseHolder | undefined;
  if (record.holder !== undefined && record.holder !== null) {
    const value = objectValue(record.holder, context, '$.holder'),
      startedAtUtc = stringValue(value.startedAtUtc, context, '$.holder.startedAtUtc', 50);
    if (Number.isNaN(Date.parse(startedAtUtc)))
      throw new Error(`${context} returned an invalid lease start timestamp.`);
    holder = {
      actor: stringValue(value.actor, context, '$.holder.actor', 500),
      computer: stringValue(value.computer, context, '$.holder.computer', 255),
      startedAtUtc
    };
  }
  if (acquired && (holder || pendingPublication))
    throw new Error(`${context} returned a holder for an acquired lease.`);
  if (!acquired && takenOver) throw new Error(`${context} returned a taken-over Commit for a refused lease.`);
  if (pendingPublication) return {acquired, holder, pendingPublication};
  const times = acquired ? decodeLeaseAcquireTimes(record, context) : {};
  return takenOver ? {acquired, holder, takenOver, ...times} : {acquired, holder, ...times};
};

/**
 * The launcher's latest Full Access check for this session's lease, sent with each lease renewal. Saves that change
 * only the local copy make no Full Access check of their own; while it holds Full Access the launcher reads the
 * system folder's Full Access record every two minutes in the background, and every request that writes the system
 * folder, Commit Session included, reads it again first (PortableLeaseFencing.cs).
 * - current: the record names this session.
 * - lost: certain; another session took Full Access, or this computer's lock was closed.
 * - unknown: the last read failed (for example, the share did not answer) or found no record (reason
 *   fence-missing); it is not reported as a loss, and a shared write still refuses it through its own fresh check.
 */
export type FullAccessWatch = {
  state: 'current' | 'lost' | 'unknown';
  checkedAtUtc: string;
  lostAtUtc: string | null;
  reason: string | null;
};
/**
 * The launcher's background start-up checks of the system folder, sent with each lease renewal
 * (PortableStartChecksRun.cs, StartChecksHeartbeat).
 * - none: nothing has run in this launcher run, or a run stopped before it ended.
 * - running: a run is active; stage is empty until its first stage begins.
 * - passed: every stage has passed, in a run, at Commit or in the complete check.
 * - unread: no run is active, and the stage named could not be read. That is no finding.
 * - failed: a confirmed problem, in failure. Only a complete check that passes clears it.
 * backup, filename and backupRecoveryWarning are empty, and auditEntries is 0, until their stage has passed.
 */
export type StartChecks = {
  state: (typeof startChecksStates)[number];
  stage: '' | StartCheckStage;
  backup: string;
  filename: string;
  auditEntries: number;
  backupRecoveryWarning: string;
  failure: {stage: StartCheckStage; message: string; atUtc: string} | null;
};
export type StartCheckStage = (typeof startCheckStages)[number];
const startChecksStates = ['none', 'running', 'passed', 'unread', 'failed'] as const;
const startCheckStages = ['records', 'audit', 'backup'] as const;
/**
 * Undefined when the launcher sent none (an earlier launcher, a refused renewal) or sent something else than the
 * above: the checks are only reported here, so an answer that cannot be read must not fail the renewal.
 */
function decodeStartChecks(value: unknown): StartChecks | undefined {
  const context = 'Start-up checks',
    path = '$.startChecks';
  try {
    const record = objectValue(value, context, path),
      state = startChecksStates.find(known => known === record.state),
      stage = record.stage === '' ? '' : startCheckStages.find(known => known === record.stage),
      failed = record.failure === null ? null : objectValue(record.failure, context, `${path}.failure`),
      failedStage = startCheckStages.find(known => known === failed?.stage);
    if (state === undefined || stage === undefined || (state === 'failed') !== (failedStage !== undefined))
      return undefined;
    return {
      state,
      stage,
      backup: stringValue(record.backup, context, `${path}.backup`, 50),
      filename: stringValue(record.filename, context, `${path}.filename`, 500),
      auditEntries: numberValue(record.auditEntries, context, `${path}.auditEntries`),
      backupRecoveryWarning: stringValue(record.backupRecoveryWarning, context, `${path}.backupRecoveryWarning`, 2000),
      failure:
        failed && failedStage
          ? {
              stage: failedStage,
              message: stringValue(failed.message, context, `${path}.failure.message`, 2000),
              atUtc: stringValue(failed.atUtc, context, `${path}.failure.atUtc`, 50)
            }
          : null
    };
  } catch {
    return undefined;
  }
}
export type LeaseRenewResponse = {
  renewed: boolean;
  fullAccess?: FullAccessWatch | undefined;
  startChecks?: StartChecks | undefined;
};
const fullAccessStates = new Set(['current', 'lost', 'unknown']);
const nullableTimestamp = (value: unknown, context: string, path: string) => {
  if (value === null) return null;
  const text = stringValue(value, context, path, 50);
  if (Number.isNaN(Date.parse(text))) throw new RuntimeDecodeError(context, path, 'a timestamp');
  return text;
};
export const decodeLeaseRenewResponse: RuntimeDecoder<LeaseRenewResponse> = value => {
  const context = 'Lease renewal',
    record = objectValue(value, context),
    renewed = booleanValue(record.renewed, context, '$.renewed'),
    startChecks = decodeStartChecks(record.startChecks),
    answer = {renewed, ...(startChecks && {startChecks})};
  if (record.fullAccess === undefined || record.fullAccess === null) return answer;
  const watch = objectValue(record.fullAccess, context, '$.fullAccess'),
    state = stringValue(watch.state, context, '$.fullAccess.state', 20);
  if (!fullAccessStates.has(state)) throw new RuntimeDecodeError(context, '$.fullAccess.state', 'a Full Access state');
  const checkedAtUtc = nullableTimestamp(watch.checkedAtUtc, context, '$.fullAccess.checkedAtUtc');
  if (checkedAtUtc === null) throw new RuntimeDecodeError(context, '$.fullAccess.checkedAtUtc', 'a timestamp');
  return {
    ...answer,
    fullAccess: {
      state: state as FullAccessWatch['state'],
      checkedAtUtc,
      lostAtUtc: nullableTimestamp(watch.lostAtUtc, context, '$.fullAccess.lostAtUtc'),
      reason: watch.reason === null ? null : stringValue(watch.reason, context, '$.fullAccess.reason', 50)
    }
  };
};

export type OperatorDirectoryEntry = {
  fullName: string;
  windowsUser: string;
  firstSeenUtc: string;
  lastSeenUtc: string;
  auditEntries: number;
};
export type OperatorDirectoryResponse = {
  operators: OperatorDirectoryEntry[];
  generatedAtUtc: string;
  auditEntries: number;
};
export const decodeOperatorDirectoryResponse: RuntimeDecoder<OperatorDirectoryResponse> = value => {
  const context = 'Operator directory',
    record = objectValue(value, context),
    input = record.operators,
    generatedAtUtc = stringValue(record.generatedAtUtc, context, '$.generatedAtUtc', 50);
  if (!Array.isArray(input) || input.length > 10000)
    throw new RuntimeDecodeError(context, '$.operators', 'an array with no more than 10000 entries');
  if (Number.isNaN(Date.parse(generatedAtUtc))) throw new Error(`${context} returned an invalid generation timestamp.`);
  const operators = input.map((item, index) => {
    const entry = objectValue(item, context, `$.operators[${index}]`),
      firstSeenUtc = stringValue(entry.firstSeenUtc, context, `$.operators[${index}].firstSeenUtc`, 50),
      lastSeenUtc = stringValue(entry.lastSeenUtc, context, `$.operators[${index}].lastSeenUtc`, 50);
    if (Number.isNaN(Date.parse(firstSeenUtc)) || Number.isNaN(Date.parse(lastSeenUtc)))
      throw new Error(`${context} returned an invalid operator timestamp.`);
    return {
      fullName: stringValue(entry.fullName, context, `$.operators[${index}].fullName`, 100),
      windowsUser: stringValue(entry.windowsUser, context, `$.operators[${index}].windowsUser`, 500),
      firstSeenUtc,
      lastSeenUtc,
      auditEntries: numberValue(entry.auditEntries, context, `$.operators[${index}].auditEntries`, 1, 100000000)
    };
  });
  return {
    operators,
    generatedAtUtc,
    auditEntries: numberValue(record.auditEntries, context, '$.auditEntries', 0, 100000000)
  };
};

/** `dirty` and `metadataCurrent` say whether the protected local database has saves not yet published; `databaseChangePending` also compares state hashes. */
export type WorkspaceStatusResponse = {
  noChanges: boolean;
  stateHash: string;
  databaseChangePending: boolean;
  pendingEvidenceCount: number;
  interruptedRecovery: boolean;
  evidenceWorkPending: boolean;
  /** Reports, error reports and SAAR copies in the local copy that the next Session Commit copies to the system folder. */
  pendingFileCount?: number | undefined;
  /** The SAAR copies among them. */
  pendingSaarCopyCount?: number | undefined;
  /** True while audit lines, about edits (audit-timing.ts) or file moves, wait in the local copy; the next Commit writes them to the audit log. */
  moveAuditPending?: boolean | undefined;
  saved: string;
  backup: string;
  dirty?: boolean | undefined;
  metadataCurrent?: boolean | undefined;
  /** True when the launcher offers background Commit (commit-start); an older launcher, or its switch off, leaves it false. */
  backgroundCommit?: boolean | undefined;
};
export const decodeWorkspaceStatusResponse: RuntimeDecoder<WorkspaceStatusResponse> = value => {
  const context = 'Workspace status',
    record = objectValue(value, context),
    stateHash = stringValue(record.stateHash, context, '$.stateHash', 64),
    noChanges = booleanValue(record.noChanges, context, '$.noChanges'),
    databaseChangePending = booleanValue(record.databaseChangePending, context, '$.databaseChangePending'),
    pendingEvidenceCount = numberValue(record.pendingEvidenceCount, context, '$.pendingEvidenceCount', 0, 100000),
    interruptedRecovery = booleanValue(record.interruptedRecovery, context, '$.interruptedRecovery'),
    evidenceWorkPending = booleanValue(record.evidenceWorkPending, context, '$.evidenceWorkPending'),
    pendingFileCount =
      record.pendingFileCount === undefined
        ? 0
        : numberValue(record.pendingFileCount, context, '$.pendingFileCount', 0, 100000),
    moveAuditPending =
      record.moveAuditPending !== undefined && booleanValue(record.moveAuditPending, context, '$.moveAuditPending');
  if (!sha256(stateHash)) throw new Error(`${context} returned an invalid state hash.`);
  if ((pendingEvidenceCount > 0 || interruptedRecovery) && !evidenceWorkPending)
    throw new Error(`${context} returned contradictory evidence work state.`);
  if (
    noChanges &&
    (databaseChangePending ||
      evidenceWorkPending ||
      pendingEvidenceCount > 0 ||
      interruptedRecovery ||
      pendingFileCount ||
      moveAuditPending)
  )
    throw new Error(`${context} returned a contradictory no changes result.`);
  if (!noChanges && !databaseChangePending && !evidenceWorkPending && !pendingFileCount && !moveAuditPending)
    throw new Error(`${context} returned no reason for a pending change.`);
  return {
    noChanges,
    stateHash,
    databaseChangePending,
    pendingEvidenceCount,
    interruptedRecovery,
    evidenceWorkPending,
    ...(record.pendingFileCount === undefined ? {} : {pendingFileCount}),
    ...(record.pendingSaarCopyCount === undefined
      ? {}
      : {
          pendingSaarCopyCount: numberValue(record.pendingSaarCopyCount, context, '$.pendingSaarCopyCount', 0, 100000)
        }),
    ...(record.moveAuditPending === undefined ? {} : {moveAuditPending}),
    saved: stringValue(record.saved, context, '$.saved', 50),
    backup: stringValue(record.backup, context, '$.backup', 50),
    ...(record.dirty === undefined ? {} : {dirty: booleanValue(record.dirty, context, '$.dirty')}),
    ...(record.metadataCurrent === undefined
      ? {}
      : {metadataCurrent: booleanValue(record.metadataCurrent, context, '$.metadataCurrent')}),
    ...(record.backgroundCommit === undefined
      ? {}
      : {backgroundCommit: booleanValue(record.backgroundCommit, context, '$.backgroundCommit')})
  };
};

export type WorkspacePublicationProgress = {
  active: boolean;
  phase: string;
  processed: number;
  total: number;
  filename: string;
  updatedAtUtc?: string | undefined;
};
export const decodeWorkspacePublicationProgress: RuntimeDecoder<WorkspacePublicationProgress> = value => {
  const context = 'Workspace publication progress',
    record = objectValue(value, context),
    active = booleanValue(record.active, context, '$.active'),
    phase = stringValue(record.phase, context, '$.phase', 100),
    processed = numberValue(record.processed, context, '$.processed', 0, 1000000),
    total = numberValue(record.total, context, '$.total', 0, 1000000),
    filename = stringValue(record.filename, context, '$.filename', 500),
    updatedAtUtc = optionalString(record, 'updatedAtUtc', context, 50);
  if (processed > total) throw new Error(`${context} returned progress beyond its total.`);
  if (updatedAtUtc && Number.isNaN(Date.parse(updatedAtUtc)))
    throw new Error(`${context} returned an invalid UTC timestamp.`);
  return {active, phase, processed, total, filename, updatedAtUtc};
};

export type StoredEvidenceResponse = {
  filename: string;
  path: string;
  sha256: string;
  pdfSha256?: string | undefined;
  stored?: boolean | undefined;
};
export const decodeEvidenceFilenameResponse: RuntimeDecoder<{filename: string}> = value => {
  const context = 'Evidence storage',
    record = objectValue(value, context);
  return {filename: stringValue(record.filename, context, '$.filename', 500)};
};
export const decodeStoredEvidenceResponse: RuntimeDecoder<StoredEvidenceResponse> = value => {
  const context = 'Evidence storage',
    record = objectValue(value, context),
    filename = stringValue(record.filename, context, '$.filename', 500),
    path = stringValue(record.path, context, '$.path'),
    hash = stringValue(record.sha256, context, '$.sha256', 64),
    pdfHash = optionalString(record, 'pdfSha256', context, 64);
  if (!sha256(hash) || (pdfHash && !sha256(pdfHash)))
    throw new Error(`${context} returned an invalid SHA-256 receipt.`);
  return {filename, path, sha256: hash, pdfSha256: pdfHash, stored: optionalBoolean(record, 'stored', context)};
};

export type EvidenceStatusResponse = StoredEvidenceResponse & {stored: boolean};
export const decodeEvidenceStatusResponse: RuntimeDecoder<EvidenceStatusResponse> = value => {
  const decoded = decodeStoredEvidenceResponse(value);
  if (decoded.stored === undefined) throw new Error('Evidence status returned no stored flag.');
  return {...decoded, stored: decoded.stored};
};

/**
 * A folder chosen in the picker: inspected only. `selection` is the one-time token that `select-confirm` maps it with.
 * The answer of `select-confirm` has `otherLocalCopy`, as CachedMappingResponse has.
 */
export type SelectedFolderResponse = {
  cancelled?: boolean | undefined;
  folderName?: string | undefined;
  selection?: string | undefined;
  otherLocalCopy?: string | undefined;
  manifest?: unknown;
};
export const decodeSelectedFolderResponse: RuntimeDecoder<SelectedFolderResponse> = value => {
  const context = 'Folder selection',
    record = objectValue(value, context),
    otherLocalCopy = optionalString(record, 'otherLocalCopy', context, 1000);
  return {
    cancelled: optionalBoolean(record, 'cancelled', context),
    folderName: optionalString(record, 'folderName', context, 500),
    ...(record.selection !== undefined ? {selection: optionalString(record, 'selection', context, 64)} : {}),
    ...(otherLocalCopy === undefined ? {} : {otherLocalCopy}),
    manifest: record.manifest
  };
};

export type CachedMappingContract = {
  storageId: string;
  systemId: string;
  folderName: string;
  manifest: unknown;
  source?: 'local-cache' | 'shared' | 'shared-cache' | undefined;
  cachedAtUtc?: string | undefined;
  stateHash?: string | undefined;
};
export type CachedMappingResponse = {
  lastSystemId?: string | undefined;
  mappings?: CachedMappingContract[] | undefined;
  droppedMappings?: string[] | undefined;
  /** The folder of a second local copy that may hold changes or files not shown (PortableLocalCopyPlace.cs); in every answer of the run. */
  otherLocalCopy?: string | undefined;
};
export const decodeCachedMappingResponse: RuntimeDecoder<CachedMappingResponse> = value => {
  const context = 'Saved mappings',
    record = objectValue(value, context),
    input = record.mappings;
  if (input !== undefined && (!Array.isArray(input) || input.length > 1000))
    throw new Error(`${context} returned an invalid mappings list.`);
  const mappings = input?.map((item, index) => {
    const mapping = objectValue(item, context, `$.mappings[${index}]`),
      source = optionalString(mapping, 'source', context, 20);
    if (source !== undefined && !['local-cache', 'shared', 'shared-cache'].includes(source))
      throw new RuntimeDecodeError(context, `$.mappings[${index}].source`, 'a recognized mapping source');
    const stateHash = optionalString(mapping, 'stateHash', context, 64);
    if (stateHash !== undefined && !sha256(stateHash)) throw new Error(`${context} returned an invalid state hash.`);
    return {
      storageId: stringValue(mapping.storageId, context, `$.mappings[${index}].storageId`, 100),
      systemId: stringValue(mapping.systemId, context, `$.mappings[${index}].systemId`, 100),
      folderName: stringValue(mapping.folderName, context, `$.mappings[${index}].folderName`, 500),
      manifest: mapping.manifest,
      source: source as CachedMappingContract['source'],
      cachedAtUtc: optionalString(mapping, 'cachedAtUtc', context, 50),
      stateHash
    };
  });
  const dropped = record.droppedMappings;
  if (
    dropped !== undefined &&
    (!Array.isArray(dropped) ||
      dropped.length > 1000 ||
      !dropped.every(name => typeof name === 'string' && name.length > 0 && name.length <= 500))
  )
    throw new Error(`${context} returned an invalid dropped-mapping list.`);
  const otherLocalCopy = optionalString(record, 'otherLocalCopy', context, 1000);
  return {
    lastSystemId: optionalString(record, 'lastSystemId', context, 100),
    mappings,
    ...(dropped?.length ? {droppedMappings: dropped as string[]} : {}),
    ...(otherLocalCopy === undefined ? {} : {otherLocalCopy})
  };
};

export type LastLogonRecord = {
  available: boolean;
  actor: string;
  timestampUtc: string;
  accessMode: string;
  actionCount: number;
  syncActions: number;
  userChanges: number;
  evidenceActions: number;
  reportActions: number;
  administrativeActions: number;
};
export const decodeLastLogonRecord: RuntimeDecoder<LastLogonRecord> = value => {
  const context = 'Last logon',
    record = objectValue(value, context),
    available = booleanValue(record.available, context, '$.available'),
    actor = stringValue(record.actor, context, '$.actor', 500),
    timestampUtc = stringValue(record.timestampUtc, context, '$.timestampUtc', 50),
    accessMode = stringValue(record.accessMode, context, '$.accessMode', 30);
  if (available && (!actor || !timestampUtc || Number.isNaN(Date.parse(timestampUtc))))
    throw new Error(`${context} returned an incomplete prior session.`);
  if (accessMode && !['Read-Only', 'Full Access'].includes(accessMode))
    throw new RuntimeDecodeError(context, '$.accessMode', 'a recognized access mode');
  return {
    available,
    actor,
    timestampUtc,
    accessMode,
    actionCount: numberValue(record.actionCount, context, '$.actionCount', 0, 10000000),
    syncActions: numberValue(record.syncActions, context, '$.syncActions', 0, 10000000),
    userChanges: numberValue(record.userChanges, context, '$.userChanges', 0, 10000000),
    evidenceActions: numberValue(record.evidenceActions, context, '$.evidenceActions', 0, 10000000),
    reportActions: numberValue(record.reportActions, context, '$.reportActions', 0, 10000000),
    administrativeActions: numberValue(record.administrativeActions, context, '$.administrativeActions', 0, 10000000)
  };
};

/** How long each stage of the launcher's storage check took, in whole milliseconds. */
export type StorageVerificationStageMilliseconds = {
  /** Reading and checking the records catalog and every records section. */
  records: number;
  /** The audit-log check; auditVerification says which kind ran. */
  audit: number;
  /** Reading and checking the newest backup, and making a replacement when none was usable. */
  backup: number;
  /** Bringing this computer's local copy up to date with the checked records. */
  localCopy: number;
};
export type StorageVerificationResponse = {
  saved: string;
  backup: string;
  filename: string;
  auditEntries: number;
  auditHeadHash: string;
  /**
   * full-chain: every audit file was read. verified-checkpoint: only the files' names, sizes and times were compared.
   * new-lines: the entries added since this computer's last check were read.
   */
  auditVerification?: 'full-chain' | 'verified-checkpoint' | 'new-lines' | undefined;
  stageMilliseconds?: StorageVerificationStageMilliseconds | undefined;
  manifestSha256: string;
  lastLogon?: LastLogonRecord | undefined;
  checksumInitialized?: boolean | undefined;
  manifest?: unknown;
  localWorkspace?: boolean | undefined;
  workspacePath?: string | undefined;
  workspaceResumed?: boolean | undefined;
  workspaceRebased?: boolean | undefined;
  backupRecoveryWarning?: string | undefined;
  skippedBackupCount?: number | undefined;
  backupRebuilt?: boolean | undefined;
  /** Checks were left to the launcher's background run (audit=quick); backup and filename are then empty. */
  deferred?: boolean | undefined;
  /** The records sections were read for this answer. */
  recordsRead?: boolean | undefined;
};
export const decodeStorageVerificationResponse: RuntimeDecoder<StorageVerificationResponse> = value => {
  const context = 'Storage verification',
    record = objectValue(value, context),
    manifestSha256 = stringValue(record.manifestSha256, context, '$.manifestSha256', 64),
    auditHeadHash = stringValue(record.auditHeadHash, context, '$.auditHeadHash', 64);
  if (!sha256(manifestSha256) || !sha256(auditHeadHash))
    throw new Error(`${context} returned an invalid cryptographic hash.`);
  const auditVerification = optionalString(record, 'auditVerification', context, 30);
  if (
    auditVerification !== undefined &&
    auditVerification !== 'full-chain' &&
    auditVerification !== 'verified-checkpoint' &&
    auditVerification !== 'new-lines'
  )
    throw new RuntimeDecodeError(context, '$.auditVerification', 'full-chain, verified-checkpoint or new-lines');
  let stageMilliseconds: StorageVerificationStageMilliseconds | undefined;
  if (record.stageMilliseconds !== undefined) {
    const stages = objectValue(record.stageMilliseconds, context, '$.stageMilliseconds'),
      // A day is far beyond any check; the limit only refuses a value that cannot be a duration.
      stage = (key: keyof StorageVerificationStageMilliseconds) =>
        numberValue(stages[key], context, `$.stageMilliseconds.${key}`, 0, 24 * 60 * 60 * 1000);
    stageMilliseconds = {
      records: stage('records'),
      audit: stage('audit'),
      backup: stage('backup'),
      localCopy: stage('localCopy')
    };
  }
  return {
    saved: stringValue(record.saved, context, '$.saved', 50),
    backup: stringValue(record.backup, context, '$.backup', 50),
    filename: stringValue(record.filename, context, '$.filename', 500),
    auditEntries: numberValue(record.auditEntries, context, '$.auditEntries'),
    auditHeadHash,
    auditVerification,
    stageMilliseconds,
    manifestSha256,
    lastLogon: record.lastLogon === undefined ? undefined : decodeLastLogonRecord(record.lastLogon),
    checksumInitialized: optionalBoolean(record, 'checksumInitialized', context),
    manifest: record.manifest,
    localWorkspace: optionalBoolean(record, 'localWorkspace', context),
    workspacePath: optionalString(record, 'workspacePath', context),
    workspaceResumed: optionalBoolean(record, 'workspaceResumed', context),
    workspaceRebased: optionalBoolean(record, 'workspaceRebased', context),
    backupRecoveryWarning: optionalString(record, 'backupRecoveryWarning', context, 2000),
    skippedBackupCount: optionalNumber(record, 'skippedBackupCount', context),
    backupRebuilt: optionalBoolean(record, 'backupRebuilt', context),
    // Anything but true is today's complete answer.
    deferred: record.deferred === true,
    recordsRead: record.recordsRead === true
  };
};

export type LegacyWorkspaceRecoveryStatus = {
  required: boolean;
  dirty: boolean;
  legacy: boolean;
  baseSnapshotAvailable: boolean;
  systemName: string;
  userCount: number;
  savedAtUtc: string;
  baseSharedSha256: string;
  sharedManifestSha256: string;
  sharedDataWillChange: false;
  automaticDeletion: false;
};
export const decodeLegacyWorkspaceRecoveryStatus: RuntimeDecoder<LegacyWorkspaceRecoveryStatus> = value => {
  const context = 'Legacy workspace recovery',
    record = objectValue(value, context),
    baseSharedSha256 = stringValue(record.baseSharedSha256, context, '$.baseSharedSha256', 64),
    sharedManifestSha256 = stringValue(record.sharedManifestSha256, context, '$.sharedManifestSha256', 64);
  if ((baseSharedSha256 && !sha256(baseSharedSha256)) || (sharedManifestSha256 && !sha256(sharedManifestSha256)))
    throw new Error(`${context} returned an invalid cryptographic hash.`);
  const sharedDataWillChange = booleanValue(record.sharedDataWillChange, context, '$.sharedDataWillChange'),
    automaticDeletion = booleanValue(record.automaticDeletion, context, '$.automaticDeletion');
  if (sharedDataWillChange || automaticDeletion) throw new Error(`${context} returned an unsafe recovery policy.`);
  return {
    required: booleanValue(record.required, context, '$.required'),
    dirty: booleanValue(record.dirty, context, '$.dirty'),
    legacy: booleanValue(record.legacy, context, '$.legacy'),
    baseSnapshotAvailable: booleanValue(record.baseSnapshotAvailable, context, '$.baseSnapshotAvailable'),
    systemName: stringValue(record.systemName, context, '$.systemName', 200),
    userCount: numberValue(record.userCount, context, '$.userCount', 0, 1000000),
    savedAtUtc: stringValue(record.savedAtUtc, context, '$.savedAtUtc', 50),
    baseSharedSha256,
    sharedManifestSha256,
    sharedDataWillChange: false,
    automaticDeletion: false
  };
};

export type LegacyWorkspaceReviewPackage = {
  created: true;
  filename: string;
  path: string;
  sha256: string;
  createdAtUtc: string;
  sharedDataChanged: false;
  evidenceIncluded: false;
};
export const decodeLegacyWorkspaceReviewPackage: RuntimeDecoder<LegacyWorkspaceReviewPackage> = value => {
  const context = 'Legacy workspace review export',
    record = objectValue(value, context),
    hash = stringValue(record.sha256, context, '$.sha256', 64),
    created = booleanValue(record.created, context, '$.created'),
    sharedDataChanged = booleanValue(record.sharedDataChanged, context, '$.sharedDataChanged'),
    evidenceIncluded = booleanValue(record.evidenceIncluded, context, '$.evidenceIncluded');
  if (!created || sharedDataChanged || evidenceIncluded || !sha256(hash))
    throw new Error(`${context} returned an unsafe or invalid package receipt.`);
  return {
    created: true,
    filename: stringValue(record.filename, context, '$.filename', 500),
    path: stringValue(record.path, context, '$.path'),
    sha256: hash,
    createdAtUtc: stringValue(record.createdAtUtc, context, '$.createdAtUtc', 50),
    sharedDataChanged: false,
    evidenceIncluded: false
  };
};

export type LegacyWorkspaceRecoveryResult = StorageVerificationResponse & {
  recoveryCompleted: true;
  archivedWorkspacePath: string;
  reviewPackage: LegacyWorkspaceReviewPackage;
};
export const decodeLegacyWorkspaceRecoveryResult: RuntimeDecoder<LegacyWorkspaceRecoveryResult> = value => {
  const context = 'Legacy workspace reset',
    record = objectValue(value, context),
    verification = decodeStorageVerificationResponse(value),
    recoveryCompleted = booleanValue(record.recoveryCompleted, context, '$.recoveryCompleted');
  if (!recoveryCompleted) throw new Error(`${context} did not confirm completion.`);
  return {
    ...verification,
    recoveryCompleted: true,
    archivedWorkspacePath: stringValue(record.archivedWorkspacePath, context, '$.archivedWorkspacePath'),
    reviewPackage: decodeLegacyWorkspaceReviewPackage(record.reviewPackage)
  };
};

export type PathMutationResponse = {
  path: string;
  collision?: boolean | undefined;
  existing?: string | undefined;
  missing?: boolean | undefined;
  /** Organize, normalize and rework: the launcher left the move of a file on the system folder for the next Commit. */
  queued?: boolean | undefined;
  /** Organize, normalize and rework: a waiting move was cancelled (back to the path the file holds on the system folder). */
  cancelled?: boolean | undefined;
  /** Relabel: only the local copy has the file, so nothing in the system folder changed. */
  local?: true;
  /** Normalize, with queued: no record was known to name the file, so Commit renames it without one. */
  unrecorded?: boolean | undefined;
  /**
   * Organize and normalize, with queued: the file's hashes (its own, and that of the PDF in its ZIP when the launcher has
   * it). A relabel (field `path`) gives its one hash as text, which nothing reads.
   */
  sha256?: string[] | undefined;
};
export function decodePathMutationResponse(field: string, context: string): RuntimeDecoder<PathMutationResponse> {
  return value => {
    const record = objectValue(value, context);
    return {
      path: stringValue(record[field], context, `$.${field}`),
      collision: optionalBoolean(record, 'collision', context),
      existing: optionalString(record, 'existing', context),
      missing: optionalBoolean(record, 'missing', context),
      queued: optionalBoolean(record, 'queued', context),
      cancelled: optionalBoolean(record, 'cancelled', context),
      ...(optionalBoolean(record, 'local', context) ? {local: true} : {}),
      unrecorded: optionalBoolean(record, 'unrecorded', context),
      sha256:
        record.sha256 === undefined || field === 'path'
          ? undefined
          : stringArrayValue(record.sha256, context, '$.sha256', 1000, 64)
    };
  };
}

export const decodeOrganizationList: RuntimeDecoder<string[]> = value =>
  stringArrayValue(value, 'Organization listing', '$', 1000, 200);
export const decodeOrganizationResponse: RuntimeDecoder<{organization: string}> = value => {
  const context = 'Organization creation',
    record = objectValue(value, context);
  return {organization: stringValue(record.organization, context, '$.organization', 200)};
};

export const decodeOperationReceipt: RuntimeDecoder<{operationId?: string | undefined}> = value => {
  const context = 'Operation receipt',
    record = objectValue(value, context);
  return {operationId: optionalString(record, 'operationId', context, 100)};
};

export type StorageOperationReceipt = {
  completed: boolean;
  running?: boolean | undefined;
  failed?: boolean | undefined;
  action?: string | undefined;
  startedAtUtc?: string | undefined;
  message?: string | undefined;
  completedAtUtc?: string | undefined;
  responseAvailable?: boolean | undefined;
  response?: string | undefined;
};
export const decodeStorageOperationReceipt: RuntimeDecoder<StorageOperationReceipt> = value => {
  const context = 'Storage operation receipt',
    record = objectValue(value, context),
    completed = booleanValue(record.completed, context, '$.completed');
  if (!completed) {
    const running = record.running === undefined ? false : booleanValue(record.running, context, '$.running'),
      failed = record.failed === undefined ? false : booleanValue(record.failed, context, '$.failed'),
      action = record.action === undefined ? undefined : stringValue(record.action, context, '$.action', 100),
      startedAtUtc =
        record.startedAtUtc === undefined ? undefined : stringValue(record.startedAtUtc, context, '$.startedAtUtc', 50),
      message = record.message === undefined ? undefined : stringValue(record.message, context, '$.message', 1000);
    if (running && failed) throw new Error(`${context} returned contradictory in-progress and failed states.`);
    if (startedAtUtc && Number.isNaN(Date.parse(startedAtUtc)))
      throw new Error(`${context} returned an invalid start timestamp.`);
    return {completed: false, running, failed, action, startedAtUtc, message};
  }
  const completedAtUtc = stringValue(record.completedAtUtc, context, '$.completedAtUtc', 50),
    responseAvailable = booleanValue(record.responseAvailable, context, '$.responseAvailable'),
    response = stringValue(record.response, context, '$.response', 2 * 1024 * 1024);
  if (Number.isNaN(Date.parse(completedAtUtc))) throw new Error(`${context} returned an invalid UTC timestamp.`);
  if (responseAvailable !== Boolean(response)) throw new Error(`${context} returned a contradictory response state.`);
  return {
    completed: true,
    action: stringValue(record.action, context, '$.action', 100),
    completedAtUtc,
    responseAvailable,
    response
  };
};

export type LauncherControlResponse = {
  activeStorageRequests: number;
  longOperationActive: boolean;
  activeOperation?: string | undefined;
};
export const decodeLauncherControlResponse: RuntimeDecoder<LauncherControlResponse> = value => {
  const context = 'Launcher activity',
    record = objectValue(value, context);
  return {
    activeStorageRequests: numberValue(record.activeStorageRequests, context, '$.activeStorageRequests', 0, 10000),
    longOperationActive: booleanValue(record.longOperationActive, context, '$.longOperationActive'),
    activeOperation: optionalString(record, 'activeOperation', context, 200)
  };
};

export type PublishResponse = {
  saved: string;
  backup?: string | undefined;
  unchanged?: boolean | undefined;
  noChanges?: boolean | undefined;
  evidenceFastPath?: boolean | undefined;
  stateHash?: string | undefined;
  publishedFiles?: number | undefined;
  completedFiles?: number | undefined;
  /** Reports and error-report files the Commit copied from the local copy to the system folder. */
  publishedReports?: number | undefined;
  publishedErrorReports?: number | undefined;
  completionErrors?: string[] | undefined;
  manifestSha256?: string | undefined;
  manifest?: unknown;
  compressedForPublication?: number | undefined;
  deferredLocalPdfs?: number | undefined;
  reusedFiles?: number | undefined;
  archivedConflicts?: number | undefined;
  /** File moves the Commit left waiting because the saved Sync review they belong to can still be applied. */
  heldMoves?: number | undefined;
  /**
   * Set when audit lines waited on this computer or this Commit made some: whether they are now in the audit log. A
   * background Commit does not set it, because it ends only once they are.
   */
  waitingAudit?: 'written' | 'waiting' | undefined;
  /** How long the steps of a foreground Commit took, for its audit line: the same times from the fullest text on. */
  commitTimes?: string[] | undefined;
};
/** The texts only inform, so texts that cannot be read are left out and never refuse the answer: the Commit is done. */
function decodeCommitTimes(value: unknown, context: string) {
  try {
    const texts = stringArrayValue(value, context, '$.commitTimes', 100, 500);
    return texts.length ? {commitTimes: texts} : {};
  } catch {
    return {};
  }
}
export const decodePublishResponse: RuntimeDecoder<PublishResponse> = value => {
  const context = 'Workspace publication',
    record = objectValue(value, context),
    completionErrors =
      record.completionErrors === undefined
        ? undefined
        : stringArrayValue(record.completionErrors, context, '$.completionErrors', 10000, 500),
    stateHash = optionalString(record, 'stateHash', context, 64),
    waitingAudit = optionalString(record, 'waitingAudit', context, 20);
  if (stateHash !== undefined && !sha256(stateHash)) throw new Error(`${context} returned an invalid state hash.`);
  if (waitingAudit !== undefined && waitingAudit !== 'written' && waitingAudit !== 'waiting')
    throw new Error(`${context} returned an unknown state of the waiting audit lines.`);
  return {
    saved: stringValue(record.saved, context, '$.saved', 50),
    backup: optionalString(record, 'backup', context, 50),
    unchanged: optionalBoolean(record, 'unchanged', context),
    noChanges: optionalBoolean(record, 'noChanges', context),
    evidenceFastPath: optionalBoolean(record, 'evidenceFastPath', context),
    stateHash,
    publishedFiles: optionalNumber(record, 'publishedFiles', context),
    completedFiles: optionalNumber(record, 'completedFiles', context),
    publishedReports: optionalNumber(record, 'publishedReports', context),
    publishedErrorReports: optionalNumber(record, 'publishedErrorReports', context),
    completionErrors,
    manifestSha256: optionalString(record, 'manifestSha256', context, 64),
    manifest: record.manifest,
    compressedForPublication: optionalNumber(record, 'compressedForPublication', context),
    deferredLocalPdfs: optionalNumber(record, 'deferredLocalPdfs', context),
    reusedFiles: optionalNumber(record, 'reusedFiles', context),
    archivedConflicts: optionalNumber(record, 'archivedConflicts', context),
    heldMoves:
      record.moves === undefined ? undefined : optionalNumber(objectValue(record.moves, context), 'held', context),
    ...(waitingAudit === undefined ? {} : {waitingAudit}),
    ...decodeCommitTimes(record.commitTimes, context)
  };
};

/**
 * The New SAARs routes (portable-launcher/PortableNewSaarFiles.cs and PortableNewSaarHandled.cs). Every one reads or
 * writes only the local workspace and is refused in Read-Only.
 */
export const newSaarListLimit = 200;
export const newSaarActions = [
  'add-to-request',
  'start-request',
  'file-on-user',
  'add-user',
  'disable-user',
  'clear'
] as const;
export type NewSaarAction = (typeof newSaarActions)[number];
export const newSaarClearReasons = ['duplicate', 'older-copy', 'unreadable', 'operator'] as const;
export type NewSaarClearReason = (typeof newSaarClearReasons)[number];
const newSaarFileErrors = ['path-too-long', 'link', 'unreadable'] as const;

/** A file waiting in a New SAARs folder: size, time and SHA-256, or an error and none of them. */
export type NewSaarWaitingFile = {
  organization: string;
  name: string;
  size?: number | undefined;
  modifiedUtc?: string | undefined;
  /** Missing for a file over 100 MB, which can only be removed by hand. */
  sha256?: string | undefined;
  /** Over the 25 MB SAAR limit: listed, never served by new-saar-file. */
  tooLarge?: boolean | undefined;
  error?: (typeof newSaarFileErrors)[number] | undefined;
};
/** A handled file that can still be put back: its action is not in the local record. */
export type NewSaarHandledEntry = {
  id: string;
  organization: string;
  name: string;
  /** Empty only for a file over 100 MB with no readable note. */
  sha256: string;
  size: number;
  /** 'unknown' when the file has no readable note. */
  action: NewSaarAction | 'unknown';
  requestId?: string | undefined;
  userId?: string | undefined;
  evidence?: string | undefined;
  reason?: NewSaarClearReason | undefined;
  /** Empty when the file has no readable note. */
  handledUtc: string;
};
export type NewSaarListResponse = {
  files: NewSaarWaitingFile[];
  truncated: boolean;
  handled: NewSaarHandledEntry[];
  handledTruncated: boolean;
  purged: number;
};

const oneOf = <T extends string>(values: readonly T[], value: string, context: string, path: string): T => {
  if (!(values as readonly string[]).includes(value)) throw new RuntimeDecodeError(context, path, values.join(' | '));
  return value as T;
};
const optionalSha256 = (record: Record<string, unknown>, key: string, context: string, path: string) => {
  const value = optionalString(record, key, context, 64);
  if (value !== undefined && !sha256(value)) throw new RuntimeDecodeError(context, `${path}.${key}`, 'a SHA-256');
  return value;
};
const optionalOneOf = <T extends string>(
  values: readonly T[],
  record: Record<string, unknown>,
  key: string,
  context: string,
  path: string
) => {
  const value = optionalString(record, key, context, 50);
  return value === undefined ? undefined : oneOf(values, value, context, `${path}.${key}`);
};
const newSaarList = <T>(value: unknown, context: string, path: string, item: (value: unknown, path: string) => T) => {
  if (!Array.isArray(value) || value.length > newSaarListLimit)
    throw new RuntimeDecodeError(context, path, `an array with at most ${newSaarListLimit} items`);
  return value.map((entry, index) => item(entry, `${path}[${index}]`));
};

export const decodeNewSaarListResponse: RuntimeDecoder<NewSaarListResponse> = value => {
  const context = 'New SAARs listing',
    record = objectValue(value, context);
  return {
    files: newSaarList(record.files, context, '$.files', (item, path) => {
      const entry = objectValue(item, context, path),
        modifiedUtc = optionalString(entry, 'modifiedUtc', context, 50);
      if (modifiedUtc !== undefined && Number.isNaN(Date.parse(modifiedUtc)))
        throw new RuntimeDecodeError(context, `${path}.modifiedUtc`, 'a timestamp');
      return {
        organization: stringValue(entry.organization, context, `${path}.organization`, 80),
        name: stringValue(entry.name, context, `${path}.name`, 260),
        size: optionalNumber(entry, 'size', context),
        modifiedUtc,
        sha256: optionalSha256(entry, 'sha256', context, path),
        tooLarge: optionalBoolean(entry, 'tooLarge', context),
        error: optionalOneOf(newSaarFileErrors, entry, 'error', context, path)
      };
    }),
    truncated: booleanValue(record.truncated, context, '$.truncated'),
    handled: newSaarList(record.handled, context, '$.handled', (item, path) => {
      const entry = objectValue(item, context, path),
        hash = stringValue(entry.sha256, context, `${path}.sha256`, 64);
      if (hash !== '' && !sha256(hash)) throw new RuntimeDecodeError(context, `${path}.sha256`, 'a SHA-256');
      return {
        id: stringValue(entry.id, context, `${path}.id`, 270),
        organization: stringValue(entry.organization, context, `${path}.organization`, 80),
        name: stringValue(entry.name, context, `${path}.name`, 260),
        sha256: hash,
        size: numberValue(entry.size, context, `${path}.size`),
        action: oneOf(
          [...newSaarActions, 'unknown'] as const,
          stringValue(entry.action, context, `${path}.action`, 50),
          context,
          `${path}.action`
        ),
        requestId: optionalString(entry, 'requestId', context, 100),
        userId: optionalString(entry, 'userId', context, 100),
        evidence: optionalString(entry, 'evidence', context, 260),
        reason: optionalOneOf(newSaarClearReasons, entry, 'reason', context, path),
        handledUtc: stringValue(entry.handledUtc, context, `${path}.handledUtc`, 50)
      };
    }),
    handledTruncated: booleanValue(record.handledTruncated, context, '$.handledTruncated'),
    purged: numberValue(record.purged, context, '$.purged')
  };
};

/** new-saar-open sends {opened:true}. */
export const decodeNewSaarOpenResponse: RuntimeDecoder<{opened: true}> = value => {
  const context = 'Open New SAARs folder',
    record = objectValue(value, context);
  if (record.opened !== true) throw new RuntimeDecodeError(context, '$.opened', 'true');
  return {opened: true};
};

export type NewSaarHandleResponse = {handled: true; id: string; organization: string; name: string; sha256: string};
export const decodeNewSaarHandleResponse: RuntimeDecoder<NewSaarHandleResponse> = value => {
  const context = 'New SAARs handled move',
    record = objectValue(value, context),
    hash = stringValue(record.sha256, context, '$.sha256', 64);
  if (record.handled !== true) throw new RuntimeDecodeError(context, '$.handled', 'true');
  if (!sha256(hash)) throw new RuntimeDecodeError(context, '$.sha256', 'a SHA-256');
  return {
    handled: true,
    id: stringValue(record.id, context, '$.id', 270),
    organization: stringValue(record.organization, context, '$.organization', 80),
    name: stringValue(record.name, context, '$.name', 260),
    sha256: hash
  };
};

export type NewSaarMoveResponse = {moved: true; organization: string; name: string; sha256: string};
export const decodeNewSaarMoveResponse: RuntimeDecoder<NewSaarMoveResponse> = value => {
  const context = 'Move to New SAARs folder',
    record = objectValue(value, context),
    hash = stringValue(record.sha256, context, '$.sha256', 64);
  if (record.moved !== true) throw new RuntimeDecodeError(context, '$.moved', 'true');
  if (!sha256(hash)) throw new RuntimeDecodeError(context, '$.sha256', 'a SHA-256');
  return {
    moved: true,
    organization: stringValue(record.organization, context, '$.organization', 80),
    name: stringValue(record.name, context, '$.name', 260),
    sha256: hash
  };
};

export type NewSaarRestoreResponse = {restored: true; organization: string; name: string; sha256: string};
export const decodeNewSaarRestoreResponse: RuntimeDecoder<NewSaarRestoreResponse> = value => {
  const context = 'New SAARs put back',
    record = objectValue(value, context),
    hash = stringValue(record.sha256, context, '$.sha256', 64);
  if (record.restored !== true) throw new RuntimeDecodeError(context, '$.restored', 'true');
  if (!sha256(hash)) throw new RuntimeDecodeError(context, '$.sha256', 'a SHA-256');
  return {
    restored: true,
    organization: stringValue(record.organization, context, '$.organization', 80),
    name: stringValue(record.name, context, '$.name', 260),
    sha256: hash
  };
};
