import {migrateManifestPayload} from '../data-migrations';
import {isValidTimeZone} from '../compliance-time-zone';
import {decodeOrganizationContacts} from '../domain/organization-contacts';
import {decodePendingEvidenceMoves} from '../domain/pending-evidence-moves';
import {decodeSaarRequests} from '../domain/saar-requests';
import {decodeOrganizationNoticePolicies} from '../domain/organization-notice-policy';
import {decodeComplianceLog} from '../domain/compliance-log';
import {decodeTrainingCompletions} from '../domain/training-completions';
import {artifactKinds, canonicalArtifactKind} from '../filename-utils';
import {validManifestArtifactPath} from '../manifest-validation';
import {normalizePrivilegedTypes} from '../privileged-type-utils';
import {normalizeAffiliatedOrganizations} from '../affiliated-organization-utils';
import type {
  Artifact,
  ChangeRecord,
  ComplianceException,
  ExtractionSource,
  FieldProvenance,
  RecognitionAlias,
  SystemRecord,
  TrackerDatabase,
  UserExtractionProvenance,
  UserRecord
} from '../domain/tracker-models';

function stringArray(value: unknown): value is string[] {
  return Array.isArray(value) && value.every(item => typeof item === 'string');
}
const boundedString = (value: unknown, max: number): value is string =>
  typeof value === 'string' && value.length <= max;
const provenanceKeys = ['identity', 'organization', 'officialEmail', 'designation', 'accountType'] as const,
  provenanceSources: ExtractionSource[] = [
    'Filename',
    'Organization Folder',
    'SAAR AcroForm',
    'DD2875 XFA',
    'Selectable PDF Text',
    'Operator'
  ];
function decodeProvenance(value: unknown): UserExtractionProvenance | undefined {
  if (value === undefined) return {};
  if (!value || typeof value !== 'object' || Array.isArray(value)) return;
  const raw = value as Record<string, unknown>,
    decoded: UserExtractionProvenance = {};
  for (const key of Object.keys(raw)) {
    if (!provenanceKeys.includes(key as (typeof provenanceKeys)[number])) return;
    const item = raw[key];
    if (!item || typeof item !== 'object' || Array.isArray(item)) return;
    const entry = item as Partial<FieldProvenance>;
    if (
      !provenanceSources.includes(entry.source as ExtractionSource) ||
      !boundedString(entry.detail, 500) ||
      !boundedString(entry.verifiedAtUtc, 50) ||
      Number.isNaN(Date.parse(entry.verifiedAtUtc)) ||
      (entry.filename !== undefined && !boundedString(entry.filename, 500))
    )
      return;
    decoded[key as (typeof provenanceKeys)[number]] = {
      source: entry.source as ExtractionSource,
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
  const raw = migrated as {systems?: unknown; users?: unknown; recognitionAliases?: unknown};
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
    if (!item || typeof item !== 'object') return;
    const s = item as Partial<SystemRecord>;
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
    if (!item || typeof item !== 'object') return;
    const u = item as Partial<UserRecord>;
    const validUsernames =
      u.privilegedUsernames === undefined ||
      (stringArray(u.privilegedUsernames) &&
        u.privilegedUsernames.length <= 50 &&
        u.privilegedUsernames.every(username => username.length <= 200));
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
      if (!artifact || typeof artifact !== 'object') return;
      const a = artifact as Partial<Artifact>;
      if (!boundedString(a.kind, 100) || !boundedString(a.filename, 500)) return;
      if (
        (a.sha256 !== undefined && (typeof a.sha256 !== 'string' || !/^[a-f0-9]{64}$/i.test(a.sha256))) ||
        (a.path !== undefined && !validManifestArtifactPath(a.path)) ||
        (a.storedAt !== undefined && !boundedString(a.storedAt, 50)) ||
        (a.storedBy !== undefined && !boundedString(a.storedBy, 500)) ||
        (a.source !== undefined && !['Manual Add', 'Manual Update', 'Sync'].includes(a.source))
      )
        return;
      if (
        (a.recognitionAliasId !== undefined && !boundedString(a.recognitionAliasId, 100)) ||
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
      privilegedUsernames = roles.includes('Privileged') ? (u.privilegedUsernames ?? []) : [],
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
            (change): change is ChangeRecord =>
              !!change &&
              typeof change === 'object' &&
              boundedString((change as ChangeRecord).timestamp, 50) &&
              boundedString((change as ChangeRecord).actor, 500) &&
              boundedString((change as ChangeRecord).action, 500) &&
              boundedString((change as ChangeRecord).description, 500) &&
              stringArray((change as ChangeRecord).rolesBefore) &&
              (change as ChangeRecord).rolesBefore.length <= 20 &&
              stringArray((change as ChangeRecord).rolesAfter) &&
              (change as ChangeRecord).rolesAfter.length <= 20 &&
              stringArray((change as ChangeRecord).files) &&
              (change as ChangeRecord).files.length <= 100
          )
        : [];
    const exceptions =
      Array.isArray(u.exceptions) && u.exceptions.length <= 1000
        ? u.exceptions
            .filter(
              (exception): exception is ComplianceException =>
                !!exception &&
                typeof exception === 'object' &&
                boundedString((exception as ComplianceException).id, 100) &&
                boundedString((exception as ComplianceException).artifact, 100) &&
                artifactKinds.includes(canonicalArtifactKind((exception as ComplianceException).artifact)) &&
                boundedString((exception as ComplianceException).reason, 500) &&
                boundedString((exception as ComplianceException).approvedBy, 200) &&
                boundedString((exception as ComplianceException).createdAt, 50) &&
                boundedString((exception as ComplianceException).createdBy, 500) &&
                /^\d{4}-\d{2}-\d{2}$/.test((exception as ComplianceException).expiresOn) &&
                ((exception as ComplianceException).revokedAt === undefined ||
                  boundedString((exception as ComplianceException).revokedAt, 50)) &&
                ((exception as ComplianceException).revokedBy === undefined ||
                  boundedString((exception as ComplianceException).revokedBy, 500))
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
      ...(trainingCompletions?.length ? {trainingCompletions} : {})
    });
  }
  const recognitionAliases: RecognitionAlias[] = [];
  for (const item of raw.recognitionAliases) {
    if (!item || typeof item !== 'object') return;
    const alias = item as Partial<RecognitionAlias>;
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
      !Array.isArray(alias.affectedFilenames) ||
      alias.affectedFilenames.length > 100 ||
      !alias.affectedFilenames.every(value => boundedString(value, 500)) ||
      (alias.userId !== undefined && !boundedString(alias.userId, 100)) ||
      (alias.artifactKind !== undefined && !boundedString(alias.artifactKind, 100)) ||
      (alias.revokedAtUtc !== undefined &&
        (!boundedString(alias.revokedAtUtc, 50) || Number.isNaN(Date.parse(alias.revokedAtUtc)))) ||
      (alias.revokedBy !== undefined && !boundedString(alias.revokedBy, 500))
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

export function stripDemoData(data: TrackerDatabase): TrackerDatabase {
  const demoSystemIds = new Set(
      data.systems
        .filter(
          system =>
            ['atlas', 'sentinel', 'legacy'].includes(system.id) ||
            ['Atlas Operations Network', 'Sentinel Records Environment', 'Legacy Personnel Portal'].includes(
              system.name
            )
        )
        .map(system => system.id)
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
