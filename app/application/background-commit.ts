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
import {StartChecksRefusedError} from '../portable-request-utils.ts';
import {movePhaseLabel, startChecksPhase, startChecksPhaseLabel} from './publication-progress.ts';

/**
 * Background Commit (BG-3), the page's side. When the launcher offers it (workspace-status answers backgroundCommit
 * true: its switch, the version gate and the Offline Files check allow it), Commit Session and Log Off record the queued
 * moves in the local copy (commit-preparation.ts, which every publish runs first), POST commit-start with the same
 * {database, csv} request workspace-publish takes, poll commit-status, and on completion reload the local copy from disk
 * (background-commit-start.ts). The job copies the moved files on the system folder inside its publish step, as the
 * foreground Commit does. Otherwise, or when the launcher marks commit-start as refused before any job existed, they
 * commit in the foreground as before.
 */

/** How Commit Session and Log Off use the background path. */
export type BackgroundCommitRequest = {
  /**
   * Commit Session asks the launcher (keep=1) to hand Full Access back to this session when the job completes, then
   * reloads the local copy; Log Off does neither, since the window closes.
   */
  keepSession: boolean;
  /** Runs just before commit-start: Log Off writes its audit line here, while the launcher still accepts it. */
  beforeHandOff?: (() => Promise<void>) | undefined;
  /** Runs once the launcher accepted commit-start (202): from here on the job, not this window, holds the Commit. */
  onHandedOff?: (() => void) | undefined;
  /**
   * Runs when the launcher marked commit-start as refused, with its reason: no job took the Commit, so it then runs in
   * the foreground in the same call. Log Off writes its audit line here.
   */
  onRefused?: ((reason: string) => Promise<void>) | undefined;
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
  /**
   * The records and the COMMIT line are in the system folder and this page has Full Access again, while the job still
   * writes the backup and the other copies (late-copies.ts). Absent, so false, in every other state.
   */
  editing: boolean;
  finalManifestSha256: string;
  summary: Pick<
    PublishResponse,
    | 'saved'
    | 'backup'
    | 'noChanges'
    | 'unchanged'
    | 'evidenceFastPath'
    | 'publishedReports'
    | 'publishedErrorReports'
    | 'heldMoves'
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
    editing: optionalBoolean(record, 'editing', context) ?? false,
    finalManifestSha256,
    summary: {
      saved: optionalString(summary, 'saved', context, 50) ?? '',
      backup: optionalString(summary, 'backup', context, 50),
      noChanges: optionalBoolean(summary, 'noChanges', context),
      unchanged: optionalBoolean(summary, 'unchanged', context),
      evidenceFastPath: optionalBoolean(summary, 'evidenceFastPath', context),
      publishedReports: optionalNumber(summary, 'publishedReports', context, 0, 10_000_000),
      publishedErrorReports: optionalNumber(summary, 'publishedErrorReports', context, 0, 10_000_000),
      heldMoves: optionalNumber(summary, 'heldMoves', context, 0, 10_000_000)
    }
  };
};

/** The phases the status panel shows (Part 3 of the plan). */
export type CommitPanelPhase =
  | 'Checking'
  | typeof startChecksPhaseLabel
  | 'Recording queued file moves'
  | 'Preparing Evidence'
  | 'Moving files on the system folder'
  | 'Committing'
  | 'Verifying'
  | 'Removing old copies'
  | 'Finishing';

