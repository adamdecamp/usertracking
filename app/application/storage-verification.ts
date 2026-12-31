import {
  leaseAcquireStages,
  type LeaseAcquireTimes,
  type StorageVerificationResponse
} from '../infrastructure/portable-contracts.ts';
import type {StorageHealth} from '../tracker-workflow-types.ts';
import {auditEntryLimit} from './audit-entry.ts';

export function verificationSessionNotice(result: StorageVerificationResponse) {
  return [
    result.workspaceRebased
      ? 'This computer’s protected changes that did not conflict were combined with the latest records in the system folder before Full Access opened.'
      : '',
    result.workspaceResumed && !result.workspaceRebased
      ? `The protected local copy from the last Full Access session was resumed${result.deferred ? '' : ' after verification'}.`
      : '',
    result.backupRecoveryWarning ?? ''
  ]
    .filter(Boolean)
    .join(' ');
}

const secondsNumber = (milliseconds: number) => (Math.max(0, milliseconds) / 1000).toFixed(1);
const seconds = (milliseconds: number) => `${secondsNumber(milliseconds)} s`;

// Each stage of taking Full Access: its words on the storage status line, and in the shorter audit form.
const lockStageWords: Record<(typeof leaseAcquireStages)[number], readonly [string, string]> = {
  preparation: ['local preparation', 'preparation'],
  open: ['opening the lock', 'open'],
  marker: ['Commit marker', 'marker'],
  readRecord: ['reading the lock record', 'read'],
  write: ['writing', 'write'],
  replace: ['replacing', 'replace'],
  readBack: ['reading back', 'read back'],
  tidyUp: ['tidying up', 'tidy up'],
  lockDetails: ['lock details', 'details']
};

// How the launcher put the new lock record in place, in full. A move finds no record there; the others replace one.
const lockRecordWords = {
  rename: 'put in place by rename',
  replace: 'put in place by Windows file replace',
  move: 'put in place by move, as there was no record'
} as const;

/**
 * The tries, the way that put the lock record in place in the end, and the Windows error of a rename that failed before
 * it. A launcher that copied says so even when a later try finished another way.
 */
function lockRecordWay({writeAttempt, placedBy, copyFallback, renameError}: LeaseAcquireTimes) {
  const way = placedBy && placedBy !== 'copy' ? lockRecordWords[placedBy] : '';
  return [
    writeAttempt ? `written on attempt ${writeAttempt}` : '',
    copyFallback ? 'copy fallback used' : '',
    way && (copyFallback ? `then ${way}` : way),
    renameError ? `rename failed with Windows error ${renameError}` : ''
  ];
}

/**
 * The same for the audit line, from the fullest words to none, each with the fewest stages that must be named beside
 * them. The words give way before the three longest stages do, and the error of a failed rename gives way last.
 */
function lockRecordAuditWays({writeAttempt, placedBy, copyFallback, renameError}: LeaseAcquireTimes) {
  const way = placedBy && placedBy !== 'copy' ? placedBy : '',
    by = way && `by ${way}`,
    tries = writeAttempt ? `try ${writeAttempt}` : '',
    error = renameError ? `rename err ${renameError}` : '',
    most = error || (copyFallback ? 'copy' : by);
  return [
    {
      words: [
        writeAttempt ? `attempt ${writeAttempt}` : '',
        copyFallback ? 'copy fallback' : '',
        copyFallback && by ? `then ${by}` : by,
        renameError ? `rename error ${renameError}` : ''
      ],
      named: 3
    },
    {words: [tries, copyFallback ? (way ? `copy then ${way}` : 'copy') : by, error], named: 3},
    // "copy+replace" says that there was a further try, so the number of tries can go.
    {words: copyFallback && way ? [`copy+${way}`, error] : [tries, copyFallback ? 'copy' : by, error], named: 3},
    {words: [most], named: 3},
    {words: [most], named: 1},
    {words: [], named: 1}
  ];
}

/**
 * The launcher's stages of taking Full Access as " (...)", or nothing when it did not send them. Without room every
 * stage is named in full. With room, the most characters it may take, the short words are used and the shortest stages
 * are added up as "rest" until it fits, so the stages that took the time are always named; the words on how the record
 * was put in place are shortened, and left out, as that needs. When not even the longest stage fits, nothing is said.
 */
