/** A launcher request that normally answers within a second is worth recording once it takes this long. */
export const slowLauncherRequestMs = 10_000;
/** The same step is recorded at most once in this period, so a slow shared folder does not fill the error report. */
export const slowLauncherRequestRepeatMs = 10 * 60 * 1000;

// Steps that answer quickly on a healthy PC. Sync, Session Commit, file storage and other work that can take minutes
// are left out, and so is writing the error report itself.
const quickSteps = new Set([
  'lease-acquire',
  'lease-renew',
  'lease-release',
  'state-commit',
  'audit-batch',
  'organizations',
  'operators',
  'sync-job',
  'last-results',
  'last-logon',
  'workspace-status',
  'workspace-progress',
  'operation-status'
]);

/** True for a launcher step that normally answers within a second. */
export const isQuickLauncherStep = (stage: string) => quickSteps.has(stage);

/** A quick step that takes this long, finished or still waiting, shows the slow-response notice. */
export const slowNoticeMs = 5_000;
/** The notice clears once no quick step has been slow for this long. */
export const slowNoticeClearMs = 60_000;

/**
 * Whether to show the slow-response notice: a quick step finished slowly within the last minute, or one has been
 * waiting for five seconds or more right now.
 */
export function launcherRespondingSlowly(lastSlowAt: number | undefined, waitingSince: readonly number[], now: number) {
  return (
    (lastSlowAt !== undefined && now - lastSlowAt < slowNoticeClearMs) ||
    waitingSince.some(started => now - started >= slowNoticeMs)
  );
}

/**
 * The error-report text for a quick launcher step that took `elapsedMs`, or undefined when there is nothing to record.
 * `alreadyRunning` lists the launcher steps this page had in progress when the slow one started.
 */
export function slowLauncherRequestNote(
  stage: string,
  elapsedMs: number,
  alreadyRunning: readonly string[],
  outcome: 'completed' | 'failed'
) {
  if (!quickSteps.has(stage) || elapsedMs < slowLauncherRequestMs) return;
  const seconds = (elapsedMs / 1000).toFixed(1),
    running = alreadyRunning.length
      ? `Launcher steps already in progress from this window when it started: ${alreadyRunning.slice(0, 10).join(', ')}${alreadyRunning.length > 10 ? `, and ${alreadyRunning.length - 10} more` : ''}.`
      : 'No other launcher steps were in progress from this window when it started.';
  return `The ${stage.replaceAll('-', ' ')} step ${outcome === 'completed' ? 'finished' : 'failed'} after ${seconds} seconds; it normally takes under a second. ${running} This entry is a diagnostic record, not a failure.`;
}
