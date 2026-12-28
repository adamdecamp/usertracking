import type {UserRecord} from '../domain/tracker-models.ts';
import type {SyncNewUser} from '../tracker-workflow-types.ts';
import {artifactKinds, filenameMatchesKind, fileTokens, identityFromFilename} from '../filename-utils.ts';
import {filenameExtractionProvenance} from './extraction-provenance.ts';
import {newestMatch} from '../user-status-utils.ts';
import {identityOrganizationKey} from './user-identity-duplicate.ts';

type Document = {filename: string; path: string};

/**
 * New users proposed from supporting documents alone, one for each person and organization folder. The record holds the
 * newest document of each type, whatever its date, and no SAAR or Official Email, so both show as Missing. `evidence`
 * has passed the filename gate, which refuses a future date.
 */
export function documentOnlyUsers<T extends Document>(
  evidence: readonly T[],
  options: {
    systemId: string;
    newId: () => string;
    organizationOf: (item: T, identity: {last: string; first: string}) => string;
    /** Whether Sync must not propose the person with this identityOrganizationKey. */
    excluded: (key: string) => boolean;
  }
): SyncNewUser[] {
  const people = new Map<string, {identity: {last: string; first: string}; organization: string; items: T[]}>();
  for (const item of evidence) {
    const identity = identityFromFilename(item.filename);
    if (!identity || !artifactKinds.some(kind => kind !== 'SAAR' && filenameMatchesKind(item.filename, kind))) continue;
    const organization = options.organizationOf(item, identity),
      key = identityOrganizationKey(identity.last, identity.first, organization),
      person = people.get(key);
    if (options.excluded(key)) continue;
    if (person) person.items.push(item);
    else people.set(key, {identity, organization, items: [item]});
  }
  return [...people.values()].map(({identity, organization, items}) => {
    const kinds = artifactKinds.filter(
        kind => kind !== 'SAAR' && items.some(item => filenameMatchesKind(item.filename, kind))
      ),
      hasToken = (token: string) => items.some(item => fileTokens(item.filename).has(token)),
      privileged =
        kinds.some(kind => ['8140 Cert Memo', 'Privileged User Training Cert', 'DTA Training'].includes(kind)) ||
        hasToken('PRIV') ||
        hasToken('DTA'),
      record: UserRecord = {
        id: options.newId(),
        systemId: options.systemId,
        organization,
        affiliatedOrganizations: [],
        last: identity.last,
        first: identity.first,
        middle: '',
        email: '',
        disabled: false,
        roles: [privileged ? 'Privileged' : 'General'],
        privilegedUsernames: [],
        privilegedTypes: hasToken('DTA') ? ['DTA'] : [],
        artifacts: kinds.flatMap(kind => {
          const newest = newestMatch(items, kind, item => item.filename);
          return newest ? [{kind, filename: newest.filename, path: newest.path}] : [];
        }),
        extractionProvenance: filenameExtractionProvenance(items[0]?.filename ?? ''),
        changes: [],
        exceptions: []
      };
    return {
      id: record.id,
      record,
      source: `Supporting evidence: ${record.artifacts.map(artifact => artifact.filename).join('; ')}`,
      emailRequired: false
    };
  });
}
