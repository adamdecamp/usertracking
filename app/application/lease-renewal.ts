import {
  PortableRequestTimeoutError,
  PortableStorageBusyError,
  SessionLeaseLostError
} from '../portable-request-utils.ts';

/**
 * How recently a lease renewal must have succeeded for a save to skip renewing again first. The page renews every
 * minute in the background; the window allows for one late renewal.
 */
export const recentLeaseRenewalMs = 90_000;

/**
 * True when the lease was renewed recently enough that the save need not renew it again. The Windows launcher still
 * checks before every save that it holds the lease, so a lease it released since then is refused there; a save to
 * the system folder, Commit Session included, also checks the shared Full Access record.
 */
export function leaseRenewedRecently(renewedAtMs: number | undefined, nowMs: number, windowMs = recentLeaseRenewalMs) {
  return renewedAtMs !== undefined && nowMs >= renewedAtMs && nowMs - renewedAtMs < windowMs;
}

/**
 * How long after the last confirmed lease (the start of the last lease request the launcher accepted) a renewal that
 * timed out or found the launcher busy may go on failing before the page ends Full Access. The launcher drops a lease
 * 3 minutes after it last renewed it, once no storage request is running (ExpireLeases in portable-launcher/Program.cs).
 * The launcher renewed it no earlier than the start of that request, so the page stops claiming Full Access before the
 * launcher can drop it: a timer ends Full Access when the grace period runs out after a failure, and the next renewal
 * starts within a minute and fails within its retry budget (about 86 seconds), which together stay inside it.
 */
export const leaseRenewGraceMs = 150_000;

/** True when the grace period after the last confirmed lease has run out, or there is no confirmed lease. */
export function leaseRenewGraceExpired(confirmedAtMs: number | undefined, nowMs: number, graceMs = leaseRenewGraceMs) {
  return confirmedAtMs === undefined || !(nowMs >= confirmedAtMs && nowMs - confirmedAtMs < graceMs);
}

/** How long until the grace period after the last confirmed lease runs out; 0 when it already has. */
export function leaseRenewGraceRemainingMs(
  confirmedAtMs: number | undefined,
  nowMs: number,
  graceMs = leaseRenewGraceMs
) {
  return confirmedAtMs === undefined || leaseRenewGraceExpired(confirmedAtMs, nowMs, graceMs)
    ? 0
    : confirmedAtMs + graceMs - nowMs;
}

/**
 * True when a failed lease renewal must end Full Access now. A renewal that timed out or found the launcher busy is
 * retried on the next tick until the grace period after the last confirmed lease runs out. Any other failure,
 * including a lost lease, ends it at once. The launcher checks the lease before every save, so this never decides
 * who may write.
 */
export function leaseRenewalFailureBlocks(
  error: unknown,
  confirmedAtMs: number | undefined,
  nowMs: number,
  graceMs = leaseRenewGraceMs
) {
  if (error instanceof SessionLeaseLostError) return true;
  if (!(error instanceof PortableRequestTimeoutError) && !(error instanceof PortableStorageBusyError)) return true;
  return leaseRenewGraceExpired(confirmedAtMs, nowMs, graceMs);
}

/**
 * True when the launcher accepted a lease (a later renewal, a renewal before a save, or a reconnect) after the last
 * confirmed lease a failed renewal was measured from. That failure then no longer ends Full Access.
 */
export function leaseRenewFailureSuperseded(
  failureConfirmedAtMs: number | undefined,
  confirmedAtMs: number | undefined
) {
  return confirmedAtMs !== undefined && (failureConfirmedAtMs === undefined || confirmedAtMs > failureConfirmedAtMs);
}
