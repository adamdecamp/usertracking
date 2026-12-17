import {
  booleanValue,
  numberValue,
  objectValue,
  optionalBoolean,
  optionalNumber,
  optionalString,
  stringArrayValue,
  stringValue,
  type RuntimeDecoder
} from '../infrastructure/runtime-decoders.ts';
import type {PublishResponse} from '../infrastructure/portable-contracts.ts';

/**
 * Background Commit (BG-3), the page's side. When the launcher offers it (workspace-status answers backgroundCommit
 * true, which needs the launcher's internal switch, off in this release), Commit Session and Log Off run the queued
 * moves, POST commit-start with the same {database, csv} request workspace-publish takes, poll commit-status, and on
 * completion reload the local copy from disk. Otherwise they commit in the foreground as before.
 */

/** How Commit Session and Log Off use the background path. */
export type BackgroundCommitRequest = {
  /** Commit Session takes Full Access back after the job; Log Off does not. */
  keepSession: boolean;
  /** Runs just before commit-start: Log Off writes its audit line here, while the launcher still accepts it. */
  beforeHandOff?: (() => Promise<void>) | undefined;
};

export type CommitStartResponse = {jobId: string; handedOff: boolean};
export const decodeCommitStartResponse: RuntimeDecoder<CommitStartResponse> = value => {
  const context = 'Background Commit start',
    record = objectValue(value, context),
    jobId = stringValue(record.jobId, context, '$.jobId', 64);
  if (!/^[A-Za-z0-9-]+$/.test(jobId)) throw new Error(`${context} returned an invalid job id.`);
  return {jobId, handedOff: booleanValue(record.handedOff, context, '$.handedOff')};
};

export type CommitJobOutcome =
  'none' | 'running' | 'paused' | 'completed' | 'stopped' | 'needs-reconciliation' | 'failed' | 'unreadable';
const outcomes = new Set<string>([
  'none',
  'running',
  'paused',
  'completed',
  'stopped',
  'needs-reconciliation',
  'failed',
  'unreadable'
]);
const isOutcome = (value: string): value is CommitJobOutcome => outcomes.has(value);

export type CommitJobStatus = {
  enabled: boolean;
  active: boolean;
  jobId: string;
  handedOff: boolean;
  phase: string;
  outcome: CommitJobOutcome;
  error: string;
  nextRetryUtc: string;
  progressPhase: string;
  processed: number;
  total: number;
  publishedFiles: number;
  completedFiles: number;
  warnings: string[];
  finalManifestSha256: string;
  summary: Pick<
    PublishResponse,
    'saved' | 'backup' | 'noChanges' | 'unchanged' | 'evidenceFastPath' | 'publishedReports' | 'publishedErrorReports'
  >;
};
export const decodeCommitJobStatus: RuntimeDecoder<CommitJobStatus> = value => {
  const context = 'Background Commit status',
    record = objectValue(value, context),
    outcome = stringValue(record.outcome, context, '$.outcome', 40),
    summary = objectValue(record.summary, context, '$.summary'),
    finalManifestSha256 = stringValue(record.finalManifestSha256, context, '$.finalManifestSha256', 64);
  if (!isOutcome(outcome)) throw new Error(`${context} returned an unknown outcome.`);
  if (finalManifestSha256 && !/^[a-f0-9]{64}$/i.test(finalManifestSha256))
    throw new Error(`${context} returned an invalid manifest hash.`);
  return {
    enabled: booleanValue(record.enabled, context, '$.enabled'),
    active: booleanValue(record.active, context, '$.active'),
    jobId: stringValue(record.jobId, context, '$.jobId', 64),
    handedOff: booleanValue(record.handedOff, context, '$.handedOff'),
    phase: stringValue(record.phase, context, '$.phase', 40),
    outcome,
    error: stringValue(record.error, context, '$.error', 5000),
    nextRetryUtc: stringValue(record.nextRetryUtc, context, '$.nextRetryUtc', 64),
    progressPhase: stringValue(record.progressPhase, context, '$.progressPhase', 100),
    processed: numberValue(record.processed, context, '$.processed', 0, 10_000_000),
    total: numberValue(record.total, context, '$.total', 0, 10_000_000),
    publishedFiles: numberValue(record.publishedFiles, context, '$.publishedFiles', 0, 10_000_000),
    completedFiles: numberValue(record.completedFiles, context, '$.completedFiles', 0, 10_000_000),
    warnings: stringArrayValue(record.warnings, context, '$.warnings', 200, 300),
    finalManifestSha256,
    summary: {
      saved: optionalString(summary, 'saved', context, 50) ?? '',
      backup: optionalString(summary, 'backup', context, 50),
      noChanges: optionalBoolean(summary, 'noChanges', context),
      unchanged: optionalBoolean(summary, 'unchanged', context),
      evidenceFastPath: optionalBoolean(summary, 'evidenceFastPath', context),
      publishedReports: optionalNumber(summary, 'publishedReports', context, 0, 10_000_000),
      publishedErrorReports: optionalNumber(summary, 'publishedErrorReports', context, 0, 10_000_000)
    }
  };
};

