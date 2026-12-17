import {migrateManifestPayload} from '../data-migrations';
import {isValidTimeZone} from '../compliance-time-zone';
import {decodeOrganizationContacts} from '../domain/organization-contacts';
import {decodePendingEvidenceMoves} from '../domain/pending-evidence-moves';
import {decodeSaarRequests} from '../domain/saar-requests';
import {decodeOrganizationNoticePolicies} from '../domain/organization-notice-policy';
import {decodeComplianceLog} from '../domain/compliance-log';
import {decodeTrainingCompletions} from '../domain/training-completions';
import {decodeAccountStatus} from '../domain/user-account-status';
import {canonicalArtifactKind, isArtifactKind} from '../filename-utils';
import {validManifestArtifactPath} from '../manifest-validation';
import {normalizePrivilegedTypes} from '../privileged-type-utils';
import {normalizeAffiliatedOrganizations} from '../affiliated-organization-utils';
import type {
  Artifact,
  ArtifactSource,
  ChangeRecord,
  ComplianceException,
  ExtractionSource,
  RecognitionAlias,
  SystemRecord,
  TrackerDatabase,
  UserExtractionProvenance,
  UserRecord
} from '../domain/tracker-models';

/**
 * The object test this decoder has always used (`!!value && typeof value === 'object'`). Arrays still pass, as
 * before, and are then refused by the field checks that follow. The fields are read as unknown and checked one by one.
 */
function objectLike(value: unknown): value is Record<string, unknown> {
  return !!value && typeof value === 'object';
}

function stringArray(value: unknown): value is string[] {
  return Array.isArray(value) && value.every(item => typeof item === 'string');
}
const boundedString = (value: unknown, max: number): value is string =>
  typeof value === 'string' && value.length <= max;
const optionalBoundedString = (value: unknown, max: number): value is string | undefined =>
  value === undefined || boundedString(value, max);
const artifactSources: readonly ArtifactSource[] = ['Manual Add', 'Manual Update', 'Sync'];
const isArtifactSource = (value: unknown): value is ArtifactSource => artifactSources.some(source => source === value);
const provenanceKeys = ['identity', 'organization', 'officialEmail', 'designation', 'accountType'] as const,
  provenanceSources: ExtractionSource[] = [
    'Filename',
    'Organization Folder',
    'SAAR AcroForm',
    'DD2875 XFA',
    'Selectable PDF Text',
    'Operator'
  ];
type ProvenanceKey = (typeof provenanceKeys)[number];
const isProvenanceKey = (key: string): key is ProvenanceKey => provenanceKeys.some(known => known === key);
const isExtractionSource = (value: unknown): value is ExtractionSource =>
  provenanceSources.some(source => source === value);
function decodeProvenance(value: unknown): UserExtractionProvenance | undefined {
  if (value === undefined) return {};
  if (!objectLike(value) || Array.isArray(value)) return;
  const raw = value,
    decoded: UserExtractionProvenance = {};
  for (const key of Object.keys(raw)) {
    if (!isProvenanceKey(key)) return;
    const entry = raw[key];
    if (!objectLike(entry) || Array.isArray(entry)) return;
    if (
      !isExtractionSource(entry.source) ||
      !boundedString(entry.detail, 500) ||
      !boundedString(entry.verifiedAtUtc, 50) ||
      Number.isNaN(Date.parse(entry.verifiedAtUtc)) ||
      !optionalBoundedString(entry.filename, 500)
    )
      return;
    decoded[key] = {
      source: entry.source,
      detail: entry.detail,
      verifiedAtUtc: entry.verifiedAtUtc,
      filename: entry.filename
    };
  }
  return decoded;
}

