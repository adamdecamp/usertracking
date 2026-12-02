export const syncJobVersion = 1 as const;
export type SyncJobStage =
  | 'Starting'
  | 'ArchivePreflight'
  | 'Discovery'
  | 'Normalization'
  | 'ReviewReady'
  | 'Applying'
  | 'Completed'
  | 'Failed'
  | 'Cancelled';
export type SyncJobCheckpoint = {
  version: typeof syncJobVersion;
  systemId: string;
  runId: string;
  mode: string;
  scope: string;
  stage: SyncJobStage;
  startedAtUtc: string;
  updatedAtUtc: string;
  processed: number;
  total: number;
  message: string;
  recoverable: boolean;
};

export function createSyncJob(
  systemId: string,
  mode: string,
  scope: string,
  runId = crypto.randomUUID(),
  now = new Date().toISOString()
): SyncJobCheckpoint {
  return {
    version: syncJobVersion,
    systemId,
    runId,
    mode,
    scope,
    stage: 'Starting',
    startedAtUtc: now,
    updatedAtUtc: now,
    processed: 0,
    total: 0,
    message: 'Sync started.',
    recoverable: true
  };
}
export function advanceSyncJob(
  job: SyncJobCheckpoint,
  stage: SyncJobStage,
  message: string,
  processed = job.processed,
  total = job.total,
  now = new Date().toISOString()
): SyncJobCheckpoint {
  return {
    ...job,
    stage,
    message: message
      .replace(/[\r\n\0]+/g, ' ')
      .trim()
      .slice(0, 1000),
    processed: Math.max(0, Math.min(1000000, processed)),
    total: Math.max(0, Math.min(1000000, total)),
    updatedAtUtc: now,
    recoverable: !['Completed'].includes(stage)
  };
}
export function syncStageForProgress(
  current: SyncJobStage,
  progress: {state: 'running' | 'complete' | 'error'; phase: string},
  reviewPending: boolean
): SyncJobStage {
  if (progress.state === 'error') return 'Failed';
  if (/stopped/i.test(progress.phase)) return 'Cancelled';
  if (/archive preflight/i.test(progress.phase)) return 'ArchivePreflight';
  if (/discovering|validating files/i.test(progress.phase)) return 'Discovery';
  if (/normaliz|renamer|nonstandard/i.test(progress.phase)) return 'Normalization';
  if (/applying|verifying updated|saving verified|clean up/i.test(progress.phase)) return 'Applying';
  if (progress.state === 'complete') return reviewPending ? 'ReviewReady' : 'Completed';
  return current;
}
export function decodeSyncJobCheckpoint(value: unknown): SyncJobCheckpoint | null {
  if (value === null) return null;
  if (!value || typeof value !== 'object' || Array.isArray(value)) throw new Error('The Sync checkpoint is invalid.');
  const v = value as Partial<SyncJobCheckpoint>,
    stages: SyncJobStage[] = [
      'Starting',
      'ArchivePreflight',
      'Discovery',
      'Normalization',
      'ReviewReady',
      'Applying',
      'Completed',
      'Failed',
      'Cancelled'
    ];
  if (
    v.version !== syncJobVersion ||
    typeof v.systemId !== 'string' ||
    v.systemId.length > 100 ||
    typeof v.runId !== 'string' ||
    !/^[0-9a-f-]{36}$/i.test(v.runId) ||
    typeof v.mode !== 'string' ||
    v.mode.length > 100 ||
    typeof v.scope !== 'string' ||
    v.scope.length > 200 ||
    !stages.includes(v.stage as SyncJobStage) ||
    typeof v.startedAtUtc !== 'string' ||
    Number.isNaN(Date.parse(v.startedAtUtc)) ||
    typeof v.updatedAtUtc !== 'string' ||
    Number.isNaN(Date.parse(v.updatedAtUtc)) ||
    !Number.isInteger(v.processed) ||
    v.processed! < 0 ||
    v.processed! > 1000000 ||
    !Number.isInteger(v.total) ||
    v.total! < 0 ||
    v.total! > 1000000 ||
    typeof v.message !== 'string' ||
    v.message.length > 1000 ||
    typeof v.recoverable !== 'boolean'
  )
    throw new Error('The Sync checkpoint is invalid.');
  return v as SyncJobCheckpoint;
}