/** The phases the status panel shows (Part 3 of the plan). */
export type CommitPanelPhase =
  'Checking' | 'Applying Queued File Moves' | 'Preparing Evidence' | 'Committing' | 'Verifying' | 'Finishing';

/** The panel phase for a status: the job's own step, refined by the live publication progress while it publishes. */
export function commitPanelPhase(status: Pick<CommitJobStatus, 'phase' | 'progressPhase'>): CommitPanelPhase {
  if (status.phase === 'queued-moves') return 'Applying Queued File Moves';
  if (status.phase === 'audit' || status.phase === 'marker-clear-pending' || status.phase === 'completed')
    return 'Finishing';
  if (status.phase !== 'publish' && status.phase !== 'paused') return 'Checking';
  return status.progressPhase === 'evidence-copy'
    ? 'Committing'
    : status.progressPhase === 'evidence-verified' || status.progressPhase === 'manifest-committed'
      ? 'Verifying'
      : status.progressPhase === 'local-completion'
        ? 'Finishing'
        : 'Preparing Evidence';
}

/** The panel's detail line. */
export function commitPanelDetail(status: CommitJobStatus) {
  if (status.outcome === 'paused')
    return `Commit paused: ${status.error || 'waiting to retry'}${status.nextRetryUtc ? ` Next try at ${new Date(status.nextRetryUtc).toLocaleTimeString()}.` : ''} R.A.P.T.O.R. retries on its own; you may close this window.`;
  return status.total
    ? `Publishing in the background: ${status.processed} of ${status.total} files. You may close this window; R.A.P.T.O.R. keeps publishing from the system tray.`
    : 'Publishing in the background. You may close this window; R.A.P.T.O.R. keeps publishing from the system tray.';
}

/** True when the job for jobId has ended: completed, or stopped for good and needing the operator. */
export const commitJobEnded = (status: CommitJobStatus, jobId: string) =>
  status.jobId === jobId && !status.active && status.outcome !== 'running' && status.outcome !== 'paused';

/** The error a job that ended without completing gives the page. */
export class BackgroundCommitFailedError extends Error {
  constructor(status: CommitJobStatus) {
    super(
      status.outcome === 'needs-reconciliation'
        ? `The records in the system folder changed while this Commit waited, so it stopped before writing them. Your changes are kept in the local copy; reconnect in Full Access to reconcile them, then Commit again. ${status.error}`.trim()
        : `The background Commit stopped (${status.outcome}). Your changes are kept in the local copy. ${status.error}`.trim()
    );
    this.name = 'BackgroundCommitFailedError';
  }
}

/**
 * Polls commit-status until the job ends and returns its last status. A status read that fails is retried on the
 * next tick: the job runs on in the launcher whatever happens to a single read.
 */
export async function pollCommitJob(
  jobId: string,
  read: () => Promise<CommitJobStatus>,
  options: {onStatus?: (status: CommitJobStatus) => void; delay: (ms: number) => Promise<void>; intervalMs?: number}
): Promise<CommitJobStatus> {
  for (;;) {
    let status: CommitJobStatus | undefined;
    try {
      status = await read();
    } catch (error) {
      if (error instanceof Error && error.name === 'AbortError') throw error;
    }
    if (status) {
      if (status.jobId !== jobId) throw new Error('The launcher is reporting a different background Commit.');
      options.onStatus?.(status);
      if (commitJobEnded(status, jobId)) return status;
    }
    await options.delay(options.intervalMs ?? 1500);
  }
}

/** The PublishResponse the Commit summary and the COMMIT audit line read, from a completed job's status. */
export function completedCommitResponse(status: CommitJobStatus): PublishResponse {
  if (status.outcome !== 'completed') throw new BackgroundCommitFailedError(status);
  return {
    ...status.summary,
    publishedFiles: status.publishedFiles,
    completedFiles: status.completedFiles,
    completionErrors: status.warnings,
    manifestSha256: status.finalManifestSha256
  };
}
