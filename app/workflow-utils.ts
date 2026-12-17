import {
  artifactKindFromFilename,
  canonicalArtifactKind,
  disabledSaarFilename,
  filenameIdentityMatches,
  filenameMatchesKind,
  identityKey,
  organizationFrom,
  parseDate
} from './filename-utils.ts';
import {resolveSyncProvenanceEvidence} from './provenance-utils.ts';
import {normalizePrivilegedTypes} from './privileged-type-utils.ts';
import type {ComplianceException} from './domain/tracker-models.ts';
import {
  accountStateLabel,
  accountStatesText,
  isInProgressUser,
  mixesEnabledAndDisabled,
  type UserAccountStatus
} from './domain/user-account-status.ts';
import {calendarDateIn, dayNumberOfCalendarDate, fallbackTimeZone, localDayNumber} from './compliance-time-zone.ts';

export type {ComplianceException} from './domain/tracker-models.ts';
export type ReconciliationUser = {
  id: string;
  last: string;
  first: string;
  email: string;
  organization: string;
  disabled?: boolean | undefined;
  accountStatus?: UserAccountStatus | undefined;
  artifacts: {kind: string; filename: string; sha256?: string | undefined; path?: string | undefined}[];
};
export type ReconciliationEvidence = {
  filename: string;
  path: string;
  sha256?: string | undefined;
  folderOrganization?: string | undefined;
};
export type ReconciliationRejection = {filename: string; reason: string; path?: string | undefined};
export type ReconciliationIssue = {
  id: string;
  category:
    | 'File Collision'
    | 'Content Changed'
    | 'Duplicate Identity'
    | 'Duplicate Email'
    | 'Possible Duplicate User'
    | 'Account State Conflict'
    | 'Organization Conflict'
    | 'Rejected Evidence';
  severity: 'High' | 'Medium';
  summary: string;
  detail: string;
  path?: string | undefined;
  userId?: string | undefined;
};
export type SyncProvenanceArtifact = {
  kind: string;
  filename: string;
  sha256?: string | undefined;
  path?: string | undefined;
  storedAt?: string | undefined;
  storedBy?: string | undefined;
  source?: string | undefined;
};
export type SyncProvenanceUser = {
  id: string;
  last: string;
  first: string;
  organization?: string | undefined;
  artifacts: SyncProvenanceArtifact[];
};
export type UserEvidenceArchiveScope = {last: string; first: string; organization: string};
export type TransferEvidenceArtifact = {
  kind: string;
  filename: string;
  sha256?: string | undefined;
  path?: string | undefined;
};
export type DeletionEvidenceUser = UserEvidenceArchiveScope & {
  id: string;
  disabled: boolean;
  artifacts: TransferEvidenceArtifact[];
};
export type DeletionEvidenceItem = {filename: string; path: string; kind?: string | undefined};
export type HashedEvidence = {filename: string; path: string; sha256: string};
export type RetentionMove = {source: string; archived: string; bucket: string};
export type DuplicateContentGroup = {sha256: string; files: {filename: string; path: string}[]};
export type SaarAccountState = {filename: string; date: Date; disabled: boolean};
export type DisabledEvidenceArtifact = {
  kind: string;
  filename: string;
  path?: string | undefined;
  sha256?: string | undefined;
};
export type ReactivationEvidenceUser = {
  disabled: boolean;
  artifacts: {filename: string}[];
  changes?: {timestamp?: string; action?: string; description?: string; files: string[]}[] | undefined;
};
export type NotificationHistoryChange = {
  timestamp: string;
  actor: string;
  action: string;
  description: string;
  rolesBefore: string[];
  rolesAfter: string[];
  files: string[];
};
export const complianceNotificationAction = 'Paperwork Notification Draft Prepared';
export function requiresSaarFormClassification(filename: string) {
  return /\.pdf$/i.test(filename) && filenameMatchesKind(filename, 'SAAR');
}
export function duplicateContentGroups(items: HashedEvidence[]): DuplicateContentGroup[] {
  const groups = new Map<string, {filename: string; path: string}[]>();
  for (const item of items) {
    const hash = item.sha256.trim().toLowerCase();
    if (!/^[a-f0-9]{64}$/.test(hash)) continue;
    const files = groups.get(hash) ?? [];
    if (!files.some(file => file.path.toUpperCase() === item.path.toUpperCase()))
      files.push({filename: item.filename, path: item.path});
    groups.set(hash, files);
  }
  return Array.from(groups.entries())
    .flatMap(([sha256, files]) => {
      if (files.length < 2) return [];
      const [first] = files.sort((left, right) => left.path.localeCompare(right.path));
      return first ? [{sha256, files, firstPath: first.path}] : [];
    })
    .sort((left, right) => left.firstPath.localeCompare(right.firstPath))
    .map(({sha256, files}) => ({sha256, files}));
}

