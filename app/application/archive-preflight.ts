import {errorAuditAction} from '../error-utils.ts';
import type {ReworkRetentionResult} from '../evidence-storage.ts';
import type {ActiveEvidenceRecovery} from '../tracker-workflow-types.ts';

/**
 * What a Sync says of the files its Archive preflight moved (portable-launcher/PortableRetentionQueue.cs). The launcher
 * marks a row `queued` when nothing in the system folder changed (local-first PR 9g): the file moves there at Commit, or
 * the PDF of a REWORK ZIP was extracted into the local copy. Every other row is a move or an extraction that was made.
 */
export type PreflightMove = ReworkRetentionResult['moved'][number];

const unacceptedFormat = 'Unaccepted File Format',
  extraction = 'Rework Extraction',
  nameOf = (path: string) => path.split(/[\\/]/).pop();

/** A move on the system folder that waits for Commit. */
const waits = (item: PreflightMove) => !!item.queued && item.bucket !== extraction;

function moveLine(item: PreflightMove) {
  const action = item.bucket === unacceptedFormat ? 'UNACCEPTED FILE FORMAT' : 'ARCHIVE PREFLIGHT';
  if (item.queued && item.bucket === extraction)
    return `${action}: PDF of ${item.source} extracted to ${item.archived} in the local copy; the ZIP was not changed`;
  return `${action}: ${item.source} ${item.queued ? `queued to move to ${item.archived} at Commit` : `moved to ${item.archived}`}; evidence date ${item.evidenceDate}; destination ${item.bucket}${
    !item.queued || nameOf(item.source) === nameOf(item.archived) ? '; filename preserved' : ''
  }`;
}

/**
 * Gives the lines of an Archive preflight to `append`. The launcher's answer decides which wait for Commit: only those of
 * rows that left the system folder as it was. The others are given with `atOnce`.
 */
export async function writePreflightAudits(
  retention: ReworkRetentionResult,
  append: (lines: string[], atOnce: boolean) => Promise<void>
) {
  const kept = retention.moved.filter(item => item.queued).map(moveLine),
    now = [
      ...retention.moved.filter(item => !item.queued).map(moveLine),
      ...(retention.compressed ?? []).map(
        item =>
          `ARCHIVE COMPRESSION: ${item.source} converted to verified one-PDF ZIP ${item.compressed}; source PDF removed after ZIP verification`
      ),
      ...(retention.preserved ?? [])
        .filter(item => !item.auditRecorded)
        .map(
          item =>
            `PRESERVE OPERATOR-MARKED INCOMPLETE EVIDENCE: ${item.source}; SHA-256 ${item.sha256}; reason ${item.reason}`
        ),
      ...retention.errors.map(item => errorAuditAction(`Archive preflight failed for ${item.path}.`, item.message))
    ];
  if (kept.length) await append(kept, false);
  if (now.length) await append(now, true);
}

/** The Rejected Files rows of a Sync review for files in a format that is not accepted. */
export const unacceptedFormatRejections = (moved: readonly PreflightMove[]) =>
  moved
    .filter(item => item.bucket === unacceptedFormat)
    .map(item => ({
      filename: nameOf(item.source) ?? item.source,
      path: item.archived,
      reason: `Unaccepted File Format: only PDF evidence or a ZIP containing exactly one PDF is accepted. ${
        item.queued
          ? `The next Commit renames the file to ${nameOf(item.archived)} in its organization folder.`
          : 'The file was renamed with REWORK_ in its organization folder.'
      }`
    }));

const files = (count: number) => `${count} administrative or misplaced file${count === 1 ? '' : 's'}`;

/** For the Sync summary; empty when the Archive preflight moved nothing. */
export function preflightSummary(moved: readonly PreflightMove[]) {
  const queued = moved.filter(waits).length,
    extracted = moved.filter(item => item.queued).length - queued,
    made = moved.length - queued - extracted;
  return [
    made ? ` Archive check moved ${files(made)}.` : '',
    queued ? ` Archive check queued ${files(queued)} to move at Commit.` : '',
    made + queued ? ' File age alone did not remove any evidence.' : '',
    extracted
      ? extracted === 1
        ? ' The PDF of 1 REWORK ZIP file was extracted into the local copy; the next Daily Sync lists it.'
        : ` The PDFs of ${extracted} REWORK ZIP files were extracted into the local copy; the next Daily Sync lists them.`
      : ''
  ].join('');
}

/** The moves of a run that Commit makes, as `syncRunMoves` takes them. */
export const preflightQueuedMoves = (moved: readonly PreflightMove[]) =>
  moved.filter(waits).map(item => ({from: item.source, to: item.archived}));

/**
 * The files that Archive recovery of a Full Rescan put back, or queued to go back at Commit (local-first PR 9h,
 * portable-launcher/PortableRestoreActiveQueue.cs). A file that was at its place already did not move.
 */
const putBack = (recovery: ActiveEvidenceRecovery) => recovery.restored.filter(item => !item.alreadyActive);

/** Gives the lines of Archive recovery to `append`, as `writePreflightAudits` does. */
export async function writeRecoveryAudits(
  recovery: ActiveEvidenceRecovery,
  append: (lines: string[], atOnce: boolean) => Promise<void>
) {
  const line = (item: ActiveEvidenceRecovery['restored'][number]) =>
      `RESTORE ACTIVE ASSOCIATED EVIDENCE: ${item.source} ${
        item.queued
          ? `queued to move to ${item.path} at Commit, once the records name it there`
          : `moved to ${item.path}`
      }; user ${item.userId}; artifact ${item.kind}; recorded association retained`,
    moved = putBack(recovery),
    kept = moved.filter(item => item.queued).map(line),
    now = [
      ...moved.filter(item => !item.queued).map(line),
      ...recovery.errors.map(item =>
        errorAuditAction(`Active associated evidence recovery failed for ${item.filename}.`, item.message)
      )
    ];
  if (kept.length) await append(kept, false);
  if (now.length) await append(now, true);
}

/** The moves back from the Archive that Commit makes, as `syncRunMoves` takes them. */
export const recoveryQueuedMoves = (recovery: ActiveEvidenceRecovery) =>
  putBack(recovery)
    .filter(item => item.queued)
    .map(item => ({from: item.source, to: item.path}));
