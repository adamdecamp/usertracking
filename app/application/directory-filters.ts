// The User Directory filters whose choices are fixed. Each list matches the options its <select> in DirectoryHeader.tsx
// renders (a test pins this) and is the allowed set a saved preference is checked against when it is restored.
// Organization, affiliation and privileged-type filters are not here: their choices come from the records, and
// page.tsx checks them against the loaded data.
import {artifactKinds} from '../filename-utils.ts';
import type {UserRecord} from '../domain/tracker-models.ts';
import {isInProgressUser} from '../domain/user-account-status.ts';
import {directoryStatusFor, requiredKinds, statusFor} from '../user-status-utils.ts';
import {saarInProgressFor} from './in-progress-users.ts';

// The default lists every enabled user: Active users and In Progress users (an account being created through an
// open SAAR request). A preference saved as the old "Active users" is no longer a choice, so it restores to this
// default, which lists the same people plus any In Progress user.
export const defaultAccountFilter = 'Active and In Progress';
// Active users without In Progress users: the people the dashboard's Due, Overdue and Missing figures count, so a
// figure's click lists exactly the users it counted. Named apart from the old "Active users" so that saved
// preference still restores to the default.
export const activeOnlyAccountFilter = 'Active users only';
export const accountFilters = [
  defaultAccountFilter,
  activeOnlyAccountFilter,
  'In Progress users',
  'Disabled users',
  'All users'
] as const;
export type AccountFilter = (typeof accountFilters)[number];

export const statusFilters = ['All statuses', 'Missing', 'Due Within 30 Days', 'Overdue', 'Current'] as const;
export type StatusFilter = (typeof statusFilters)[number];

export const roleFilters = ['All roles', 'General', 'Privileged'] as const;
export type RoleFilter = (typeof roleFilters)[number];

export const saarFilters = ['All SAAR statuses', 'SAAR missing', 'SAAR present', 'SAAR in progress'] as const;
export type SaarFilter = (typeof saarFilters)[number];

export const emailFilters = ['All email statuses', 'Official Email missing', 'Official Email present'] as const;
export type EmailFilter = (typeof emailFilters)[number];

export const artifactFilters = ['All artifacts', ...artifactKinds] as const;
export type ArtifactFilter = (typeof artifactFilters)[number];

/** True when the value is one of the listed choices, compared exactly. */
export function isOneOf<T extends string>(options: readonly T[], value: unknown): value is T {
  return typeof value === 'string' && options.some(option => option === value);
}

/** A saved choice when it is still one of the listed choices, otherwise the default. */
export function restoredFilter<T extends string>(options: readonly T[], stored: unknown, fallback: T): T {
  return isOneOf(options, stored) ? stored : fallback;
}

export type FixedDirectoryFilters = {
  accountFilter: AccountFilter;
  emailFilter: EmailFilter;
  saarFilter: SaarFilter;
  roleFilter: RoleFilter;
  statusFilter: StatusFilter;
  artifactFilter: ArtifactFilter;
};

export const defaultFixedDirectoryFilters: Readonly<FixedDirectoryFilters> = {
  accountFilter: defaultAccountFilter,
  emailFilter: 'All email statuses',
  saarFilter: 'All SAAR statuses',
  roleFilter: 'All roles',
  statusFilter: 'All statuses',
  artifactFilter: 'All artifacts'
};

/** The fixed filters from saved directory preferences (same keys as saved); a missing or unknown value falls back to its default. */
export function restoredFixedDirectoryFilters(saved: Readonly<Record<string, unknown>>): FixedDirectoryFilters {
  const fallback = defaultFixedDirectoryFilters;
  return {
    accountFilter: restoredFilter(accountFilters, saved.accountFilter, fallback.accountFilter),
    emailFilter: restoredFilter(emailFilters, saved.emailFilter, fallback.emailFilter),
    saarFilter: restoredFilter(saarFilters, saved.saarFilter, fallback.saarFilter),
    roleFilter: restoredFilter(roleFilters, saved.roleFilter, fallback.roleFilter),
    statusFilter: restoredFilter(statusFilters, saved.statusFilter, fallback.statusFilter),
    artifactFilter: restoredFilter(artifactFilters, saved.artifactFilter, fallback.artifactFilter)
  };
}

/**
 * The User Status filter: the default lists every user who is not disabled, In Progress users included; Active users
 * only leaves In Progress users out.
 */
export function matchesAccountFilter(user: UserRecord, filter: AccountFilter): boolean {
  if (filter === 'All users') return true;
  if (filter === 'Disabled users') return user.disabled;
  if (filter === 'In Progress users') return isInProgressUser(user);
  if (filter === activeOnlyAccountFilter) return !user.disabled && !isInProgressUser(user);
  return !user.disabled;
}

/** The SAAR Status filter. An In Progress user with no Current SAAR is "SAAR in progress", never "SAAR missing". */
export function matchesSaarFilter(user: UserRecord, filter: SaarFilter, asOf: Date): boolean {
  if (filter === 'All SAAR statuses') return true;
  const inProgress = saarInProgressFor(user, asOf);
  if (filter === 'SAAR in progress') return inProgress;
  const missing = statusFor(user, 'SAAR', asOf) === 'Missing';
  return !inProgress && (filter === 'SAAR missing' ? missing : !missing);
}

/**
 * The Document and Status filters together: the user needs the chosen document (any required one for All
 * documents), and one of those is in the chosen status. An In Progress user's SAAR without a Current SAAR is in no
 * status, so it never lists the user as Missing; their other documents count as usual.
 */
export function matchesDocumentStatusFilter(
  user: UserRecord,
  statusFilter: StatusFilter,
  artifactFilter: ArtifactFilter,
  asOf: Date
): boolean {
  const required = requiredKinds(user),
    kinds = artifactFilter === 'All artifacts' ? required : required.includes(artifactFilter) ? [artifactFilter] : [];
  if (!kinds.length) return false;
  if (statusFilter === 'All statuses') return true;
  const saarInProgress = saarInProgressFor(user, asOf);
  return kinds.some(
    kind => !(kind === 'SAAR' && saarInProgress) && directoryStatusFor(user, kind, asOf) === statusFilter
  );
}