export function newestSaarAccountState(filenames: string[]): SaarAccountState | undefined {
  const candidates = filenames
    .filter(filename => filenameMatchesKind(filename, 'SAAR'))
    .map(filename => {
      const date = parseDate(filename);
      return date ? {filename, date, disabled: disabledSaarFilename(filename)} : undefined;
    })
    .filter((candidate): candidate is SaarAccountState => !!candidate);
  return candidates.sort(
    (left, right) =>
      right.date.getTime() - left.date.getTime() ||
      Number(right.disabled) - Number(left.disabled) ||
      left.filename.localeCompare(right.filename)
  )[0];
}
/**
 * Sync disables an Active user whose newest dated SAAR is marked DISABLED. An In Progress user is never disabled this
 * way: a DISABLED SAAR from an earlier account does not end the open request (only Close Out or a cancel does).
 */
export function shouldDisableUserFromSaarState(
  user: {disabled: boolean; accountStatus?: UserAccountStatus | undefined},
  state: SaarAccountState | undefined
) {
  return !user.disabled && !isInProgressUser(user) && state?.disabled === true;
}

export function saarAccountMetadata(role: 'General' | 'Privileged', privilegedTypes: Iterable<string>) {
  const roles = [role],
    types = role === 'Privileged' ? normalizePrivilegedTypes(privilegedTypes) : [];
  return {roles, privilegedTypes: types};
}

const saarAccountRoleOrder = ['General', 'Privileged'];

/**
 * The account a verified SAAR leaves on a user record. Sync only adds: a role or privileged type the SAAR names that
 * the record lacks is added, and every role and type already on the record is kept. A record that already holds the
 * SAAR's role and type is unchanged, so a user with both roles, or several privileged types, is never collapsed to the
 * one role and type in the SAAR filename.
 */
export function saarAccountMetadataUpdate(
  user: {roles: Iterable<string>; privilegedTypes: Iterable<string>},
  roles: Iterable<string>,
  privilegedTypes: Iterable<string>
) {
  const currentRoles = Array.from(user.roles),
    currentTypes = normalizePrivilegedTypes(user.privilegedTypes),
    addedRoles = Array.from(new Set(roles)).filter(role => !currentRoles.includes(role)),
    nextRoles = addedRoles.length
      ? [...currentRoles, ...addedRoles].sort(
          (left, right) =>
            (saarAccountRoleOrder.indexOf(left) + 1 || 99) - (saarAccountRoleOrder.indexOf(right) + 1 || 99)
        )
      : currentRoles,
    addedTypes = nextRoles.includes('Privileged')
      ? normalizePrivilegedTypes(privilegedTypes).filter(type => !currentTypes.includes(type))
      : [];
  return {
    roles: nextRoles,
    privilegedTypes: [...currentTypes, ...addedTypes],
    changed: addedRoles.length > 0 || addedTypes.length > 0
  };
}

export function saarAccountMetadataChanged(
  user: {roles: Iterable<string>; privilegedTypes: Iterable<string>},
  role: 'General' | 'Privileged',
  privilegedTypes: Iterable<string>
) {
  const detected = saarAccountMetadata(role, privilegedTypes);
  return saarAccountMetadataUpdate(user, detected.roles, detected.privilegedTypes).changed;
}

function disabledDateFromHistory(user: ReactivationEvidenceUser) {
  const candidates = (user.changes ?? [])
    .filter(change => {
      const description = `${change.action ?? ''} ${change.description ?? ''}`.toUpperCase();
      return !/RE[ -]?ENABL/.test(description) && /\bDISABL(?:E|ED|ING)\b/.test(description);
    })
    .map(change => new Date(change.timestamp ?? ''))
    .filter(date => Number.isFinite(date.getTime()));
  return candidates.sort((left, right) => right.getTime() - left.getTime())[0];
}

