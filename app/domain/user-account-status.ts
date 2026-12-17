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
 * True for an enabled record whose account exists: not disabled and not In Progress. Group, automated and all-users
 * mail, organization notices, the Organization Status File and the organization CSVs reach only these users.
 */
export function hasActiveAccount(user: AccountStateFields): boolean {
  return !user.disabled && !isInProgressUser(user);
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

const accountStateOrder: readonly AccountStateLabel[] = ['Active', 'In Progress', 'Disabled'];

/** The account states among these records, in the order Active, In Progress, Disabled, each once. */
export function accountStatesOf(users: readonly AccountStateFields[]): AccountStateLabel[] {
  const present = new Set(users.map(accountStateLabel));
  return accountStateOrder.filter(state => present.has(state));
}

/** True when the records mix an enabled state (Active or In Progress) with Disabled. */
export function mixesEnabledAndDisabled(users: readonly AccountStateFields[]): boolean {
  const states = accountStatesOf(users);
  return states.length > 1 && states.includes('Disabled');
}

/** "A and B" with "both" in front, or "A, B and C". */
function stateList(words: readonly string[]): string {
  return words.length === 2
    ? `both ${words.join(' and ')}`
    : `${words.slice(0, -1).join(', ')}${words.length > 1 ? ' and ' : ''}${words.slice(-1).join('')}`;
}

/** "both Active and Disabled", or "Active, In Progress and Disabled" when all three states are present. */
export function accountStatesText(users: readonly AccountStateFields[]): string {
  return stateList(accountStatesOf(users));
}

/** "both an Active and a Disabled", or "an Active, an In Progress and a Disabled", before "user record". */
export function accountStatesWithArticles(users: readonly AccountStateFields[]): string {
  return stateList(accountStatesOf(users).map(state => `${state === 'Disabled' ? 'a' : 'an'} ${state}`));
}

/** The tooltip for an In Progress tag; "SAAR In Progress" already names the folder of request copies. */
export const inProgressAccountTitle = 'Account in progress (open SAAR request)';
