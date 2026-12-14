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

/** The launcher check-in answers from memory without touching the network share; taking this long means the PC is busy. */
export const pcSlowMs = 2_000;

export type SlowSource = 'pc' | 'share' | 'both';
export type SlowSample = {at: number; ms: number};

/**
 * What is slow right now, from the last minute of measurements, or undefined when nothing is.
 * - `pcDelays`: how long launcher check-ins took (PC only).
 * - `slowSteps`: quick launcher steps that finished after five seconds or more (PC and network share).
 * - `waitingSince`: start times of quick launcher steps still waiting.
 * Nothing is reported unless a quick step is slow, so a brief pause in the page itself never shows the notice. The
 * step counts against the network share only by the time it took beyond the PC's own delay.
 */
export function slowLauncherSource(
  pcDelays: readonly SlowSample[],
  slowSteps: readonly SlowSample[],
  waitingSince: readonly number[],
  now: number
): SlowSource | undefined {
  const recent = (sample: SlowSample) => now - sample.at < slowNoticeClearMs,
    pcDelay = Math.max(0, ...pcDelays.filter(recent).map(sample => sample.ms)),
    stepMs = Math.max(
      0,
      ...slowSteps.filter(recent).map(sample => sample.ms),
      ...waitingSince.map(started => now - started)
    ),
    pc = pcDelay >= pcSlowMs,
    share = stepMs - pcDelay >= slowNoticeMs;
  if (stepMs < slowNoticeMs) return;
  return pc && share ? 'both' : pc ? 'pc' : 'share';
}

/** The notice's heading and advice for each source. */
export const slowSourceNotice: Readonly<Record<SlowSource, {title: string; detail: string}>> = {
  pc: {
    title: 'This PC is responding slowly',
    detail:
      'Windows is busy, so saves and other changes may take longer than usual. Wait for each one to finish instead of trying it again. This can happen for a few minutes after Windows restarts or while other programs start.'
  },
  share: {
    title: 'The network share is responding slowly',
    detail:
      'Reading from and saving to the network share is taking longer than usual. Wait for each change to finish instead of trying it again. If this continues, check the network connection.'
  },
  both: {
    title: 'This PC and the network share are both responding slowly',
    detail:
      'Windows is busy and the network share is answering slowly, so saves and other changes may take much longer than usual. Wait for each one to finish instead of trying it again.'
  }
};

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
