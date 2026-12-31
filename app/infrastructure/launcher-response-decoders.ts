import {
  RuntimeDecodeError,
  booleanValue,
  numberValue,
  objectValue,
  optionalBoolean,
  optionalNumber,
  optionalString,
  stringValue,
  type RuntimeDecoder
} from './runtime-decoders.ts';

/**
 * Decoders for launcher replies the app used to read with a bare cast. Each one accepts what the matching route in
 * portable-launcher/*.cs can send (every branch, optional fields and nulls), checks only the fields the app reads, and
 * ignores the rest. Types are declared here, not imported from the app or components, so the infrastructure layer stays
 * independent; they are structurally the same as the app types they replace.
 */

const sha256 = (value: string) => /^[a-f0-9]{64}$/i.test(value);

/**
 * The launcher's JavaScriptSerializer stops at 100 million characters. Non-ASCII text is written unescaped, so a reply
 * at that limit can be up to three times as many UTF-8 bytes. Used for the replies whose size grows with the number of
 * evidence files (Sync pipeline, archive preflight, evidence locations, active-evidence recovery).
 */
export const launcherSerializerByteLimit = 3 * 100 * 1024 * 1024;

/** Text the app shows or cleans itself (names, messages, paths read from records): any characters, bounded length. */
export function textValue(value: unknown, context: string, path: string, max = 32767): string {
  if (typeof value !== 'string' || value.length > max)
    throw new RuntimeDecodeError(context, path, `text no longer than ${max} characters`);
  return value;
}

export function listValue<T>(
  value: unknown,
  context: string,
  path: string,
  maxItems: number,
  item: (value: unknown, path: string) => T
): T[] {
  if (!Array.isArray(value) || value.length > maxItems)
    throw new RuntimeDecodeError(context, path, `an array with at most ${maxItems} items`);
  return value.map((entry, index) => item(entry, `${path}[${index}]`));
}

/** An optional string the launcher may also send as null; null is kept as null. */
function nullableOptionalString(
  record: Record<string, unknown>,
  key: string,
  context: string,
  max = 32767
): string | null | undefined {
  return record[key] === null ? null : optionalString(record, key, context, max);
}

/** No cap of its own in the launcher: the byte limit of the reply bounds these lists. */
const unboundedItems = Number.MAX_SAFE_INTEGER;

// unarchive-select-folder / unarchive-select-files: Program.cs sends {cancelled:true,items:[]} on cancel; otherwise
// PortableStorage.ListUnarchiveCandidates sends {cancelled:false, items:[{path, filename, folder, size, extracted?}]};
// extracted marks a ZIP whose PDF already waits in the local copy for Commit.
export type UnarchiveSelectionItem = {
  path: string;
  filename: string;
  folder: string;
  size: number;
  extracted?: boolean | undefined;
};
export type UnarchiveSelectionResponse = {
  cancelled?: boolean | undefined;
  items?: UnarchiveSelectionItem[] | undefined;
};
export const decodeUnarchiveSelectionResponse: RuntimeDecoder<UnarchiveSelectionResponse> = value => {
  const context = 'Unarchive selection',
    record = objectValue(value, context);
  return {
    cancelled: optionalBoolean(record, 'cancelled', context),
    items:
      record.items === undefined
        ? undefined
        : listValue(record.items, context, '$.items', 10001, (item, path) => {
            const entry = objectValue(item, context, path);
            return {
              path: stringValue(entry.path, context, `${path}.path`),
              filename: stringValue(entry.filename, context, `${path}.filename`, 500),
              folder: stringValue(entry.folder, context, `${path}.folder`),
              size: numberValue(entry.size, context, `${path}.size`),
              ...(entry.extracted === true ? {extracted: true} : {})
            };
          })
  };
};

// evidence-exists: PortableWorkspaceStatus.EvidenceExists sends {exists:false} or {exists:true, size, lastModifiedUnixMs}.
export const decodeEvidenceExistsResponse: RuntimeDecoder<{exists: boolean}> = value => {
  const context = 'Archived evidence verification',
    record = objectValue(value, context);
  return {exists: booleanValue(record.exists, context, '$.exists')};
};

