import type {UserRecord} from '../domain/tracker-models.ts';
import type {SyncNewUser} from '../tracker-workflow-types.ts';
import {validOrganizationFolderName} from '../document-renamer-utils.ts';
import {
  artifactKinds,
  filenameMatchesKind,
  fileTokens,
  identityFromFilename,
  organizationFrom,
  personFromIncompleteFilename
} from '../filename-utils.ts';
import {extractionField, filenameExtractionProvenance} from './extraction-provenance.ts';
import {newestMatch} from '../user-status-utils.ts';
import {accountStateLabel} from '../domain/user-account-status.ts';
import {identityOrganizationKey} from './user-identity-duplicate.ts';
import {
  comparablePersonName,
  possibleExistingUserMatches,
  type MatchableUser,
  type PossibleUserMatch
} from './user-match-service.ts';

type Document = {filename: string; path: string};
type Identity = {last: string; first: string};
type Person<T> = {identity: Identity; organization: string; items: T[]};

/** How many file names the source line of a person proposed from file names shows before it counts the rest. */
const shownFilenames = 3;
const compactName = (value: string) => value.toUpperCase().replace(/[^\p{L}\p{N}]/gu, '');
const pathSegments = (path: string) => path.replaceAll('\\', '/').split('/');
/** The name the file has on disk, which keeps a REWORK marker that `filename` leaves out. */
const onDiskName = (item: Document) => pathSegments(item.path).pop() || item.filename;
const privilegedKinds: readonly string[] = ['8140 Cert Memo', 'Privileged User Training Cert', 'DTA Training'];
const marksPrivileged = (filename: string) =>
  artifactKinds.some(kind => privilegedKinds.includes(kind) && filenameMatchesKind(filename, kind)) ||
  fileTokens(filename).has('PRIV') ||
  fileTokens(filename).has('DTA');
