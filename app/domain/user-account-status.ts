/**
 * Manifest v14: a user whose account is being created through an open SAAR request. Such a person is a real
 * user record (so documents can be filed on it) with `disabled: false` and `accountStatus: 'inProgress'`.
 * Close Out of that request ends In Progress (the request lifecycle lands later); a disabled record never keeps it.
 */
export type UserAccountStatus = 'inProgress';
export const inProgressAccountStatus: UserAccountStatus = 'inProgress';

/** Optional `disabled` so partial records (Reconciliation, Renamer) can ask too; a missing value means not disabled. */
type AccountStateFields = {disabled?: boolean | undefined; accountStatus?: UserAccountStatus | undefined};

/** The one test every consumer uses: the record is In Progress, and therefore not disabled. */
export function isInProgressUser(user: AccountStateFields): boolean {
  return user.accountStatus === inProgressAccountStatus && !user.disabled;
}

/**
 * The stored `accountStatus` for an untrusted record: `'inProgress'` only for an enabled record. Any other value,
 * and the field on a disabled record, gives `undefined`, so the decoder drops it instead of refusing the file.
 */
export function decodeAccountStatus(value: unknown, disabled: unknown): UserAccountStatus | undefined {
  return value === inProgressAccountStatus && disabled === false ? inProgressAccountStatus : undefined;
}

/**
 * Every `disabled: true` write goes through here, so a disabled record never carries `accountStatus`.
 * Returns a copy; the input is not changed.
 */
export function disableUserPatch<T extends AccountStateFields>(user: T): T {
  const next = {...user, disabled: true};
  delete next.accountStatus;
  return next;
}

/** The account state words shown beside a record (directory, CSV exports, Sync and Reconciliation review). */
export type AccountStateLabel = 'Active' | 'Disabled' | 'In Progress';

/** "Disabled", "In Progress" or "Active" for a record. */
export function accountStateLabel(user: AccountStateFields): AccountStateLabel {
  return user.disabled ? 'Disabled' : isInProgressUser(user) ? 'In Progress' : 'Active';
}

/** The tooltip for an In Progress tag; "SAAR In Progress" already names the folder of request copies. */
export const inProgressAccountTitle = 'Account in progress (open SAAR request)';