// restore-active: PortableStorage.RestoreActiveEvidence (ActiveRecoveryResult / ActiveRecoveryError entries). A row has
// queued when the file moves only at Commit (PortableRestoreActiveQueue.cs).
export type ActiveEvidenceRecoveryResponse = {
  restored: {
    userId: string;
    kind: string;
    filename: string;
    source: string;
    path: string;
    alreadyActive?: boolean | undefined;
    queued?: boolean | undefined;
  }[];
  errors: {userId: string; filename: string; message: string}[];
  checked: number;
};
export const decodeActiveEvidenceRecoveryResponse: RuntimeDecoder<ActiveEvidenceRecoveryResponse> = value => {
  const context = 'Active evidence recovery',
    record = objectValue(value, context);
  return {
    restored: listValue(record.restored, context, '$.restored', 100000, (item, path) => {
      const entry = objectValue(item, context, path);
      return {
        userId: stringValue(entry.userId, context, `${path}.userId`, 200),
        kind: stringValue(entry.kind, context, `${path}.kind`, 100),
        filename: stringValue(entry.filename, context, `${path}.filename`, 500),
        source: stringValue(entry.source, context, `${path}.source`),
        path: stringValue(entry.path, context, `${path}.path`),
        alreadyActive: optionalBoolean(entry, 'alreadyActive', context),
        ...(entry.queued === undefined ? {} : {queued: optionalBoolean(entry, 'queued', context)})
      };
    }),
    // One item can add an error per unreadable Archive candidate plus its own failure.
    errors: listValue(record.errors, context, '$.errors', unboundedItems, (item, path) => {
      const entry = objectValue(item, context, path);
      return {
        userId: stringValue(entry.userId, context, `${path}.userId`, 200),
        filename: stringValue(entry.filename, context, `${path}.filename`, 500),
        message: stringValue(entry.message, context, `${path}.message`, 2000)
      };
    }),
    checked: numberValue(record.checked, context, '$.checked', 0, 100000)
  };
};

// rework-retention, and the retention part of sync-pipeline: PortableStorage.ProcessReworkRetention.
export type ReworkRetentionResponse = {
  moved: {source: string; archived: string; bucket: string; evidenceDate: string}[];
  compressed: {source: string; compressed: string}[];
  deleted: {source: string; sha256: string; reason: string; auditRecorded?: boolean | undefined}[];
  preserved: {source: string; sha256: string; reason: string; auditRecorded?: boolean | undefined}[];
  errors: {path: string; message: string}[];
  scanned: number;
  skippedSaar: number;
  current: number;
  undated: number;
  dailyFullSweep?: boolean | undefined;
  unchangedSkipped?: number | undefined;
};
function retentionRecord(context: string) {
  return (item: unknown, path: string) => {
    const entry = objectValue(item, context, path);
    return {
      source: stringValue(entry.source, context, `${path}.source`),
      sha256: stringValue(entry.sha256, context, `${path}.sha256`, 64),
      reason: stringValue(entry.reason, context, `${path}.reason`, 2000),
      auditRecorded: optionalBoolean(entry, 'auditRecorded', context)
    };
  };
}
export const decodeReworkRetentionResponse: RuntimeDecoder<ReworkRetentionResponse> = (value, at = '$') => {
  const context = 'Archive preflight',
    record = objectValue(value, context, at);
  return {
    moved: listValue(record.moved, context, `${at}.moved`, unboundedItems, (item, path) => {
      const entry = objectValue(item, context, path);
      return {
        source: stringValue(entry.source, context, `${path}.source`),
        archived: stringValue(entry.archived, context, `${path}.archived`),
        bucket: stringValue(entry.bucket, context, `${path}.bucket`, 200),
        evidenceDate: stringValue(entry.evidenceDate, context, `${path}.evidenceDate`, 100),
        ...(entry.queued === undefined ? {} : {queued: optionalBoolean(entry, 'queued', context)})
      };
    }),
    compressed: listValue(record.compressed, context, `${at}.compressed`, unboundedItems, (item, path) => {
      const entry = objectValue(item, context, path);
      return {
        source: stringValue(entry.source, context, `${path}.source`),
        compressed: stringValue(entry.compressed, context, `${path}.compressed`)
      };
    }),
    deleted: listValue(record.deleted, context, `${at}.deleted`, unboundedItems, retentionRecord(context)),
    preserved: listValue(record.preserved, context, `${at}.preserved`, unboundedItems, retentionRecord(context)),
    errors: listValue(record.errors, context, `${at}.errors`, unboundedItems, (item, path) => {
      const entry = objectValue(item, context, path);
      return {
        path: stringValue(entry.path, context, `${path}.path`),
        message: stringValue(entry.message, context, `${path}.message`, 2000)
      };
    }),
    scanned: numberValue(record.scanned, context, `${at}.scanned`),
    skippedSaar: numberValue(record.skippedSaar, context, `${at}.skippedSaar`),
    current: numberValue(record.current, context, `${at}.current`),
    undated: numberValue(record.undated, context, `${at}.undated`),
    dailyFullSweep: optionalBoolean(record, 'dailyFullSweep', context),
    unchangedSkipped: optionalNumber(record, 'unchangedSkipped', context)
  };
};