function lockStageTimes(times: LeaseAcquireTimes, room?: number) {
  const stages = times.stageMilliseconds;
  if (!stages) return '';
  if (room === undefined)
    return ` (${[
      ...leaseAcquireStages.map(key => `${lockStageWords[key][0]} ${seconds(stages[key])}`),
      ...lockRecordWay(times).filter(Boolean)
    ].join('; ')})`;
  const shortestFirst = [...leaseAcquireStages].sort((a, b) => stages[a] - stages[b]);
  for (const {words, named} of lockRecordAuditWays(times))
    for (let added = 0; added <= leaseAcquireStages.length - named; added++) {
      const rest = shortestFirst.slice(0, added),
        text = ` (${[
          ...leaseAcquireStages
            .filter(key => !rest.includes(key))
            .map(key => `${lockStageWords[key][1]} ${secondsNumber(stages[key])}`),
          ...(added ? [`rest ${secondsNumber(rest.reduce((total, key) => total + stages[key], 0))}`] : []),
          ...words.filter(Boolean)
        ].join(', ')})`;
      if (text.length <= room) return text;
    }
  return '';
}

/**
 * The start-up waits as one phrase, for the session-start audit line and the storage status line, for example
 * "taking Full Access 2.1 s; system folder check 171.0 s (records 40.2 s; audit log 95.0 s, complete history; backup
 * 30.4 s; local copy 3.0 s)".
 *
 * - taking Full Access: from asking for Full Access until it was given, as the page saw it. A question about taking
 *   over a waiting Commit, and the operator's answer, are inside this total, but in none of its parts.
 * - Its parts are the launcher's own stages of the request that took the lock (PortableLeaseTimes.cs says what each
 *   one holds). They do not add up to the total, which also has the transfer, the waits between two tries of writing
 *   the lock record, and this computer's own records of the mapping and the request. They are left out when the
 *   launcher sent none: an earlier launcher, a folder opened through the browser, or Full Access already held. That
 *   includes a request the page sent again because the first got no answer in time: the total then has every try.
 * - system folder check: the whole check request as the page saw it, with any wait for the launcher and the answer's
 *   transfer.
 * - The parts are the launcher's own stages. "complete history" means every audit file was read; "file sizes and
 *   times" means the audit files were compared with this Windows user's last complete check and not read. "added
 *   entries" means only the entries added since this computer's last check were read. After a fast start (deferred) the
 *   backup is left out: the launcher checks it later, in the background.
 */
export function startupCheckTimes(
  fullAccessMs: number | undefined,
  checkMs: number | undefined,
  result: Pick<StorageVerificationResponse, 'auditVerification' | 'stageMilliseconds'> & {
    deferred?: boolean | undefined;
  },
  lock: LeaseAcquireTimes = {},
  limit?: number
) {
  const stages = result.stageMilliseconds,
    auditKind =
      result.auditVerification === 'full-chain'
        ? ', complete history'
        : result.auditVerification === 'verified-checkpoint'
          ? ', file sizes and times'
          : result.auditVerification === 'new-lines'
            ? ', added entries'
            : '',
    parts = stages
      ? `records ${seconds(stages.records)}; audit log ${seconds(stages.audit)}${auditKind}${result.deferred ? '' : `; backup ${seconds(stages.backup)}`}; local copy ${seconds(stages.localCopy)}`
      : '',
    check =
      checkMs === undefined
        ? parts && `system folder check: ${parts}`
        : `system folder check ${seconds(checkMs)}${parts && ` (${parts})`}`;
  if (fullAccessMs === undefined) return check;
  const total = `taking Full Access ${seconds(fullAccessMs)}`,
    end = check && `; ${check}`;
  return total + lockStageTimes(lock, limit === undefined ? undefined : limit - total.length - end.length) + end;
}

type OpenedCheck = Pick<StorageVerificationResponse, 'deferred' | 'manifestSha256' | 'auditEntries'>;

// What a fast start has checked and what it left to the launcher's background run, for the audit log.
const fastStart = (result: OpenedCheck) =>
  `lock held; records checksum ${result.manifestSha256} and audit entries to ${result.auditEntries} checked; records ` +
  'sections, backup and audit history checks running';