/** The panel phase for a status: the job's own step, refined by the live publication progress while it publishes. */
export function commitPanelPhase(status: Pick<CommitJobStatus, 'phase' | 'progressPhase'>): CommitPanelPhase {
  // A job file an older release wrote may still be in queued-moves; this release never writes that phase.
  if (status.phase === 'queued-moves') return 'Recording queued file moves';
  if (status.phase === 'audit' || status.phase === 'marker-clear-pending' || status.phase === 'completed')
    return 'Finishing';
  if (status.phase !== 'publish' && status.phase !== 'paused') return 'Checking';
  if (status.progressPhase === startChecksPhase) return startChecksPhaseLabel;
  return status.progressPhase === 'move-copy' || status.progressPhase === 'move-retire'
    ? movePhaseLabel(status.progressPhase)
    : status.progressPhase === 'evidence-copy'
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
  if (status.phase === 'publish' && status.progressPhase === startChecksPhase)
    return 'Records and documents are copied to the system folder after the checks pass. You may close this window; R.A.P.T.O.R. keeps working from the system tray.';
  if (status.phase === 'marker-clear-pending')
    return 'The records are in the system folder. R.A.P.T.O.R. is finishing the Commit. You may close this window; R.A.P.T.O.R. keeps working from the system tray.';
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
 * The launcher stopped answering after it took the Commit: it may have finished and closed (Log Off), or stopped. The
 * job file stays on this computer, so an unfinished job resumes when R.A.P.T.O.R. starts again.
 */
export class CommitJobUnreachableError extends Error {
  constructor() {
    super(
      'R.A.P.T.O.R. stopped answering after it took the Commit, so this window cannot tell whether it finished. If it did not, it resumes the next time R.A.P.T.O.R. starts on this computer; your changes are kept in the local copy until then.'
    );
    this.name = 'CommitJobUnreachableError';
  }
}

/**
 * How Commit Session names an error: phase in the processing panel, context in the notice. A refusal because of the
 * start-up checks met the queued file moves before anything was published, so the whole queue is kept.
 */
export const commitFailureWords = (error: unknown) =>
  error instanceof StartChecksRefusedError
    ? {
        phase: 'Commit not started',
        context: 'Commit Session has not started. Your changes and the queued file moves are kept in the local copy.'
      }
    : {
        phase: 'Commit Failed',
        context:
          error instanceof CommitJobUnreachableError
            ? 'The Commit Session result is unknown.'
            : 'Commit Session failed.'
      };

/** Consecutive failed status reads after which polling gives up (about 30 seconds at the usual interval). */
export const commitStatusReadLimit = 20;

/**
 * Polls commit-status until the job ends and returns its last status. A status read that fails is retried on the
 * next tick, since the job runs on in the launcher whatever happens to a single read; after maxFailedReads failures in
 * a row it throws CommitJobUnreachableError. untilEditing: it returns as soon as the page may edit again too.
 */
export async function pollCommitJob(
  jobId: string,
  read: () => Promise<CommitJobStatus>,
  options: {
    onStatus?: (status: CommitJobStatus) => void;
    delay: (ms: number) => Promise<void>;
    intervalMs?: number;
    maxFailedReads?: number;
    untilEditing?: boolean;
  }
): Promise<CommitJobStatus> {
  let failedReads = 0;
  for (;;) {
    let status: CommitJobStatus | undefined;
    try {
      status = await read();
      failedReads = 0;
    } catch (error) {
      if (error instanceof Error && error.name === 'AbortError') throw error;
      failedReads += 1;
      if (failedReads >= (options.maxFailedReads ?? commitStatusReadLimit)) throw new CommitJobUnreachableError();
    }
    if (status) {
      if (status.jobId !== jobId) throw new Error('The launcher is reporting a different background Commit.');
      options.onStatus?.(status);
      if (commitJobEnded(status, jobId) || (options.untilEditing && status.editing)) return status;
    }
    await options.delay(options.intervalMs ?? 1500);
  }
}

/**
 * Follows the job for the page that selected the Commit. With loadRecords (Commit Session) it returns as soon as the
 * page may edit again, with editing true and the published records loaded. When they cannot be loaded then, the page
 * stays closed for saves and the job is followed to its end, as without early editing; editing is then false, and the
 * caller loads them.
 */
export async function followCommitJob(
  jobId: string,
  read: () => Promise<CommitJobStatus>,
  options: Omit<Parameters<typeof pollCommitJob>[2], 'untilEditing'>,
  loadRecords?: () => Promise<void>
): Promise<CommitJobStatus> {
  const status = await pollCommitJob(jobId, read, {...options, untilEditing: !!loadRecords});
  if (!loadRecords || !status.editing || commitJobEnded(status, jobId)) return {...status, editing: false};
  try {
    await loadRecords();
    return status;
  } catch {
    return {...(await pollCommitJob(jobId, read, options)), editing: false};
  }
}

/**
 * The PublishResponse the Commit summary reads, from a completed job's status (the job audits what it published).
 * auditOnly: only audit lines waited before the job. It completes only once they are in the audit log (AuditCommitJob),
 * so the answer says that they were written, as a foreground Commit's does.
 * The status of a job whose late copies still run (editing) counts as completed: its records are in the system folder.
 */
export function completedCommitResponse(status: CommitJobStatus, auditOnly = false): PublishResponse {
  if (status.outcome !== 'completed' && !status.editing) throw new BackgroundCommitFailedError(status);
  return {
    ...status.summary,
    publishedFiles: status.publishedFiles,
    completedFiles: status.completedFiles,
    completionErrors: status.warnings,
    manifestSha256: status.finalManifestSha256,
    waitingAudit: auditOnly && status.summary.noChanges ? 'written' : undefined
  };
}