export function reactivationSaarEligibility(user: ReactivationEvidenceUser, activeFilename: string) {
  const activeState = newestSaarAccountState([activeFilename]),
    disabledFileState = newestSaarAccountState(
      [
        ...user.artifacts.map(artifact => artifact.filename),
        ...(user.changes ?? []).flatMap(change => change.files)
      ].filter(disabledSaarFilename)
    ),
    historyDate = disabledDateFromHistory(user),
    disabledState =
      historyDate && (!disabledFileState || historyDate.getTime() > disabledFileState.date.getTime())
        ? {filename: 'Recorded disable action', date: historyDate, disabled: true}
        : disabledFileState;
  if (!user.disabled)
    return {
      eligible: false,
      reason: 'The user is already active.',
      activeDate: activeState?.date,
      disabledDate: disabledState?.date
    };
  if (!activeState || activeState.disabled)
    return {
      eligible: false,
      reason: 'A valid active SAAR date was not found.',
      activeDate: activeState?.date,
      disabledDate: disabledState?.date
    };
  if (!disabledState)
    return {
      eligible: false,
      reason: 'The disabled account date is missing from the User Directory history.',
      activeDate: activeState.date
    };
  if (activeState.date.getTime() <= disabledState.date.getTime())
    return {
      eligible: false,
      reason: 'The active SAAR is not newer than the recorded disabled SAAR.',
      activeDate: activeState.date,
      disabledDate: disabledState.date
    };
  return {
    eligible: true,
    reason: 'The active SAAR is newer than the recorded disabled SAAR.',
    activeDate: activeState.date,
    disabledDate: disabledState.date
  };
}

/** The year is the system's own calendar year at the scan, not the UTC one, which differs around New Year. */
export function sameYearSupportingEvidenceEligible(
  filename: string,
  scanDate = new Date(),
  timeZone = fallbackTimeZone()
) {
  const date = parseDate(filename);
  return (
    !!date &&
    !filenameMatchesKind(filename, 'SAAR') &&
    date.getUTCFullYear() === Number(calendarDateIn(scanDate, timeZone).slice(0, 4))
  );
}

export function proposedNewUserArtifacts(
  filenames: string[],
  user: {last: string; first: string; organization?: string | undefined},
  kinds: string[],
  saarSource: string
) {
  const organization = user.organization?.trim().toUpperCase(),
    sameOrganization = (filename: string) =>
      !organization || organizationFrom(filename)?.trim().toUpperCase() === organization;
  const identityFiles = filenames.filter(
    filename => filenameIdentityMatches(filename, user) && sameOrganization(filename)
  );
  return kinds
    .map(kind => {
      if (kind === 'SAAR')
        return !disabledSaarFilename(saarSource) &&
          filenameIdentityMatches(saarSource, user) &&
          sameOrganization(saarSource) &&
          filenameMatchesKind(saarSource, 'SAAR')
          ? {kind, filename: saarSource}
          : undefined;
      const filename = identityFiles
        .filter(item => filenameMatchesKind(item, kind) && !!parseDate(item))
        .sort(
          (left, right) => parseDate(right)!.getTime() - parseDate(left)!.getTime() || left.localeCompare(right)
        )[0];
      return filename ? {kind, filename} : undefined;
    })
    .filter((artifact): artifact is {kind: string; filename: string} => !!artifact);
}

/** An exception stays active through the end of its expiration date in the system's time zone. */
export function activeComplianceException(
  exceptions: ComplianceException[] | undefined,
  artifact: string,
  asOf = new Date(),
  timeZone = fallbackTimeZone()
) {
  const today = localDayNumber(asOf, timeZone);
  return exceptions
    ?.filter(item => {
      const expires = dayNumberOfCalendarDate(item.expiresOn);
      const created = Date.parse(item.createdAt),
        revoked = item.revokedAt ? Date.parse(item.revokedAt) : undefined;
      return (
        item.artifact === artifact &&
        (Number.isNaN(created) || localDayNumber(new Date(created), timeZone) <= today) &&
        (revoked === undefined || (!Number.isNaN(revoked) && localDayNumber(new Date(revoked), timeZone) > today)) &&
        expires !== undefined &&
        expires >= today
      );
    })
    .sort((a, b) => b.expiresOn.localeCompare(a.expiresOn))[0];
}

