import type {UserRecord} from '../domain/tracker-models.ts';
import {saarRequestWaitingOn, type SaarRequest} from '../domain/saar-requests.ts';
import {saarStageLabels} from '../domain/saar-stages.ts';
import {isInProgressUser} from '../domain/user-account-status.ts';
import {statusFor} from '../user-status-utils.ts';

/**
 * Manifest v14 In Progress users in the core views (User Directory, dashboard, exports). An In Progress user's SAAR
 * is the open request itself, so until a Current SAAR is filed it reads "In Progress", never "Missing".
 */

/** True when the user is In Progress and has no Current SAAR yet: the SAAR shows as In Progress, not Missing. */
export function saarInProgressFor(user: UserRecord, asOf: Date): boolean {
  return isInProgressUser(user) && statusFor(user, 'SAAR', asOf) !== 'Current';
}

/**
 * Who each In Progress user's open request waits on, by user id, in words for the SAAR cell ("waiting on
 * Supervisor / Sponsor", "ready to close out"). Only open requests that name a user are listed.
 */
export function inProgressSaarWaitingOn(requests: readonly SaarRequest[]): ReadonlyMap<string, string> {
  const waiting = new Map<string, string>();
  for (const request of requests) {
    if (request.status !== 'open' || !request.userId) continue;
    const text = saarRequestWaitingOn(request, stage => `Waiting on ${saarStageLabels[stage]}`);
    waiting.set(request.userId, text.charAt(0).toLowerCase() + text.slice(1));
  }
  return waiting;
}

/** The SAAR cell text for an In Progress user with no Current SAAR, for example "In Progress – waiting on ISSO". */
export function inProgressSaarText(waitingOn: string | undefined): string {
  return waitingOn ? `In Progress – ${waitingOn}` : 'In Progress';
}