// The words of the session-start audit line before its times.
const sessionStart = (result: OpenedCheck) =>
  `FULL ACCESS SESSION START: ${result.deferred ? fastStart(result) : `startup health verified; manifest SHA-256 ${result.manifestSha256}`}; selected saved folder mapping restored`;

/** The audit line of Switch to Full Access. */
export const switchedToFullAccess = (result: OpenedCheck) =>
  `ACCESS MODE SWITCH: Read-Only Access changed to Full Access${result.deferred ? `; ${fastStart(result)}` : ' after integrity verification and exclusive editor-lease acquisition'}`;

/** What a complete check adds to its health line: the first check of older records, and what it recovered from. */
export const checkNotes = (
  result: Pick<StorageVerificationResponse, 'checksumInitialized' | 'backupRecoveryWarning'>
) =>
  `${result.checksumInitialized ? ' First check recorded for these older records.' : ''}${result.backupRecoveryWarning ? ` ${result.backupRecoveryWarning}` : ''}`;

/**
 * The health line when Full Access opens. After a fast start the operator sees the line about the checks that are not
 * finished (storage-health.ts) in its place, and no backup has been checked yet. The times are then in the audit line.
 */
export const openedHealth = (
  result: Pick<
    StorageVerificationResponse,
    'deferred' | 'saved' | 'backup' | 'filename' | 'auditEntries' | 'checksumInitialized' | 'backupRecoveryWarning'
  >,
  note = ''
): StorageHealth => ({
  status: 'healthy',
  lastSaved: result.saved,
  lastBackup: result.backup,
  message: result.deferred
    ? ''
    : `Records, backup ${result.filename} and ${result.auditEntries} audit-log entries checked at start-up.${checkNotes(result)}${note}`
});

export const quickOpenText = 'Checking the lock, the records checksum and new audit-log entries…',
  quickOpenSlowText =
    'Still checking. A first start on this computer, or changes made from another computer, take longer.';

/** Says what the check that opens Full Access is doing while it runs, and after 10 seconds why it can take longer. */
export async function withQuickOpenText<T>(show: (message: string) => void, check: Promise<T>, slowAfterMs = 10_000) {
  show(quickOpenText);
  const timer = setTimeout(() => show(quickOpenSlowText), slowAfterMs);
  try {
    return await check;
  } finally {
    clearTimeout(timer);
  }
}

const auditLead = '; STARTUP CHECK TIMES: ';

/**
 * Measures the two start-up waits and words them: `sessionStart` is the session-start audit line with the times at its
 * end, and `statusNote` ends the storage status line. The times are left out when nothing was measured. The audit line
 * stays one audit entry, because a second one would count as an action of the session in the next logon notice, so it
 * has room for the short words of the parts of taking Full Access only; the status line has them in full.
 */
export function startupCheckTimer(now: () => number = () => performance.now()) {
  let fullAccessMs: number | undefined, checkMs: number | undefined, lock: LeaseAcquireTimes | undefined;
  const timed = async <T>(work: Promise<T>, record: (milliseconds: number) => void) => {
    const started = now(),
      value = await work;
    record(now() - started);
    return value;
  };
  const text = (result: Parameters<typeof startupCheckTimes>[2], limit?: number) =>
    startupCheckTimes(fullAccessMs, checkMs, result, lock, limit);
  return {
    fullAccess: async <T extends LeaseAcquireTimes>(work: Promise<T>) => {
      const lease = await timed(work, milliseconds => (fullAccessMs = milliseconds));
      lock = lease;
      return lease;
    },
    check: <T>(work: Promise<T>) => timed(work, milliseconds => (checkMs = milliseconds)),
    sessionStart: (result: Parameters<typeof startupCheckTimes>[2] & OpenedCheck) => {
      const line = sessionStart(result),
        times = text(result, auditEntryLimit - line.length - auditLead.length);
      return line + (times && auditLead + times);
    },
    statusNote: (result: Parameters<typeof startupCheckTimes>[2]) => {
      const times = text(result);
      return times && ` Start-up times: ${times}.`;
    }
  };
}
