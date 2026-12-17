import {normalizePrivilegedTypes} from './privileged-type-utils.ts';
import {normalizeAffiliatedOrganizations} from './affiliated-organization-utils.ts';
import {applicationVersion} from './version.ts';

/**
 * v7 adds an optional per-system `timeZone`; v8 adds optional per-system
 * `organizationContacts`; v9 adds optional per-system `pendingEvidenceMoves`;
 * v10 adds optional per-user `complianceLog` (compliance history); v11 adds optional
 * per-system `saarRequests` (DD 2875 requests in progress); v12 adds optional
 * per-system `organizationNoticePolicies` (organizations not emailed directly); v13
 * adds optional per-user `trainingCompletions` (DTA Training recorded by date); v14
 * adds optional per-user `accountStatus` ('inProgress': the account is being created
 * through an open SAAR request). Older clients rebuild records field by field and
 * would silently drop these, so they must refuse newer databases rather than open them.
 */
export const currentManifestVersion = 14;
export const currentBackupVersion = 1;
export const currentAuditVersion = 1;
export const currentSyncIndexVersion = 1;

type JsonRecord = Record<string, unknown>;
const record = (value: unknown): value is JsonRecord => !!value && typeof value === 'object' && !Array.isArray(value);
const clone = <T>(value: T): T => structuredClone(value);
const versionParts = (value: string) =>
  /^\d+\.\d+\.\d+(?:\.\d+)?$/.test(value) ? value.split('.').map(Number) : undefined;

export function compareApplicationVersions(left: string, right: string): number | undefined {
  const first = versionParts(left),
    second = versionParts(right);
  if (!first || !second) return;
  const length = Math.max(first.length, second.length);
  for (let index = 0; index < length; index++) {
    const difference = (first[index] ?? 0) - (second[index] ?? 0);
    if (difference) return Math.sign(difference);
  }
  return 0;
}

export function migrateManifestPayload(value: unknown): JsonRecord | undefined {
  if (!record(value)) return;
  const input = clone(value),
    version = typeof input.version === 'number' ? input.version : 1,
    legacyVersion = version === 1;
  if (version < 1 || version > currentManifestVersion) return;
  if (version === 1) {
    if (!Array.isArray(input.systems) || !Array.isArray(input.users)) return;
    input.version = 2;
  }
  if (version <= 5 && input.recognitionAliases === undefined) input.recognitionAliases = [];
  if (version <= 4) {
    input.minimumApplicationVersion = applicationVersion;
    input.lastWriterVersion = applicationVersion;
  }
  if (typeof input.minimumApplicationVersion !== 'string' || typeof input.lastWriterVersion !== 'string') return;
  const minimumComparison = compareApplicationVersions(input.minimumApplicationVersion, applicationVersion);
  if (
    minimumComparison === undefined ||
    minimumComparison > 0 ||
    compareApplicationVersions(input.lastWriterVersion, '0.0.0') === undefined
  )
    return;
  if (Array.isArray(input.users))
    input.users = input.users.map(item => {
      if (!record(item)) return item;
      const changes = Array.isArray(item.changes)
        ? item.changes.map(change =>
            record(change)
              ? {
                  ...change,
                  rolesBefore: 'rolesBefore' in change ? change.rolesBefore : [],
                  rolesAfter: 'rolesAfter' in change ? change.rolesAfter : [],
                  files: 'files' in change ? change.files : []
                }
              : change
          )
        : legacyVersion || item.changes === undefined
          ? []
          : item.changes;
      return {
        ...item,
        affiliatedOrganizations: Array.isArray(item.affiliatedOrganizations)
          ? normalizeAffiliatedOrganizations(
              item.affiliatedOrganizations.filter((value): value is string => typeof value === 'string')
            )
          : [],
        privilegedUsernames: Array.isArray(item.privilegedUsernames)
          ? item.privilegedUsernames
          : legacyVersion
            ? []
            : item.privilegedUsernames,
        privilegedTypes: Array.isArray(item.privilegedTypes)
          ? normalizePrivilegedTypes(item.privilegedTypes.filter((value): value is string => typeof value === 'string'))
          : legacyVersion
            ? []
            : item.privilegedTypes,
        changes,
        exceptions: Array.isArray(item.exceptions) ? item.exceptions : legacyVersion ? [] : item.exceptions,
        extractionProvenance: record(item.extractionProvenance) ? item.extractionProvenance : {}
      };
    });
  input.version = currentManifestVersion;
  return input;
}

/**
 * Explicit rollback for the additive v6 alias store. This intentionally drops
 * only v6 alias metadata and preserves every released v5 user/evidence field.
 */
export function rollbackManifestV6ToV5(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 6) return;
  const input = clone(value);
  delete input.recognitionAliases;
  input.version = 5;
  return input;
}

/**
 * Explicit rollback for the additive v7 system time zone. Drops only
 * `systems[].timeZone`; due dates then fall back to each computer's zone.
 */
export function rollbackManifestV7ToV6(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 7) return;
  const input = clone(value);
  if (Array.isArray(input.systems))
    input.systems = input.systems.map(system => {
      if (!record(system)) return system;
      const rest = {...system};
      delete rest.timeZone;
      return rest;
    });
  input.version = 6;
  return input;
}

