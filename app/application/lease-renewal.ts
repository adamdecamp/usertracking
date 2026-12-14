/**
 * How recently a lease renewal must have succeeded for a save to skip renewing again first. The page renews every
 * minute in the background; the window allows for one late renewal.
 */
export const recentLeaseRenewalMs = 90_000;

/**
 * True when the lease was renewed recently enough that the save need not renew it again. The Windows launcher still
 * checks the lease before every save, so a lease lost since then is refused there.
 */
export function leaseRenewedRecently(renewedAtMs: number | undefined, nowMs: number, windowMs = recentLeaseRenewalMs) {
  return renewedAtMs !== undefined && nowMs >= renewedAtMs && nowMs - renewedAtMs < windowMs;
}