const nameWords = (user: Identity) =>
  `${user.last} ${user.first}`
    .split(/[^\p{L}\p{N}'’]+/u)
    .map(comparablePersonName)
    .filter(Boolean);

/**
 * Possible existing users for a proposed new user. Every proposal gets the checks of `possibleExistingUserMatches`.
 * A person read from a file name alone is also matched to a user when one of the two names holds every word of the
 * other and more: a file name gives one word for each name, so `Doe, Mary` can be the user `Doe, Mary Jane`, and
 * `Doe, Roe` can be `Doe-Roe, Jane`.
 */
export function newUserPossibleMatches(
  item: Pick<SyncNewUser, 'record' | 'filenameOnly'>,
  existing: MatchableUser[]
): PossibleUserMatch[] {
  const matches = possibleExistingUserMatches(item.record, existing);
  if (!item.filenameOnly) return matches;
  const found = new Set(matches.map(match => match.userId)),
    words = nameWords(item.record),
    organization = item.record.organization.trim().toUpperCase();
  for (const user of existing) {
    const other = nameWords(user),
      [shorter, longer] = words.length < other.length ? [words, other] : [other, words];
    if (found.has(user.id) || shorter.length === longer.length || !shorter.length) continue;
    if (!shorter.every(word => longer.includes(word))) continue;
    matches.push({
      userId: user.id,
      label: `${user.last}, ${user.first} · ${user.organization} · ${accountStateLabel(user)}${user.email ? ` · ${user.email}` : ''}`,
      reason: 'One name holds every word of the other name',
      score: user.organization.trim().toUpperCase() === organization ? 80 : 76
    });
  }
  return matches;
}

/**
 * New users proposed without a SAAR, one for each person and organization folder.
 *
 * From supporting documents: the record holds the newest document of each type, whatever its date, and no SAAR or
 * Official Email, so both show as Missing. `evidence` has passed the filename gate, which refuses a future date.
 *
 * From file names alone (`nameOnly`): the record holds no document at all, because those files fail the filename gate
 * and are not recorded. A person is proposed this way only when the name reads as a Last and First Name, the
 * organization is a folder on the file's path, no document-based proposal exists for the same person, and the name
 * does not resemble another person proposed in this Sync. Neither name, nor the two together in either order, may be
 * an organization: the file's folder, its tag, one of `organizations`, or the organization of a proposed record.
 */
export function documentOnlyUsers<T extends Document>(
  evidence: readonly T[],
  options: {
    systemId: string;
    newId: () => string;
    organizationOf: (item: T, identity: Identity) => string;
    /** Whether Sync must not propose the person with this identityOrganizationKey. */
    excluded: (key: string) => boolean;
    /** Readable PDFs whose names fail the filename gate (REWORK-marked ones included, under their unmarked name). */
    nameOnly?: readonly T[];
    /** Records already proposed in this Sync, so a look-alike read from a file name is held back. */
    proposed?: readonly Pick<UserRecord, 'last' | 'first' | 'email' | 'organization'>[];
    /** Organizations of the system's users. A file name that has one in a name position proposes nobody. */
    organizations?: readonly string[];
  }
): SyncNewUser[] {
  const people = new Map<string, Person<T>>();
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
  const named = new Map<string, Person<T>>(),
    systemTags = [
      ...(options.organizations ?? []),
      ...(options.proposed ?? []).map(user => user.organization),
      ...[...people.values()].map(person => person.organization)
    ].map(compactName);
  for (const item of options.nameOnly ?? []) {
    const identity = personFromIncompleteFilename(item.filename);
    if (!identity) continue;
    const organization = options.organizationOf(item, identity),
      tags = [...systemTags, compactName(organization), compactName(organizationFrom(item.filename) ?? '')],
      {last, first} = identity;
    if (
      !validOrganizationFolderName(organization) ||
      !pathSegments(item.path)
        .slice(0, -1)
        .some(segment => segment.trim().toUpperCase() === organization.toUpperCase()) ||
      [last, first, last + first, first + last].some(name => tags.includes(compactName(name)))
    )
      continue;
    const key = identityOrganizationKey(identity.last, identity.first, organization),
      person = named.get(key);
    if (options.excluded(key) || people.has(key)) continue;
    if (person) person.items.push(item);
    else named.set(key, {identity, organization, items: [item]});
  }
  const record = ({identity, organization, items}: Person<T>, recorded: boolean): UserRecord => {
    const kinds = artifactKinds.filter(
        kind => kind !== 'SAAR' && items.some(item => filenameMatchesKind(item.filename, kind))
      ),
      hasToken = (token: string) => items.some(item => fileTokens(item.filename).has(token)),
      roleItem = items.find(item => marksPrivileged(item.filename)),
      [firstItem] = items,
      firstFilename = firstItem?.filename ?? '',
      firstOnDisk = firstItem ? onDiskName(firstItem) : '';
    return {
      id: options.newId(),
      systemId: options.systemId,
      organization,
      affiliatedOrganizations: [],
      last: identity.last,
      first: identity.first,
      middle: '',
      email: '',
      disabled: false,
      roles: [roleItem ? 'Privileged' : 'General'],
      privilegedUsernames: [],
      privilegedTypes: hasToken('DTA') ? ['DTA'] : [],
      artifacts: recorded
        ? kinds.flatMap(kind => {
            const newest = newestMatch(items, kind, item => item.filename);
            return newest ? [{kind, filename: newest.filename, path: newest.path}] : [];
          })
        : [],
      extractionProvenance: recorded
        ? filenameExtractionProvenance(firstFilename)
        : {
            ...filenameExtractionProvenance(
              firstOnDisk,
              'Last and First Name read from a file name that does not pass the file name check; the file is not recorded.'
            ),
            accountType: roleItem
              ? extractionField(
                  'Filename',
                  'Privileged account role inferred from this file name, which the file name check refused.',
                  onDiskName(roleItem)
                )
              : extractionField(
                  'Filename',
                  `General account role: ${items.length === 1 ? 'this file name does not mark' : `none of this person's ${String(items.length)} refused file names marks`} a privileged account.`,
                  firstOnDisk
                )
          },
      changes: [],
      exceptions: []
    };
  };
  const fromDocuments = [...people.values()].map((person): SyncNewUser => {
    const user = record(person, true);
    return {
      id: user.id,
      record: user,
      source: `Supporting evidence: ${user.artifacts.map(artifact => artifact.filename).join('; ')}`,
      emailRequired: false
    };
  });
  const lookAlikes: MatchableUser[] = [...(options.proposed ?? []), ...fromDocuments.map(item => item.record)].map(
      (user, index) => ({...user, id: `proposed-${String(index)}`, disabled: false, accountStatus: undefined})
    ),
    fromNames: SyncNewUser[] = [];
  for (const person of named.values()) {
    const user = record(person, false);
    if (possibleExistingUserMatches(user, lookAlikes, 1).length) continue;
    lookAlikes.push(user);
    const names = person.items.map(onDiskName),
      more = names.length - shownFilenames;
    fromNames.push({
      id: user.id,
      record: user,
      source: `File name only, no document recorded: ${names.slice(0, shownFilenames).join('; ')}${more > 0 ? ` and ${String(more)} more` : ''}`,
      emailRequired: false,
      filenameOnly: true
    });
  }
  return [...fromDocuments, ...fromNames];
}
