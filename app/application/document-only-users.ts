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
type Person<T> = {identity: Identity; organization: string; items: T[]; wordSets?: string[][]};
type Candidate<T> = {item: T; identity: Identity; organization: string; words?: string[]};

/** How many file names the source line of a person proposed from file names shows before it counts the rest. */
const shownFilenames = 3;
const compactName = (value: string) => value.toUpperCase().replace(/[^\p{L}\p{N}]/gu, '');
const organizationWords = (value: string) => value.split(/[^\p{L}\p{N}]+/u).filter(Boolean);
const pathSegments = (path: string) => path.replaceAll('\\', '/').split('/');
/** The name the file has on disk, which keeps a REWORK marker that `filename` leaves out. */
const onDiskName = (item: Document) => pathSegments(item.path).pop() || item.filename;
const privilegedKinds: readonly string[] = ['8140 Cert Memo', 'Privileged User Training Cert', 'DTA Training'];
const marksPrivileged = (filename: string) =>
  artifactKinds.some(kind => privilegedKinds.includes(kind) && filenameMatchesKind(filename, kind)) ||
  fileTokens(filename).has('PRIV') ||
  fileTokens(filename).has('DTA');
const comparableWords = (value: string) =>
  value
    .split(/[^\p{L}\p{N}'’]+/u)
    .map(comparablePersonName)
    .filter(Boolean);
const nameWords = (user: Identity) => comparableWords(`${user.last} ${user.first}`);

/**
 * Why the words at the start of a file name (the two read as the name, then the unknown words right after them) may
 * name `user` and not the person read from the first two: every word of the user's name is one of them
 * (`Mr_Doe_Jane`, `Doe_Roe_Jane`), or some of them in a row spell the user's name (`Mc_Doe_Jane` for McDoe, Jane).
 */
function fileWordsReason(wordSets: readonly string[][] | undefined, user: Identity) {
  const other = nameWords(user),
    spelled = [other.join(''), comparablePersonName(user.first + user.last)];
  if (other.length < 2) return undefined;
  for (const set of wordSets ?? []) {
    const words = comparableWords(set.join(' '));
    if (other.every(word => words.includes(word))) return 'The start of the file name holds every word of this name';
    for (let from = 0; from < words.length - 1; from++)
      for (let to = from + 2; to <= words.length; to++)
        if (spelled.includes(words.slice(from, to).join('')))
          return 'Words at the start of the file name, joined, give this name';
  }
  return undefined;
}

/**
 * Possible existing users for a proposed new user. Every proposal gets the checks of `possibleExistingUserMatches`.
 * A person read from a file name alone is also matched to a user when one of the two names holds every word of the
 * other and more: a file name gives one word for each name, so `Doe, Mary` can be the user `Doe, Mary Jane`, and
 * `Doe, Roe` can be `Doe-Roe, Jane`. When unknown words follow the name in the file name, `fileWordsReason` matches
 * the users those words may name.
 */
export function newUserPossibleMatches(
  item: Pick<SyncNewUser, 'record' | 'filenameOnly' | 'filenameWords'>,
  existing: MatchableUser[]
): PossibleUserMatch[] {
  const matches = possibleExistingUserMatches(item.record, existing);
  if (!item.filenameOnly) return matches;
  const found = new Set(matches.map(match => match.userId)),
    words = nameWords(item.record),
    organization = item.record.organization.trim().toUpperCase();
  for (const user of existing) {
    if (found.has(user.id)) continue;
    const other = nameWords(user),
      [shorter, longer] = words.length < other.length ? [words, other] : [other, words],
      reason =
        shorter.length !== longer.length && shorter.length && shorter.every(word => longer.includes(word))
          ? 'One name holds every word of the other name'
          : fileWordsReason(item.filenameWords, user);
    if (!reason) continue;
    matches.push({
      userId: user.id,
      label: `${user.last}, ${user.first} · ${user.organization} · ${accountStateLabel(user)}${user.email ? ` · ${user.email}` : ''}`,
      reason,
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
 * does not resemble another person proposed in this Sync, by its two names or by the unknown words after them.
 *
 * A name in an organization's place proposes nobody. The file's folder and its tag refuse either name, and the two
 * together in either order. Every other organization known here (one of `organizations`, of a proposed record, of a
 * person proposed from documents, or the folder of another file name read as a person) refuses the two names together,
 * and one name alone unless it is written with small letters that the organization is not written with: `Ng` beside
 * the organization `NG` is a person. The two names together are also refused as the first two words of any of these
 * organizations that has three words or more.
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
    candidates: Candidate<T>[] = [];
  for (const item of options.nameOnly ?? []) {
    const read = personFromIncompleteFilename(item.filename);
    if (!read) continue;
    const identity = {last: read.last, first: read.first},
      organization = options.organizationOf(item, identity);
    if (
      validOrganizationFolderName(organization) &&
      pathSegments(item.path)
        .slice(0, -1)
        .some(segment => segment.trim().toUpperCase() === organization.toUpperCase())
    )
      candidates.push({
        item,
        identity,
        organization,
        ...(read.wordsAfter ? {words: [...read.last.split(' '), read.first, ...read.wordsAfter]} : {})
      });
  }
  const systemOrganizations = [
    ...(options.organizations ?? []),
    ...(options.proposed ?? []).map(user => user.organization),
    ...[...people.values()].map(person => person.organization),
    ...candidates.map(candidate => candidate.organization)
  ];
  for (const {item, identity, organization, words} of candidates) {
    const {last, first} = identity,
      own = [organization, organizationFrom(item.filename) ?? ''],
      together = [compactName(last + first), compactName(first + last)],
      /** Written as the organization is, or with no small letter: the word is the organization, not a name. */
      writtenAs = (name: string, other: string) =>
        compactName(name) === compactName(other) &&
        (name.replace(/[^\p{L}\p{N}]/gu, '') === other.replace(/[^\p{L}\p{N}]/gu, '') || !/\p{Ll}/u.test(name));
    if (
      own.some(tag => [last, first].some(name => compactName(name) === compactName(tag))) ||
      systemOrganizations.some(tag => writtenAs(last, tag) || writtenAs(first, tag)) ||
      [...own, ...systemOrganizations].some(tag => {
        const tagWords = organizationWords(tag);
        return (
          together.includes(compactName(tag)) ||
          (tagWords.length > 2 && compactName(tagWords.slice(0, 2).join('')) === together[0])
        );
      })
    )
      continue;
    const key = identityOrganizationKey(last, first, organization),
      person = named.get(key);
    if (options.excluded(key) || people.has(key)) continue;
    if (person) {
      person.items.push(item);
      if (words) (person.wordSets ??= []).push(words);
    } else named.set(key, {identity, organization, items: [item], ...(words ? {wordSets: [words]} : {})});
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
    fromNames = new Map<Person<T>, SyncNewUser>();
  // People with a file that has no unknown word after the name go first, so a name shifted by such a word finds them.
  const order = [...named.values()],
    shifted = (person: Person<T>) => +(person.wordSets?.length === person.items.length);
  for (const person of [...order].sort((left, right) => shifted(left) - shifted(right))) {
    const user = record(person, false);
    if (
      possibleExistingUserMatches(user, lookAlikes, 1).length ||
      lookAlikes.some(other => fileWordsReason(person.wordSets, other))
    )
      continue;
    lookAlikes.push(user);
    const names = person.items.map(onDiskName),
      more = names.length - shownFilenames;
    fromNames.set(person, {
      id: user.id,
      record: user,
      source: `File name only, no document recorded: ${names.slice(0, shownFilenames).join('; ')}${more > 0 ? ` and ${String(more)} more` : ''}`,
      emailRequired: false,
      filenameOnly: true,
      ...(person.wordSets ? {filenameWords: person.wordSets} : {})
    });
  }
  return [...fromDocuments, ...order.flatMap(person => fromNames.get(person) ?? [])];
}