export function archiveRetentionDisposition(filename: string, asOf = new Date()): 'Archive' | 'Superseded' {
  const evidenceDate = parseDate(filename);
  if (!evidenceDate) return 'Archive';
  const fiveYearCutoff = new Date(asOf);
  fiveYearCutoff.setUTCHours(0, 0, 0, 0);
  fiveYearCutoff.setUTCFullYear(fiveYearCutoff.getUTCFullYear() - 5);
  return evidenceDate < fiveYearCutoff ? 'Superseded' : 'Archive';
}

export function removePreflightArchivedArtifacts<
  T extends {
    id: string;
    disabled?: boolean | undefined;
    artifacts: {filename: string; path?: string | undefined}[];
    changes?:
      | {
          timestamp: string;
          actor: string;
          action: string;
          description: string;
          rolesBefore: string[];
          rolesAfter: string[];
          files: string[];
        }[]
      | undefined;
    roles: string[];
  }
>(users: T[], moves: RetentionMove[], timestamp: string, actor: string) {
  const archivalMoves = moves.filter(move => !['Unaccepted File Format', 'Rework Extraction'].includes(move.bucket)),
    sources = archivalMoves.flatMap(move => {
      const source = move.source.replaceAll('\\', '/');
      return source.toLowerCase().endsWith('.pdf.zip') ? [source, source.slice(0, -4)] : [source];
    }),
    paths = new Set(sources.map(source => source.toUpperCase())),
    filenames = new Set(sources.map(source => source.split('/').at(-1)!.toUpperCase()));
  if (!archivalMoves.length) return users;
  return users.map(user => {
    if (user.disabled) {
      const artifacts = user.artifacts.map(artifact => {
        const path = artifact.path?.replaceAll('\\', '/').toUpperCase(),
          move = path && archivalMoves.find(item => item.source.replaceAll('\\', '/').toUpperCase() === path);
        return move ? {...artifact, path: move.archived} : artifact;
      });
      return artifacts.some((artifact, index) => artifact !== user.artifacts[index]) ? {...user, artifacts} : user;
    }
    const removed = user.artifacts.filter(
      artifact =>
        (!!artifact.path && paths.has(artifact.path.replaceAll('\\', '/').toUpperCase())) ||
        filenames.has(artifact.filename.toUpperCase())
    );
    if (!removed.length) return user;
    return {
      ...user,
      artifacts: user.artifacts.filter(artifact => !removed.includes(artifact)),
      changes: [
        ...(user.changes ?? []),
        {
          timestamp,
          actor,
          action: 'Archive Evidence After Administrative Action',
          description:
            'A verified administrative archive action removed evidence from the active record. The requirement is Missing unless another usable file is matched during this Sync.',
          rolesBefore: [...user.roles],
          rolesAfter: [...user.roles],
          files: removed.map(artifact => artifact.filename)
        }
      ]
    };
  });
}

export function notificationRecipientBatches(values: string[], maxRecipients = 40, maxEncodedCharacters = 1500) {
  const unique = Array.from(new Set(values.map(value => value.trim().toLowerCase()).filter(Boolean))),
    batches: string[][] = [];
  let current: string[] = [];
  for (const value of unique) {
    const candidate = [...current, value],
      length = encodeURIComponent(candidate.join(';')).length;
    if (current.length && (candidate.length > maxRecipients || length > maxEncodedCharacters)) {
      batches.push(current);
      current = [value];
    } else current = candidate;
  }
  if (current.length) batches.push(current);
  return batches;
}