// sync-pipeline: PortableStorage.RunSyncPipeline sends {retention, scan, diagnostics}. The scan is decoded later by
// unpackPortableScan; diagnostics are only logged.
export type SyncPipelineResponse = {
  retention: ReworkRetentionResponse;
  scan: unknown;
  diagnostics?: Record<string, unknown> | undefined;
};
export const decodeSyncPipelineResponse: RuntimeDecoder<SyncPipelineResponse> = value => {
  const context = 'Sync pipeline',
    record = objectValue(value, context);
  return {
    retention: decodeReworkRetentionResponse(record.retention, '$.retention'),
    scan: record.scan,
    diagnostics:
      record.diagnostics === undefined ? undefined : objectValue(record.diagnostics, context, '$.diagnostics')
  };
};

// report: PortableStorage.StoreReport sends {filename, saved, sha256}.
export type ComplianceReportReceipt = {filename: string; saved: string; sha256: string};
export const decodeComplianceReportReceipt: RuntimeDecoder<ComplianceReportReceipt> = value => {
  const context = 'Report storage',
    record = objectValue(value, context),
    hash = stringValue(record.sha256, context, '$.sha256', 64);
  if (!sha256(hash)) throw new RuntimeDecodeError(context, '$.sha256', 'a SHA-256 hash');
  return {
    filename: stringValue(record.filename, context, '$.filename', 500),
    saved: stringValue(record.saved, context, '$.saved', 100),
    sha256: hash
  };
};

// locations: PortableStorage.ListEvidenceLocations. Names and paths of recorded evidence come from the records, so
// they are accepted as any text; the app cleans them itself.
export type EvidenceLocationItem = {
  name: string;
  path: string;
  size?: number | undefined;
  lastModifiedUnixMs?: number | undefined;
  error?: string | undefined;
};
export type EvidenceLocationsResponse = {
  items?: EvidenceLocationItem[] | undefined;
  skippedZips?: number | undefined;
  skippedArchives?: number | undefined;
};
export const decodeEvidenceLocationsResponse: RuntimeDecoder<EvidenceLocationsResponse> = value => {
  const context = 'Evidence locations',
    record = objectValue(value, context);
  return {
    items:
      record.items === undefined
        ? undefined
        : listValue(record.items, context, '$.items', 100000, (item, path) => {
            const entry = objectValue(item, context, path);
            return {
              name: textValue(entry.name, context, `${path}.name`),
              path: textValue(entry.path, context, `${path}.path`, 65535),
              size: entry.size === undefined ? undefined : numberValue(entry.size, context, `${path}.size`),
              // File times before 1970 give a negative value.
              lastModifiedUnixMs:
                entry.lastModifiedUnixMs === undefined
                  ? undefined
                  : numberValue(
                      entry.lastModifiedUnixMs,
                      context,
                      `${path}.lastModifiedUnixMs`,
                      Number.MIN_SAFE_INTEGER
                    ),
              error: entry.error === undefined ? undefined : textValue(entry.error, context, `${path}.error`)
            };
          }),
    skippedZips: optionalNumber(record, 'skippedZips', context),
    skippedArchives: optionalNumber(record, 'skippedArchives', context)
  };
};

