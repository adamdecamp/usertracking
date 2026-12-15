// The User Directory filters whose choices are fixed. Each list matches the options its <select> in DirectoryHeader.tsx
// renders (a test pins this) and is the allowed set a saved preference is checked against when it is restored.
// Organization, affiliation and privileged-type filters are not here: their choices come from the records, and
// page.tsx checks them against the loaded data.
import {artifactKinds} from '../filename-utils.ts';

export const accountFilters = ['Active users', 'Disabled users', 'All users'] as const;
export type AccountFilter = (typeof accountFilters)[number];

export const statusFilters = ['All statuses', 'Missing', 'Due Within 30 Days', 'Overdue', 'Current'] as const;
export type StatusFilter = (typeof statusFilters)[number];

export const roleFilters = ['All roles', 'General', 'Privileged'] as const;
export type RoleFilter = (typeof roleFilters)[number];

export const saarFilters = ['All SAAR statuses', 'SAAR missing', 'SAAR present'] as const;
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
  accountFilter: 'Active users',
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