export function automaticDatabaseCompressionCandidateIds(
  candidates: {id: string; path: string; filename: string}[],
  updates: {id: string; path: string}[],
  approvedUpdateIds: Iterable<string>,
  discoveredUsers: {last: string; first: string; organization: string; artifacts: {filename: string}[]}[]
) {
  const approved = new Set(approvedUpdateIds),
    approvedPaths = new Set(
      updates.filter(update => approved.has(update.id)).map(update => update.path.replaceAll('\\', '/').toUpperCase())
    );
  return candidates
    .filter(
      candidate =>
        approvedPaths.has(candidate.path.replaceAll('\\', '/').toUpperCase()) ||
        discoveredUsers.some(
          user =>
            organizationFrom(candidate.filename)?.trim().toUpperCase() === user.organization.trim().toUpperCase() &&
            filenameIdentityMatches(candidate.filename, user) &&
            user.artifacts.some(artifact => artifact.filename.toUpperCase() === candidate.filename.toUpperCase())
        )
    )
    .map(candidate => candidate.id);
}

export function isComplianceNotificationChange(change: {action?: string | undefined}) {
  return change.action === complianceNotificationAction;
}

export function clearComplianceNotificationHistory<T extends {changes?: NotificationHistoryChange[] | undefined}>(
  record: T
): T {
  if (!record.changes?.some(isComplianceNotificationChange)) return record;
  return {...record, changes: record.changes.filter(change => !isComplianceNotificationChange(change))};
}

export function recordComplianceNotificationHistory<
  T extends {id: string; email: string; roles: string[]; changes?: NotificationHistoryChange[] | undefined}
>(
  users: T[],
  userIds: Iterable<string>,
  state: string,
  artifact: string,
  timestamp: string,
  actor: string,
  batchNumber: number,
  batchTotal: number
) {
  const selected = new Set(userIds);
  return users.map(user => {
    if (!selected.has(user.id)) return user;
    const change: NotificationHistoryChange = {
      timestamp,
      actor,
      action: complianceNotificationAction,
      description: `${state} ${artifact} Outlook draft prepared for ${user.email}; BCC batch ${batchNumber} of ${batchTotal}. Outlook controls final sending, so this entry records draft preparation rather than delivery confirmation.`,
      rolesBefore: [...user.roles],
      rolesAfter: [...user.roles],
      files: []
    };
    return {...user, changes: [...(user.changes ?? []), change]};
  });
}

/** One history entry per user in a BCC batch about several requirements, listing only that user's own. */
export function recordBatchIssueNotificationHistory<
  T extends {id: string; email: string; roles: string[]; changes?: NotificationHistoryChange[] | undefined}
>(
  users: T[],
  issuesById: ReadonlyMap<string, readonly {state: string; requirement: string}[]>,
  timestamp: string,
  actor: string,
  batchNumber: number,
  batchTotal: number
) {
  return users.map(user => {
    const issues = issuesById.get(user.id);
    if (!issues?.length) return user;
    const change: NotificationHistoryChange = {
      timestamp,
      actor,
      action: complianceNotificationAction,
      description: `Outlook draft prepared for ${user.email}; requirements: ${issues.map(issue => `${issue.requirement} (${issue.state})`).join(', ')}; BCC batch ${batchNumber} of ${batchTotal}. Outlook controls final sending, so this entry records draft preparation rather than delivery confirmation.`,
      rolesBefore: [...user.roles],
      rolesAfter: [...user.roles],
      files: []
    };
    return {...user, changes: [...(user.changes ?? []), change]};
  });
}

export function recordIndividualComplianceNotificationHistory<
  T extends {id: string; email: string; roles: string[]; changes?: NotificationHistoryChange[] | undefined}
>(
  users: T[],
  userId: string,
  issues: readonly {state: string; requirement: string}[],
  timestamp: string,
  actor: string
) {
  const summary = issues.map(issue => `${issue.requirement} (${issue.state})`).join(', ');
  return users.map(user => {
    if (user.id !== userId) return user;
    const change: NotificationHistoryChange = {
      timestamp,
      actor,
      action: complianceNotificationAction,
      description: `Individual Outlook draft prepared for ${user.email}; requirements: ${summary}. Outlook controls final sending, so this entry records draft preparation rather than delivery confirmation.`,
      rolesBefore: [...user.roles],
      rolesAfter: [...user.roles],
      files: []
    };
    return {...user, changes: [...(user.changes ?? []), change]};
  });
}

/** One notice-history entry per listed user for a notice sent to their organization's group email instead of to them. */
export function recordOrganizationNoticeHistory<
  T extends {id: string; roles: string[]; changes?: NotificationHistoryChange[] | undefined}