/** Decode and canonicalize an untrusted persisted tracker manifest. */
export function decodeTrackerManifest(value: unknown): TrackerDatabase | undefined {
  const migrated = migrateManifestPayload(value);
  if (!migrated) return;
  const raw = migrated;
  if (
    !Array.isArray(raw.systems) ||
    !Array.isArray(raw.users) ||
    !Array.isArray(raw.recognitionAliases) ||
    raw.systems.length > 1000 ||
    raw.users.length > 100000 ||
    raw.recognitionAliases.length > 100000
  )
    return;
  const systems: SystemRecord[] = [];
  for (const item of raw.systems) {
    if (!objectLike(item)) return;
    const s = item;
    if (
      !boundedString(s.id, 100) ||
      !boundedString(s.name, 200) ||
      !boundedString(s.type, 200) ||
      !boundedString(s.organization, 200) ||
      typeof s.archived !== 'boolean'
    )
      return;
    if (s.timeZone !== undefined && !isValidTimeZone(s.timeZone)) return;
    const organizationContacts =
      s.organizationContacts === undefined ? undefined : decodeOrganizationContacts(s.organizationContacts);
    if (s.organizationContacts !== undefined && !organizationContacts) return;
    const pendingEvidenceMoves =
      s.pendingEvidenceMoves === undefined ? undefined : decodePendingEvidenceMoves(s.pendingEvidenceMoves);
    if (s.pendingEvidenceMoves !== undefined && !pendingEvidenceMoves) return;
    const saarRequests = s.saarRequests === undefined ? undefined : decodeSaarRequests(s.saarRequests);
    if (s.saarRequests !== undefined && !saarRequests) return;
    const organizationNoticePolicies =
      s.organizationNoticePolicies === undefined
        ? undefined
        : decodeOrganizationNoticePolicies(s.organizationNoticePolicies);
    if (s.organizationNoticePolicies !== undefined && !organizationNoticePolicies) return;
    // R.A.P.T.O.R. keeps one system and has no archive, so a system an earlier release archived opens as active and is saved that way.
    systems.push({
      id: s.id,
      name: s.name,
      type: s.type,
      organization: s.organization,
      archived: false,
      ...(s.timeZone !== undefined ? {timeZone: s.timeZone} : {}),
      ...(organizationContacts ? {organizationContacts} : {}),
      ...(pendingEvidenceMoves?.length ? {pendingEvidenceMoves} : {}),
      ...(saarRequests?.length ? {saarRequests} : {}),
      ...(organizationNoticePolicies?.length ? {organizationNoticePolicies} : {})
    });
  }
  const ids = new Set(systems.map(system => system.id)),
    users: UserRecord[] = [];
  for (const item of raw.users) {
    if (!objectLike(item)) return;
    const u = item;
    // A local const, so the validUsernames check below narrows it to string[] | undefined.
    const storedUsernames = u.privilegedUsernames;
    const validUsernames =
      storedUsernames === undefined ||
      (stringArray(storedUsernames) &&
        storedUsernames.length <= 50 &&
        storedUsernames.every(username => username.length <= 200));
    if (
      !boundedString(u.id, 100) ||
      !boundedString(u.systemId, 100) ||
      !ids.has(u.systemId) ||
      !boundedString(u.organization, 200) ||
      !stringArray(u.affiliatedOrganizations) ||
      u.affiliatedOrganizations.length > 50 ||
      u.affiliatedOrganizations.some(value => value.length > 200) ||
      !boundedString(u.last, 100) ||
      !boundedString(u.first, 100) ||
      !boundedString(u.middle, 10) ||
      !boundedString(u.email, 254) ||
      typeof u.disabled !== 'boolean' ||
      !stringArray(u.roles) ||
      u.roles.length > 20 ||
      u.roles.some(role => !['General', 'Privileged', 'DTA'].includes(role)) ||
      !validUsernames ||
      !stringArray(u.privilegedTypes) ||
      u.privilegedTypes.length > 50 ||
      u.privilegedTypes.some(type => type.length > 200) ||
      !Array.isArray(u.artifacts) ||
      u.artifacts.length > 100
    )
      return;
    const artifacts: Artifact[] = [];
    for (const artifact of u.artifacts) {
      if (!objectLike(artifact)) return;
      const a = artifact;
      if (!boundedString(a.kind, 100) || !boundedString(a.filename, 500)) return;
      if (
        (a.sha256 !== undefined && (typeof a.sha256 !== 'string' || !/^[a-f0-9]{64}$/i.test(a.sha256))) ||
        (a.path !== undefined && !validManifestArtifactPath(a.path)) ||
        !optionalBoundedString(a.storedAt, 50) ||
        !optionalBoundedString(a.storedBy, 500) ||
        (a.source !== undefined && !isArtifactSource(a.source))
      )
        return;
      if (
        !optionalBoundedString(a.recognitionAliasId, 100) ||
        (a.recognitionReviewRequired !== undefined && typeof a.recognitionReviewRequired !== 'boolean')
      )
        return;
      artifacts.push({
        kind: canonicalArtifactKind(a.kind),
        filename: a.filename,
        sha256: a.sha256,
        path: a.path,
        storedAt: a.storedAt,
        storedBy: a.storedBy,
        source: a.source,
        recognitionAliasId: a.recognitionAliasId,
        recognitionReviewRequired: a.recognitionReviewRequired
      });
    }
    const legacyDta = u.roles.includes('DTA'),
      roles = Array.from(new Set(u.roles.map(role => (role === 'DTA' ? 'Privileged' : role)))),
      privilegedUsernames = roles.includes('Privileged') ? (storedUsernames ?? []) : [],
      derivedTypes = normalizePrivilegedTypes(
        privilegedUsernames.map(value => {
          const separator = value.lastIndexOf('_');
          return separator > 0 && separator < value.length - 1 ? value.slice(separator + 1) : '';
        })
      ),
      privilegedTypes = roles.includes('Privileged')
        ? normalizePrivilegedTypes([...u.privilegedTypes, ...derivedTypes, ...(legacyDta ? ['DTA'] : [])])
        : [];
    const changes =
      Array.isArray(u.changes) && u.changes.length <= 10000
        ? u.changes.filter(
            (change: unknown): change is ChangeRecord =>
              objectLike(change) &&
              boundedString(change.timestamp, 50) &&
              boundedString(change.actor, 500) &&
              boundedString(change.action, 500) &&
              boundedString(change.description, 500) &&
              stringArray(change.rolesBefore) &&
              change.rolesBefore.length <= 20 &&
              stringArray(change.rolesAfter) &&
              change.rolesAfter.length <= 20 &&
              stringArray(change.files) &&
              change.files.length <= 100
          )
        : [];
    const exceptions =
      Array.isArray(u.exceptions) && u.exceptions.length <= 1000
        ? u.exceptions
            .filter(
              (exception: unknown): exception is ComplianceException =>
                objectLike(exception) &&
                boundedString(exception.id, 100) &&
                boundedString(exception.artifact, 100) &&
                isArtifactKind(canonicalArtifactKind(exception.artifact)) &&
                boundedString(exception.reason, 500) &&
                boundedString(exception.approvedBy, 200) &&
                boundedString(exception.createdAt, 50) &&
                boundedString(exception.createdBy, 500) &&
                typeof exception.expiresOn === 'string' &&
                /^\d{4}-\d{2}-\d{2}$/.test(exception.expiresOn) &&
                (exception.revokedAt === undefined || boundedString(exception.revokedAt, 50)) &&
                (exception.revokedBy === undefined || boundedString(exception.revokedBy, 500))
            )
            .map(exception => ({...exception, artifact: canonicalArtifactKind(exception.artifact)}))
        : [];
    const extractionProvenance = decodeProvenance(u.extractionProvenance);
    if (!extractionProvenance) return;
    const complianceLog = u.complianceLog === undefined ? undefined : decodeComplianceLog(u.complianceLog);
    if (u.complianceLog !== undefined && !complianceLog) return;
    const trainingCompletions =
      u.trainingCompletions === undefined ? undefined : decodeTrainingCompletions(u.trainingCompletions);
    if (u.trainingCompletions !== undefined && !trainingCompletions) return;
    // An invalid account status (another value, or set on a disabled record) is dropped here, not refused. The launcher
    // refuses such a records file when it opens or saves it, so this applies only to payloads that did not pass through it.
    const accountStatus = decodeAccountStatus(u.accountStatus, u.disabled);
    users.push({
      id: u.id,
      systemId: u.systemId,
      organization: u.organization,
      affiliatedOrganizations: normalizeAffiliatedOrganizations(u.affiliatedOrganizations),
      last: u.last,
      first: u.first,
      middle: u.middle,
      email: u.email,
      disabled: u.disabled,
      roles,
      privilegedUsernames,
      privilegedTypes,
      artifacts,
      extractionProvenance,
      changes,
      exceptions,
      ...(complianceLog?.length ? {complianceLog} : {}),
      ...(trainingCompletions?.length ? {trainingCompletions} : {}),
      ...(accountStatus ? {accountStatus} : {})
    });
  }
  const recognitionAliases: RecognitionAlias[] = [];
  for (const item of raw.recognitionAliases) {
    if (!objectLike(item)) return;
    const alias = item;
    if (
      !boundedString(alias.id, 100) ||
      !boundedString(alias.systemId, 100) ||
      !ids.has(alias.systemId) ||
      !boundedString(alias.normalizedPattern, 1000) ||
      !boundedString(alias.organization, 200) ||
      !boundedString(alias.operator, 500) ||
      !boundedString(alias.createdAtUtc, 50) ||
      Number.isNaN(Date.parse(alias.createdAtUtc)) ||
      !boundedString(alias.originalFilename, 500) ||
      !stringArray(alias.affectedFilenames) ||
      alias.affectedFilenames.length > 100 ||
      !alias.affectedFilenames.every(value => boundedString(value, 500)) ||
      !optionalBoundedString(alias.userId, 100) ||
      !optionalBoundedString(alias.artifactKind, 100) ||
      (alias.revokedAtUtc !== undefined &&
        (!boundedString(alias.revokedAtUtc, 50) || Number.isNaN(Date.parse(alias.revokedAtUtc)))) ||
      !optionalBoundedString(alias.revokedBy, 500)
    )
      return;
    if (alias.userId && !users.some(user => user.id === alias.userId && user.systemId === alias.systemId)) return;
    recognitionAliases.push({
      id: alias.id,
      systemId: alias.systemId,
      normalizedPattern: alias.normalizedPattern,
      organization: alias.organization,
      userId: alias.userId,
      artifactKind: alias.artifactKind ? canonicalArtifactKind(alias.artifactKind) : undefined,
      operator: alias.operator,
      createdAtUtc: alias.createdAtUtc,
      originalFilename: alias.originalFilename,
      affectedFilenames: [...alias.affectedFilenames],
      revokedAtUtc: alias.revokedAtUtc,
      revokedBy: alias.revokedBy
    });
  }
  return {systems, users, recognitionAliases};
}

// The old built-in demo systems. Each one always had both this id and this name, so a system counts as demo
// data only when its id and name match the same pair. A real system gets a random UUID id, so it is never
// removed just because the operator gave it the same name as a demo system.
const demoSystemNamesById: ReadonlyMap<string, string> = new Map([
  ['atlas', 'Atlas Operations Network'],
  ['sentinel', 'Sentinel Records Environment'],
  ['legacy', 'Legacy Personnel Portal']
]);

export function stripDemoData(data: TrackerDatabase): TrackerDatabase {
  const demoSystemIds = new Set(
      data.systems.filter(system => demoSystemNamesById.get(system.id) === system.name).map(system => system.id)
    ),
    systems = data.systems.filter(system => !demoSystemIds.has(system.id)),
    validSystems = new Set(systems.map(system => system.id)),
    users = data.users.filter(user => validSystems.has(user.systemId) && !['u1', 'u2', 'u3', 'u4'].includes(user.id));
  return {
    systems,
    users,
    recognitionAliases: data.recognitionAliases.filter(alias => validSystems.has(alias.systemId))
  };
}
