import type {LeaseAcquireResponse, PendingPublication} from '../infrastructure/portable-contracts.ts';

/**
 * Background Commit, BG-5, the page's side of the shared "Commit pending" marker (PortableCommitJobMarker.cs). While a
 * background Commit has not finished, the launcher refuses Full Access to every other session and says who is
 * publishing, from which computer, and how long ago the job last showed activity. Read-Only sessions see the same in a
 * banner. A Full Access operator may take over with a typed reason and a second confirmation that names the computer
 * and the last activity (D5, option a); the launcher audits it and leaves a notice for the original operator. A marker
 * with no activity for 7 days is stale and does not block: the launcher clears it the same way, audited, and the page
 * tells the operator whose pending Commit they took over.
 */

/** Marker value the launcher accepts as the take-over of a marker it could not read. */
export const unreadablePendingPublicationJob = 'unreadable';
/** The shortest take-over reason the launcher accepts. */
export const takeOverReasonMinimum = 5;

/** "3 days", "1 hour", "12 minutes": whole units, at least one minute. */
export function activityAge(seconds: number) {
  const unit = (count: number, name: string) => `${count} ${name}${count === 1 ? '' : 's'}`;
  if (seconds >= 86_400) return unit(Math.floor(seconds / 86_400), 'day');
  if (seconds >= 3_600) return unit(Math.floor(seconds / 3_600), 'hour');
  return unit(Math.max(1, Math.floor(seconds / 60)), 'minute');
}

const localTime = (value: string) => {
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? value : parsed.toLocaleString();
};

/** The marker's age now, from the launcher's age when it answered plus the time since. */
export function currentAgeSeconds(marker: PendingPublication, readAtMs: number, nowMs: number) {
  return marker.heartbeatAgeSeconds + Math.max(0, Math.floor((nowMs - readAtMs) / 1000));
}

/**
 * The Read-Only banner line. Read-Only shows the records in the system folder: the last ones committed (a pending
 * Commit changes them only when it writes its records file, last). The marker stays while the job waits to retry,
 * while R.A.P.T.O.R. on that computer is closed, and until its clear succeeds, so the wording says only that the
 * Commit has not finished, plus "paused" when the marker says so (the job paused, or stopped at Exit).
 */
export function pendingPublicationBanner(marker: PendingPublication, ageSeconds = marker.heartbeatAgeSeconds) {
  return `Commit pending: ${marker.actor} on ${marker.computer} has a Commit to this system that has not finished (started ${localTime(marker.startedUtc)}, last activity ${activityAge(ageSeconds)} ago).${marker.phase === 'paused' ? ' It is paused.' : ''} You are seeing the last committed records.${marker.stale ? ' With no activity for 7 days it counts as stale, so the next Full Access sign-in takes over.' : ''}`;
}

/** Told after a Full Access sign-in that took over a stale pending Commit (no activity for 7 days) without asking. */
export function staleTakeOverNotice(marker: PendingPublication) {
  if (!marker.readable)
    return `A Commit pending record in the system folder that could not be read had not changed for ${activityAge(marker.heartbeatAgeSeconds)}, so this Full Access sign-in took over. The take-over is recorded in the audit log.`;
  return `${marker.actor} on ${marker.computer} had a Commit to this system that had not finished and showed no activity for ${activityAge(marker.heartbeatAgeSeconds)}, so this Full Access sign-in took over. Unless its records were already committed, their Commit stops the next time it runs and their Recovery Center says so; their changes stay in the local copy on their computer. The take-over is recorded in the audit log.`;
}

/** Why Full Access was refused, for a refusal caused by the marker. */
export function pendingPublicationRefusal(marker: PendingPublication) {
  if (!marker.readable)
    return 'Full Access is unavailable: the Commit pending record in the system folder could not be read. Try again in a moment.';
  return `Full Access is unavailable: ${marker.actor} on ${marker.computer} has a Commit in progress (started ${localTime(marker.startedUtc)}, last activity ${activityAge(marker.heartbeatAgeSeconds)} ago). Open Read-Only, or try again later.`;
}

/** The second confirmation's lines: the computer and the last activity, and what the take-over does. */
export function takeOverConfirmation(marker: PendingPublication) {
  return {
    title: 'Take Over the Pending Commit?',
    summary: marker.readable
      ? `${marker.actor} on ${marker.computer} has not finished publishing changes to this system. Its last activity was ${activityAge(marker.heartbeatAgeSeconds)} ago.`
      : 'The Commit pending record in the system folder could not be read, so who is publishing is unknown.',
    items: [
      marker.readable ? `Computer: ${marker.computer}` : 'Computer: unknown',
      marker.readable ? `Last activity: ${activityAge(marker.heartbeatAgeSeconds)} ago` : 'Last activity: unknown',
      'Unless its records were already committed, their pending Commit stops the next time it runs; their changes stay in the local copy on their computer.',
      'The take-over and your reason are recorded in the audit log; when their Commit stops, their Recovery Center says who took over and why.'
    ],
    confirmLabel: 'Take Over',
    danger: true
  };
}

/** The job value the launcher expects for a take-over of this marker. */
export const takeOverJob = (marker: PendingPublication) =>
  marker.readable ? marker.jobId : unreadablePendingPublicationJob;

/**
 * After a refused lease: when a background Commit's marker refused it, asks for a reason, then for the second
 * confirmation, then sends the take-over. Any other refusal, a cancelled step, or a reason that is too short returns
 * the first answer unchanged.
 */
export async function takeOverAfterRefusal(
  first: LeaseAcquireResponse,
  steps: {
    reason: (marker: PendingPublication) => Promise<string | null>;
    confirm: (request: ReturnType<typeof takeOverConfirmation>) => Promise<boolean>;
    send: (job: string, reason: string) => Promise<LeaseAcquireResponse>;
  }
): Promise<LeaseAcquireResponse> {
  const marker = first.pendingPublication;
  if (first.acquired || !marker) return first;
  const reason = (await steps.reason(marker))?.trim() ?? '';
  if (reason.length < takeOverReasonMinimum) return first;
  if (!(await steps.confirm(takeOverConfirmation(marker)))) return first;
  return steps.send(takeOverJob(marker), reason);
}