>(users: T[], userIds: Iterable<string>, describe: (user: T) => string, timestamp: string, actor: string) {
  const selected = new Set(userIds);
  return users.map(user => {
    if (!selected.has(user.id)) return user;
    const change: NotificationHistoryChange = {
      timestamp,
      actor,
      action: complianceNotificationAction,
      description: describe(user),
      rolesBefore: [...user.roles],
      rolesAfter: [...user.roles],
      files: []
    };
    return {...user, changes: [...(user.changes ?? []), change]};
  });
}

export function committedRecordWithExceptions<T extends {exceptions?: ComplianceException[] | undefined}>(
  record: T,
  exceptions: ComplianceException[]
) {
  return {...record, exceptions};
}

export function evidenceBelongsToUserArchiveScope(
  item: {filename: string; folderOrganization?: string | undefined},
  user: UserEvidenceArchiveScope
) {
  if (!filenameIdentityMatches(item.filename, user)) return false;
  const organization = (item.folderOrganization || organizationFrom(item.filename) || '').trim();
  return !!organization && organization.toUpperCase() === user.organization.trim().toUpperCase();
}

function normalizedEvidencePath(value?: string) {
  return value?.replaceAll('\\', '/').toUpperCase();
}
export function activeUserProtectsEvidenceFromDeletion(
  item: DeletionEvidenceItem,
  deletingUser: DeletionEvidenceUser,
  users: DeletionEvidenceUser[]
) {
  const itemPath = normalizedEvidencePath(item.path),
    itemKind = canonicalArtifactKind(item.kind ?? artifactKindFromFilename(item.filename) ?? 'Associated Evidence');
  return users.some(
    user =>
      user.id !== deletingUser.id &&
      !user.disabled &&
      user.artifacts.some(artifact => {
        const artifactPath = normalizedEvidencePath(artifact.path);
        if (itemPath && artifactPath) return itemPath === artifactPath;
        return (
          !artifactPath &&
          canonicalArtifactKind(artifact.kind) === itemKind &&
          artifact.filename.toUpperCase() === item.filename.toUpperCase()
        );
      })
  );
}
export function hasActiveDuplicateEvidenceScope(deletingUser: DeletionEvidenceUser, users: DeletionEvidenceUser[]) {
  return users.some(
    user =>
      user.id !== deletingUser.id &&
      !user.disabled &&
      identityKey(user.last, user.first) === identityKey(deletingUser.last, deletingUser.first) &&
      user.organization.trim().toUpperCase() === deletingUser.organization.trim().toUpperCase()
  );
}

export function evidenceAssociationMatchesTransfer(
  existing: TransferEvidenceArtifact,
  incoming: TransferEvidenceArtifact,
  target: {last: string; first: string}
) {
  if (canonicalArtifactKind(existing.kind) !== canonicalArtifactKind(incoming.kind)) return false;
  const existingHash = existing.sha256?.trim().toLowerCase(),
    incomingHash = incoming.sha256?.trim().toLowerCase();
  if (existingHash && incomingHash && /^[a-f0-9]{64}$/.test(existingHash) && existingHash === incomingHash) return true;
  const existingPath = existing.path?.replaceAll('\\', '/').toUpperCase(),
    incomingPath = incoming.path?.replaceAll('\\', '/').toUpperCase();
  if (existingPath && incomingPath && existingPath === incomingPath) return true;
  return (
    existing.filename.toUpperCase() === incoming.filename.toUpperCase() &&
    filenameIdentityMatches(incoming.filename, target)
  );
}

export function applySyncArtifactProvenance<T extends SyncProvenanceUser>(
  users: T[],
  touchedKeys: Set<string>,
  evidence: ReconciliationEvidence[],
  storedAt: string,
  storedBy: string
) {
  return users.map(user => ({
    ...user,
    artifacts: user.artifacts.map(artifact => {
      if (!touchedKeys.has(`${user.id}:${artifact.kind}`)) return artifact;
      const resolution = resolveSyncProvenanceEvidence({user, artifact}, evidence),
        match = 'evidence' in resolution ? resolution.evidence : undefined;
      if (!match?.sha256)
        throw new Error(
          `Provenance could not be recorded for ${artifact.filename}. ${'error' in resolution ? resolution.error : ''}`.trim()
        );
      return {
        ...artifact,
        filename: match.filename,
        sha256: match.sha256,
        path: match.path,
        storedAt,
        storedBy,
        source: 'Sync'
      };
    })
  })) as T[];
}