/**
 * Explicit rollback for the additive v8 organization contacts. Drops only
 * `systems[].organizationContacts`.
 */
export function rollbackManifestV8ToV7(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 8) return;
  const input = clone(value);
  if (Array.isArray(input.systems))
    input.systems = input.systems.map(system => {
      if (!record(system)) return system;
      const rest = {...system};
      delete rest.organizationContacts;
      return rest;
    });
  input.version = 7;
  return input;
}

/**
 * Explicit rollback for the additive v9 pending evidence moves. Refuses while
 * any move is still waiting, because v8 would forget it and leave the file in
 * place; run Session Commit first. Otherwise drops only the empty field.
 */
export function rollbackManifestV9ToV8(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 9) return;
  if (
    Array.isArray(value.systems) &&
    value.systems.some(
      system => record(system) && Array.isArray(system.pendingEvidenceMoves) && system.pendingEvidenceMoves.length > 0
    )
  )
    return;
  const input = clone(value);
  if (Array.isArray(input.systems))
    input.systems = input.systems.map(system => {
      if (!record(system)) return system;
      const rest = {...system};
      delete rest.pendingEvidenceMoves;
      return rest;
    });
  input.version = 8;
  return input;
}

/**
 * Explicit rollback for the additive v10 compliance history. Drops only
 * `users[].complianceLog`; the trend chart then has no recorded past.
 */
export function rollbackManifestV10ToV9(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 10) return;
  const input = clone(value);
  if (Array.isArray(input.users))
    input.users = input.users.map(user => {
      if (!record(user)) return user;
      const rest = {...user};
      delete rest.complianceLog;
      return rest;
    });
  input.version = 9;
  return input;
}

/**
 * Explicit rollback for the additive v11 SAAR requests. Refuses while any system
 * has a SAAR request, open or ended, because v10 would forget it; otherwise drops
 * only the empty field.
 */
export function rollbackManifestV11ToV10(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 11) return;
  if (
    Array.isArray(value.systems) &&
    value.systems.some(system => record(system) && Array.isArray(system.saarRequests) && system.saarRequests.length > 0)
  )
    return;
  const input = clone(value);
  if (Array.isArray(input.systems))
    input.systems = input.systems.map(system => {
      if (!record(system)) return system;
      const rest = {...system};
      delete rest.saarRequests;
      return rest;
    });
  input.version = 10;
  return input;
}

export function migrateBackupPayload(value: unknown): JsonRecord | undefined {
  if (!record(value)) return;
  const input = clone(value),
    version = typeof input.backupVersion === 'number' ? input.backupVersion : 1;
  if (version !== currentBackupVersion || !('database' in input)) return;
  const database = migrateManifestPayload(input.database);
  if (!database) return;
  input.database = database;
  input.backupVersion = currentBackupVersion;
  return input;
}

export function migrateAuditEntryPayload(value: unknown): JsonRecord | undefined {
  if (!record(value)) return;
  const input = clone(value),
    version = typeof input.version === 'number' ? input.version : 1;
  return version === currentAuditVersion ? input : undefined;
}

export function migrateSyncIndexPayload(value: unknown): JsonRecord | undefined {
  if (!record(value)) return;
  const input = clone(value),
    version = typeof input.version === 'number' ? input.version : 1;
  return version === currentSyncIndexVersion ? input : undefined;
}

/**
 * Explicit rollback for the additive v12 organization notice policies. Refuses
 * while any organization is set not to be emailed directly, because v11 would
 * forget that and email its users again; otherwise drops only the empty field.
 */
export function rollbackManifestV12ToV11(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 12) return;
  if (
    Array.isArray(value.systems) &&
    value.systems.some(
      system =>
        record(system) &&
        Array.isArray(system.organizationNoticePolicies) &&
        system.organizationNoticePolicies.length > 0
    )
  )
    return;
  const input = clone(value);
  if (Array.isArray(input.systems))
    input.systems = input.systems.map(system => {
      if (!record(system)) return system;
      const rest = {...system};
      delete rest.organizationNoticePolicies;
      return rest;
    });
  input.version = 11;
  return input;
}

/**
 * Explicit rollback for the additive v13 training completions. Refuses while any
 * user has a recorded completion date, because v12 would forget it and judge DTA
 * Training by files again; otherwise drops only the empty field.
 */
export function rollbackManifestV13ToV12(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 13) return;
  if (
    Array.isArray(value.users) &&
    value.users.some(
      user => record(user) && Array.isArray(user.trainingCompletions) && user.trainingCompletions.length > 0
    )
  )
    return;
  const input = clone(value);
  if (Array.isArray(input.users))
    input.users = input.users.map(user => {
      if (!record(user)) return user;
      const rest = {...user};
      delete rest.trainingCompletions;
      return rest;
    });
  input.version = 12;
  return input;
}

/**
 * Explicit rollback for the additive v14 account status. Refuses while any user
 * has an `accountStatus`, because v13 would forget it and show an In Progress
 * person as an Active user; otherwise there is nothing to drop.
 */
export function rollbackManifestV14ToV13(value: unknown): JsonRecord | undefined {
  if (!record(value) || value.version !== 14) return;
  if (Array.isArray(value.users) && value.users.some(user => record(user) && 'accountStatus' in user)) return;
  const input = clone(value);
  input.version = 13;
  return input;
}
