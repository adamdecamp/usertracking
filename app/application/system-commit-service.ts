import type {RecognitionAlias, SystemRecord, UserRecord} from '../domain/tracker-models';
import {applicationVersion, minimumApplicationVersionForAccountStatus} from '../version.ts';
import {compareApplicationVersions, currentManifestVersion} from '../data-migrations.ts';
import {auditEntryLimit} from './audit-entry.ts';

export type SystemCommitDatabase = {
  version: typeof currentManifestVersion;
  minimumApplicationVersion: string;
  lastWriterVersion: string;
  updated: string;
  systems: SystemRecord[];
  users: UserRecord[];
  recognitionAliases: RecognitionAlias[];
};

export type SystemCommitPayload = {
  target: SystemRecord;
  scopedSystems: SystemRecord[];
  scopedUsers: UserRecord[];
  scopedRecognitionAliases: RecognitionAlias[];
  stateHash: string;
  database: SystemCommitDatabase;
  csv: string;
};

export type SystemCommitState = Pick<
  SystemCommitPayload,
  'target' | 'scopedSystems' | 'scopedUsers' | 'scopedRecognitionAliases' | 'stateHash'
>;

export type SystemCommitDependencies = {
  hashState: (serializedState: string) => Promise<string>;
  buildCsv: (users: UserRecord[], systems: SystemRecord[]) => string;
  now?: () => string;
};

type CacheEntry = {
  systems: SystemRecord[];
  users: UserRecord[];
  aliases: RecognitionAlias[];
  systemId: string;
  state: Promise<SystemCommitState>;
  payload?: Promise<SystemCommitPayload>;
};
const emptyAliases: RecognitionAlias[] = [];

/**
 * The minimum application version a commit records. It is this release, raised to
 * `minimumApplicationVersionForAccountStatus` when any committed user has an account status: the shared catalog
 * does not record manifest v14, so this minimum is what makes a release that predates v14 refuse the share instead
 * of dropping the status and writing those people back as ordinary Active users. The launcher refuses a records file
 * with an In Progress user and a lower minimum, and a minimum newer than itself, so a build older than that floor
 * cannot commit an In Progress user at all.
 */
export function commitMinimumApplicationVersion(users: readonly Pick<UserRecord, 'accountStatus'>[]): string {
  if (!users.some(user => user.accountStatus !== undefined)) return applicationVersion;
  return (compareApplicationVersions(minimumApplicationVersionForAccountStatus, applicationVersion) ?? 0) > 0
    ? minimumApplicationVersionForAccountStatus
    : applicationVersion;
}

/**
 * Builds the authoritative payload for exactly one information system.
 *
 * Keeping this operation outside the React page makes its security boundary
 * explicit: records from another system can never leak into a commit or CSV.
 */
export async function buildSystemCommitState(
  systems: SystemRecord[],
  users: UserRecord[],
  systemId: string,
  dependencies: Pick<SystemCommitDependencies, 'hashState'>,
  aliases: RecognitionAlias[] = emptyAliases
): Promise<SystemCommitState> {
  const target = systems.find(item => item.id === systemId);
  if (!target) throw new Error('The mapped information system no longer exists.');
  const scopedSystems = [target];
  const scopedUsers = users.filter(item => item.systemId === systemId);
  const scopedRecognitionAliases = aliases.filter(item => item.systemId === systemId);
  const serializedState = JSON.stringify({
    systems: scopedSystems,
    users: scopedUsers,
    recognitionAliases: scopedRecognitionAliases
  });
  const stateHash = await dependencies.hashState(serializedState);
  return {target, scopedSystems, scopedUsers, scopedRecognitionAliases, stateHash};
}

export async function buildSystemCommitPayload(
  systems: SystemRecord[],
  users: UserRecord[],
  systemId: string,
  dependencies: SystemCommitDependencies,
  aliases: RecognitionAlias[] = emptyAliases
): Promise<SystemCommitPayload> {
  const state = await buildSystemCommitState(systems, users, systemId, dependencies, aliases);
  const database: SystemCommitDatabase = {
    version: currentManifestVersion,
    minimumApplicationVersion: commitMinimumApplicationVersion(state.scopedUsers),
    lastWriterVersion: applicationVersion,
    updated: (dependencies.now ?? (() => new Date().toISOString()))(),
    systems: state.scopedSystems,
    users: state.scopedUsers,
    recognitionAliases: state.scopedRecognitionAliases
  };
  return {
    ...state,
    database,
    csv: dependencies.buildCsv(state.scopedUsers, state.scopedSystems)
  };
}

/** Memoizes only referentially identical React state snapshots. */
export class SystemCommitPayloadCache {
  private entry: CacheEntry | undefined;

  private ensure(
    systems: SystemRecord[],
    users: UserRecord[],
    systemId: string,
    dependencies: SystemCommitDependencies,
    aliases: RecognitionAlias[] = emptyAliases
  ) {
    if (
      this.entry &&
      this.entry.systems === systems &&
      this.entry.users === users &&
      this.entry.aliases === aliases &&
      this.entry.systemId === systemId
    )
      return this.entry;
    const state = buildSystemCommitState(systems, users, systemId, dependencies, aliases);
    this.entry = {systems, users, aliases, systemId, state};
    return this.entry;
  }

  getState(
    systems: SystemRecord[],
    users: UserRecord[],
    systemId: string,
    dependencies: SystemCommitDependencies,
    aliases: RecognitionAlias[] = emptyAliases
  ): Promise<SystemCommitState> {
    return this.ensure(systems, users, systemId, dependencies, aliases).state;
  }

  get(
    systems: SystemRecord[],
    users: UserRecord[],
    systemId: string,
    dependencies: SystemCommitDependencies,
    aliases: RecognitionAlias[] = emptyAliases
  ): Promise<SystemCommitPayload> {
    const entry = this.ensure(systems, users, systemId, dependencies, aliases);
    if (!entry.payload)
      entry.payload = entry.state.then(state => {
        const database: SystemCommitDatabase = {
          version: currentManifestVersion,
          minimumApplicationVersion: commitMinimumApplicationVersion(state.scopedUsers),
          lastWriterVersion: applicationVersion,
          updated: (dependencies.now ?? (() => new Date().toISOString()))(),
          systems: state.scopedSystems,
          users: state.scopedUsers,
          recognitionAliases: state.scopedRecognitionAliases
        };
        return {...state, database, csv: dependencies.buildCsv(state.scopedUsers, state.scopedSystems)};
      });
    return entry.payload;
  }

  clear() {
    this.entry = undefined;
  }
}

/**
 * Text appended to an existing Commit audit line when the Commit returned warnings, in the
 * same form as the Commit Session line: "; N publication warnings; <first three details>".
 * Empty when there is nothing to report, so the original wording is unchanged. times: the launcher's step times of a
 * foreground Commit, from the fullest text to the shortest; the first that fits is added (withCommitTimes). The line
 * before the suffix is counted as lineLength characters, so that the times add no audit entry to it. The lines with
 * fixed words are shorter than the 200 taken here; the one with a system name gives its length.
 */
export function commitWarningsAuditSuffix(
  queuedWarnings: readonly string[],
  completionErrors: readonly string[] = [],
  times: readonly string[] = [],
  lineLength = 200
) {
  const details = [...queuedWarnings, ...completionErrors].slice(0, 3).join(' | '),
    warnings =
      queuedWarnings.length || completionErrors.length
        ? `; ${completionErrors.length} publication warnings${details ? `; ${details}` : ''}`
        : '';
  return warnings + (times.find(text => lineLength + warnings.length + text.length <= auditEntryLimit) ?? '');
}