function reconciliationPathIsActive(path?: string) {
  if (!path) return true;
  const directories = path.replaceAll('\\', '/').split('/').slice(0, -1);
  return !directories.some(segment => {
    const value = segment.trim().toUpperCase();
    return (
      value === 'REWORK' ||
      value.endsWith(' REWORK') ||
      value === 'ARCHIVE' ||
      value === 'ARCHIVE REVIEW' ||
      value.endsWith(' ARCHIVE') ||
      value === 'SUPERSEDED'
    );
  });
}
function reconciliationArtifactMatches(
  item: {filename: string; path?: string | undefined},
  artifact: {filename: string; path?: string | undefined}
) {
  const itemPath = item.path?.replaceAll('\\', '/').toUpperCase(),
    artifactPath = artifact.path?.replaceAll('\\', '/').toUpperCase();
  return artifactPath ? itemPath === artifactPath : item.filename.toUpperCase() === artifact.filename.toUpperCase();
}
function reconciliationFilenameMatches(item: {filename: string}, artifact: {filename: string}) {
  return item.filename.toUpperCase() === artifact.filename.toUpperCase();
}
export function reconciliationIncludesEvidence(
  users: ReconciliationUser[],
  item: {filename: string; path?: string | undefined}
) {
  return (
    reconciliationPathIsActive(item.path) &&
    users.some(user =>
      user.artifacts.some(
        artifact => reconciliationArtifactMatches(item, artifact) || reconciliationFilenameMatches(item, artifact)
      )
    )
  );
}

