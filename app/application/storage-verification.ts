import type {StorageVerificationResponse} from '../infrastructure/portable-contracts.ts';

export function verificationSessionNotice(result: StorageVerificationResponse) {
  return [
    result.workspaceRebased
      ? 'This computer’s protected changes that did not conflict were combined with the latest records in the system folder before Full Access opened.'
      : '',
    result.workspaceResumed && !result.workspaceRebased
      ? 'The protected local copy from the last Full Access session was resumed after verification.'
      : '',
    result.backupRecoveryWarning ?? ''
  ]
    .filter(Boolean)
    .join(' ');
}

const seconds = (milliseconds: number) => `${(Math.max(0, milliseconds) / 1000).toFixed(1)} s`;

/**
 * The start-up waits as one phrase, for the session-start audit line and the storage status line, for example
 * "taking Full Access 2.1 s; system folder check 171.0 s (records 40.2 s; audit log 95.0 s, complete history; backup
 * 30.4 s; local copy 3.0 s)".
 *
 * - taking Full Access: from asking for Full Access until it was given, as the page saw it. A question about taking
 *   over a waiting Commit, and the operator's answer, are inside it.
 * - system folder check: the whole check request as the page saw it, with any wait for the launcher and the answer's
 *   transfer.
 * - The parts are the launcher's own stages. "complete history" means every audit file was read; "file sizes and
 *   times" means the audit files were compared with this Windows user's last complete check and not read.
 */
export function startupCheckTimes(
  fullAccessMs: number | undefined,
  checkMs: number | undefined,
  result: Pick<StorageVerificationResponse, 'auditVerification' | 'stageMilliseconds'>
) {
  const stages = result.stageMilliseconds,
    auditKind =
      result.auditVerification === 'full-chain'
        ? ', complete history'
        : result.auditVerification === 'verified-checkpoint'
          ? ', file sizes and times'
          : '',
    parts = stages
      ? `records ${seconds(stages.records)}; audit log ${seconds(stages.audit)}${auditKind}; backup ${seconds(stages.backup)}; local copy ${seconds(stages.localCopy)}`
      : '';
  return [
    fullAccessMs === undefined ? '' : `taking Full Access ${seconds(fullAccessMs)}`,
    checkMs === undefined
      ? parts && `system folder check: ${parts}`
      : `system folder check ${seconds(checkMs)}${parts && ` (${parts})`}`
  ]
    .filter(Boolean)
    .join('; ');
}

/**
 * Measures the two start-up waits and words them: `auditSuffix` ends the session-start audit line and `statusNote`
 * ends the storage status line. Both are empty when nothing was measured.
 */
export function startupCheckTimer(now: () => number = () => performance.now()) {
  let fullAccessMs: number | undefined, checkMs: number | undefined;
  const timed = async <T>(work: Promise<T>, record: (milliseconds: number) => void) => {
    const started = now(),
      value = await work;
    record(now() - started);
    return value;
  };
  const text = (result: Parameters<typeof startupCheckTimes>[2]) => startupCheckTimes(fullAccessMs, checkMs, result);
  return {
    fullAccess: <T>(work: Promise<T>) => timed(work, milliseconds => (fullAccessMs = milliseconds)),
    check: <T>(work: Promise<T>) => timed(work, milliseconds => (checkMs = milliseconds)),
    auditSuffix: (result: Parameters<typeof startupCheckTimes>[2]) => {
      const times = text(result);
      return times && `; STARTUP CHECK TIMES: ${times}`;
    },
    statusNote: (result: Parameters<typeof startupCheckTimes>[2]) => {
      const times = text(result);
      return times && ` Start-up times: ${times}.`;
    }
  };
}