// backups: PortableStorage.ListBackups sends an array of {filename, created, systemName, userCount, valid:true} or
// {filename, valid:false, error}.
export type RestoreCandidateResponse = {
  filename: string;
  created?: string | undefined;
  systemName?: string | undefined;
  userCount?: number | undefined;
  valid: boolean;
  error?: string | undefined;
};
export const decodeRestoreCandidates: RuntimeDecoder<RestoreCandidateResponse[]> = value => {
  const context = 'Backup listing';
  return listValue(value, context, '$', 1000, (item, path) => {
    const entry = objectValue(item, context, path);
    return {
      filename: stringValue(entry.filename, context, `${path}.filename`, 500),
      created: entry.created === undefined ? undefined : textValue(entry.created, context, `${path}.created`, 100),
      systemName:
        entry.systemName === undefined ? undefined : textValue(entry.systemName, context, `${path}.systemName`),
      userCount: entry.userCount === undefined ? undefined : numberValue(entry.userCount, context, `${path}.userCount`),
      valid: booleanValue(entry.valid, context, `${path}.valid`),
      error: entry.error === undefined ? undefined : textValue(entry.error, context, `${path}.error`, 2000)
    };
  });
};

// restore-drill: PortableStorage.RestoreDrill.
export type RestoreDrillResponse = {
  healthy: boolean;
  filename: string;
  created: string;
  systemName: string;
  userCount: number;
  contentHash: string;
  testedAtUtc: string;
  nonDestructive: true;
};
export const decodeRestoreDrillResponse: RuntimeDecoder<RestoreDrillResponse> = value => {
  const context = 'Restore drill',
    record = objectValue(value, context);
  if (!booleanValue(record.nonDestructive, context, '$.nonDestructive'))
    throw new RuntimeDecodeError(context, '$.nonDestructive', 'a non-destructive drill');
  return {
    healthy: booleanValue(record.healthy, context, '$.healthy'),
    filename: stringValue(record.filename, context, '$.filename', 500),
    created: textValue(record.created, context, '$.created', 100),
    systemName: textValue(record.systemName, context, '$.systemName'),
    userCount: numberValue(record.userCount, context, '$.userCount'),
    contentHash: textValue(record.contentHash, context, '$.contentHash', 200),
    testedAtUtc: stringValue(record.testedAtUtc, context, '$.testedAtUtc', 100),
    nonDestructive: true
  };
};

// audit-view: PortableStorage.ReadAuditLogs. First and last timestamps are null when the log has no entries.
export type AuditViewEntry = {
  version: 1;
  sequence: number;
  timestampUtc: string;
  actor: string;
  action: string;
  previousHash: string;
  entryHash: string;
};
/**
 * An audit line kept on this computer until a Commit writes it to the audit log. timestampUtc is when it was kept; actor
 * is "" for a line about a file move, which gets the operator who commits.
 */
export type WaitingAuditLine = {timestampUtc: string; actor: string; action: string};
export type AuditViewResponse = {
  healthy: boolean;
  entries: number;
  files: number;
  legacyFiles: number;
  firstTimestamp?: string | null | undefined;
  lastTimestamp?: string | null | undefined;
  headHash: string;
  recent: AuditViewEntry[];
  /** How many lines wait for Commit on this computer; -1 when the launcher could not read them. */
  waitingCount?: number | undefined;
  /** The newest of them, newest first. */
  waiting?: WaitingAuditLine[] | undefined;
};
export const decodeAuditViewResponse: RuntimeDecoder<AuditViewResponse> = value => {
  const context = 'Audit log view',
    record = objectValue(value, context);
  return {
    healthy: booleanValue(record.healthy, context, '$.healthy'),
    entries: numberValue(record.entries, context, '$.entries'),
    files: numberValue(record.files, context, '$.files'),
    legacyFiles: numberValue(record.legacyFiles, context, '$.legacyFiles'),
    // ReadAuditLogs sends null for an empty log. Kept as null (not undefined) so the audit-anchor receipt built from
    // this view serializes exactly as it did before decoding was added.
    firstTimestamp: nullableOptionalString(record, 'firstTimestamp', context, 100),
    lastTimestamp: nullableOptionalString(record, 'lastTimestamp', context, 100),
    headHash: stringValue(record.headHash, context, '$.headHash', 64),
    recent: listValue(record.recent, context, '$.recent', 1000, (item, path) => {
      const entry = objectValue(item, context, path);
      numberValue(entry.version, context, `${path}.version`, 1, 1);
      return {
        version: 1,
        sequence: numberValue(entry.sequence, context, `${path}.sequence`, 1),
        timestampUtc: stringValue(entry.timestampUtc, context, `${path}.timestampUtc`, 100),
        actor: textValue(entry.actor, context, `${path}.actor`, 8192),
        action: textValue(entry.action, context, `${path}.action`, 8192),
        previousHash: stringValue(entry.previousHash, context, `${path}.previousHash`, 64),
        entryHash: stringValue(entry.entryHash, context, `${path}.entryHash`, 64)
      };
    }),
    ...(record.waitingCount === undefined
      ? {}
      : {
          waitingCount: numberValue(record.waitingCount, context, '$.waitingCount', -1),
          waiting: listValue(record.waiting, context, '$.waiting', 200, (item, path) => {
            const line = objectValue(item, context, path);
            return {
              timestampUtc: stringValue(line.timestampUtc, context, `${path}.timestampUtc`, 100),
              actor: textValue(line.actor, context, `${path}.actor`, 8192),
              action: textValue(line.action, context, `${path}.action`, 8192)
            };
          })
        })
  };
};