export function reconcileEvidence(
  users: ReconciliationUser[],
  evidence: ReconciliationEvidence[],
  rejected: ReconciliationRejection[]
) {
  const issues: ReconciliationIssue[] = [];
  const recordedEvidence = evidence.filter(item => reconciliationIncludesEvidence(users, item)),
    recordedRejected = rejected.filter(item => reconciliationIncludesEvidence(users, item));
  const groups = (keyOf: (user: ReconciliationUser) => string) => {
    const map = new Map<string, ReconciliationUser[]>();
    for (const user of users) {
      const key = keyOf(user);
      if (!key) continue;
      map.set(key, [...(map.get(key) ?? []), user]);
    }
    return map;
  };
  const identityGroups = groups(user => identityKey(user.last, user.first)),
    emailGroups = groups(user => user.email.trim().toUpperCase());
  for (const group of identityGroups.values()) {
    const [sample] = group;
    if (group.length > 1 && sample !== undefined)
      issues.push({
        id: `identity:${group
          .map(user => user.id)
          .sort()
          .join(':')}`,
        category: 'Duplicate Identity',
        severity: 'High',
        summary: `${sample.last}, ${sample.first} appears ${group.length} times`,
        detail: group.map(user => `${user.email || 'No Official Email'} · ${user.organization}`).join('; ')
      });
  }
  for (const [email, group] of emailGroups.entries()) {
    const [sample] = group;
    if (group.length > 1 && sample !== undefined)
      issues.push({
        id: `email:${email}`,
        category: 'Duplicate Email',
        severity: 'High',
        summary: `${group.length} users share ${sample.email}`,
        detail: group.map(user => `${user.last}, ${user.first}`).join('; ')
      });
  }
  const stateGroups = new Map<string, ReconciliationUser[]>();
  for (const user of users) {
    const key = user.email.trim()
        ? `EMAIL:${user.email.trim().toUpperCase()}`
        : `IDENTITY:${identityKey(user.last, user.first)}`,
      group = stateGroups.get(key) ?? [];
    group.push(user);
    stateGroups.set(key, group);
  }
  for (const [key, group] of stateGroups) {
    const [sample] = group;
    if (group.length > 1 && sample !== undefined && mixesEnabledAndDisabled(group))
      issues.push({
        id: `state:${key}`,
        category: 'Account State Conflict',
        severity: 'High',
        // An In Progress record is enabled too; the summary names the states actually present.
        summary: `${sample.last}, ${sample.first} has ${accountStatesText(group)} records`,
        detail: group
          .map(user => `${user.email || 'No Official Email'} · ${accountStateLabel(user)} · ${user.organization}`)
          .join('; ')
      });
  }
  const filenameGroups = new Map<string, ReconciliationEvidence[]>();
  for (const item of recordedEvidence) {
    const key = item.filename.toUpperCase(),
      group = filenameGroups.get(key) ?? [];
    if (
      !group.some(
        candidate =>
          candidate.path.replaceAll('\\', '/').toUpperCase() === item.path.replaceAll('\\', '/').toUpperCase()
      )
    )
      group.push(item);
    filenameGroups.set(key, group);
  }
  for (const group of filenameGroups.values()) {
    const [sample] = group;
    if (group.length > 1 && sample !== undefined) {
      const hashes = new Set(group.map(item => item.sha256?.toLowerCase()).filter(Boolean)),
        exact = hashes.size === 1 && group.every(item => !!item.sha256);
      issues.push({
        id: `collision:${sample.filename.toUpperCase()}:${group
          .map(item => item.path.toUpperCase())
          .sort()
          .join('|')}`,
        category: 'File Collision',
        severity: 'High',
        summary: `${sample.filename} appears in ${group.length} active locations`,
        detail: exact
          ? 'The active files have the same SHA-256 and are duplicate copies. Retain one authoritative file.'
          : 'Multiple active files use the same recorded filename. Review their contents and retain one authoritative file.',
        path: group.map(item => item.path).join(' | ')
      });
    }
  }
  for (const user of users)
    for (const artifact of user.artifacts) {
      const matches = recordedEvidence.filter(item => reconciliationArtifactMatches(item, artifact));
      for (const match of matches)
        if (artifact.sha256 && match.sha256 && artifact.sha256.toLowerCase() !== match.sha256.toLowerCase())
          issues.push({
            id: `changed:${user.id}:${artifact.kind}:${match.path}`,
            category: 'Content Changed',
            severity: 'High',
            summary: `${user.last}, ${user.first}: ${artifact.kind} content changed`,
            detail:
              'The stored filename is unchanged, but its current SHA-256 does not match the recorded provenance hash.',
            path: match.path,
            userId: user.id
          });
    }
  for (const item of recordedEvidence) {
    const matchingUsers = users.filter(user =>
        user.artifacts.some(
          artifact => reconciliationArtifactMatches(item, artifact) || reconciliationFilenameMatches(item, artifact)
        )
      ),
      filenameOrganization = organizationFrom(item.filename),
      folderOrganization = item.folderOrganization?.trim();
    if (
      folderOrganization &&
      filenameOrganization &&
      folderOrganization.toUpperCase() !== filenameOrganization.toUpperCase()
    )
      issues.push({
        id: `folder-organization:${item.path}`,
        category: 'Organization Conflict',
        severity: 'Medium',
        summary: `${item.filename}: filename organization is ${filenameOrganization}`,
        detail: `The containing organization folder is authoritative and is named ${folderOrganization}. Run Sync to normalize this filename.`,
        path: item.path
      });
    for (const user of matchingUsers) {
      const authoritative = folderOrganization || filenameOrganization;
      if (authoritative && authoritative.toUpperCase() !== user.organization.toUpperCase())
        issues.push({
          id: `organization:${user.id}:${item.path}`,
          category: 'Organization Conflict',
          severity: 'Medium',
          summary: `${user.last}, ${user.first}: authoritative organization is ${authoritative}`,
          detail: `User record organization is ${user.organization}.`,
          path: item.path,
          userId: user.id
        });
    }
  }
  for (const item of recordedRejected)
    issues.push({
      id: `rejected:${item.path ?? item.filename}`,
      category: 'Rejected Evidence',
      severity: 'High',
      summary: `${item.filename} failed validation`,
      detail: item.reason,
      path: item.path
    });
  return issues.sort(
    (left, right) =>
      (left.severity === right.severity
        ? left.category.localeCompare(right.category)
        : left.severity === 'High'
          ? -1
          : 1) || left.summary.localeCompare(right.summary)
  );
}