// state-commit: PortableStorage.SaveSystemState (the protected local copy) sends {saved, backup, unchanged, ...}.
export type StateCommitResponse = {saved: string; backup?: string | undefined; unchanged?: boolean | undefined};
export const decodeStateCommitResponse: RuntimeDecoder<StateCommitResponse> = value => {
  const context = 'Records save',
    record = objectValue(value, context);
  return {
    saved: stringValue(record.saved, context, '$.saved', 100),
    backup: optionalString(record, 'backup', context, 100),
    unchanged: optionalBoolean(record, 'unchanged', context)
  };
};

// /api/operator-profile (POST): OperatorProfile.Save returns SessionUserJson {user, fullName, actor, profileRequired}.
export type OperatorProfileResponse = {user: string; fullName: string; actor: string};
export const decodeOperatorProfileResponse: RuntimeDecoder<OperatorProfileResponse> = value => {
  const context = 'Operator profile',
    record = objectValue(value, context);
  return {
    user: stringValue(record.user, context, '$.user', 1000),
    fullName: stringValue(record.fullName, context, '$.fullName', 1000),
    actor: stringValue(record.actor, context, '$.actor', 2100)
  };
};

// /api/session-user: OperatorProfile.SessionUserJson.
export type SessionUserResponse = {user?: string | undefined; fullName?: string | undefined};
export const decodeSessionUserResponse: RuntimeDecoder<SessionUserResponse> = value => {
  const context = 'Session user',
    record = objectValue(value, context);
  return {
    user: optionalString(record, 'user', context, 1000),
    fullName: optionalString(record, 'fullName', context, 1000)
  };
};

// /api/control: Program.ControlJson. Only the shutdown fields are read here; see decodeLauncherControlResponse.
export type LauncherShutdownControl = {shutdownRequested?: boolean | undefined; reason?: string | undefined};
export const decodeLauncherShutdownControl: RuntimeDecoder<LauncherShutdownControl> = value => {
  const context = 'Launcher shutdown control',
    record = objectValue(value, context);
  return {
    shutdownRequested: optionalBoolean(record, 'shutdownRequested', context),
    reason: optionalString(record, 'reason', context, 1000)
  };
};

// error-report: PortableStorage.StoreErrorReport sends {saved, localFallback}.
export const decodeErrorReportReceipt: RuntimeDecoder<{saved?: string | undefined}> = value => {
  const context = 'Error report',
    record = objectValue(value, context);
  return {saved: optionalString(record, 'saved', context)};
};

// sync-job (GET): PortableSyncJob.ReadSyncJob sends {checkpoint: null} or {checkpoint: {...}}; the checkpoint itself is
// decoded by decodeSyncJobCheckpoint.
export const decodeSyncJobEnvelope: RuntimeDecoder<{checkpoint?: unknown}> = value => {
  const context = 'Sync checkpoint',
    record = objectValue(value, context);
  return {checkpoint: record.checkpoint};
};
