import {assertNever} from './assert-never.ts';
import {normalizePrivilegedType} from './privileged-type-utils.ts';

export const agreementArtifactKind = 'User Agreement';
/** The evidence kinds the app tracks, in display order. Stored records may still hold legacy names: see canonicalArtifactKind. */
export const artifactKinds = [
  'SAAR',
  'DoD Cyber Cert',
  agreementArtifactKind,
  '8140 Cert Memo',
  'Privileged User Training Cert',
  'DTA Training'
] as const;
export type ArtifactKind = (typeof artifactKinds)[number];
const artifactKindSet: ReadonlySet<string> = new Set(artifactKinds);
/** True only for an exact tracked kind; legacy names and other spellings go through canonicalArtifactKind first. */
export const isArtifactKind = (value: string): value is ArtifactKind => artifactKindSet.has(value);
const legacyAgreementKinds = new Set(['GEN USER AGREEMENT', 'GEN AND PRIV AGREEMENT']);
export const canonicalArtifactKind = (kind: string) => {
  const normalized = kind.trim().toUpperCase();
  if (legacyAgreementKinds.has(normalized)) return agreementArtifactKind;
  if (normalized === 'DTA TRAINING CERT') return 'DTA Training';
  if (normalized === '8140 CERTIFICATION MEMO') return '8140 Cert Memo';
  if (normalized === 'PRIVILEGED USER TRAINING') return 'Privileged User Training Cert';
  return artifactKinds.find(value => value.toUpperCase() === normalized) ?? kind;
};
/** The tracked kind a stored or typed name stands for (legacy names included), or undefined when it is not one. */
export function knownArtifactKind(kind: string): ArtifactKind | undefined {
  const canonical = canonicalArtifactKind(kind);
  return isArtifactKind(canonical) ? canonical : undefined;
}
export function artifactStorageFolder(kind: string) {
  const canonical = knownArtifactKind(kind);
  if (canonical === undefined) return undefined;
  switch (canonical) {
    case 'SAAR':
      return 'SAAR';
    case 'DoD Cyber Cert':
      return 'DoD Cyber Cert';
    case agreementArtifactKind:
      return 'User Agreement';
    case '8140 Cert Memo':
      return '8140 Certification Memo';
    case 'Privileged User Training Cert':
      return 'Privileged User Training';
    case 'DTA Training':
      return 'DTA Training';
    default:
      return assertNever(canonical);
  }
}
const months = ['JAN', 'FEB', 'MAR', 'APR', 'MAY', 'JUN', 'JUL', 'AUG', 'SEP', 'OCT', 'NOV', 'DEC'];
const monthSpellings = [
  ['JAN', 'JANUARY', 'JANURARY'],
  ['FEB', 'FEBRUARY', 'FEBUARY', 'FEBURARY', 'FEBRURARY'],
  ['MAR', 'MARCH', 'MARH'],
  ['APR', 'APRIL', 'APRL'],
  ['MAY'],
  ['JUN', 'JUNE'],
  ['JUL', 'JULY', 'JLY'],
  ['AUG', 'AUGUST', 'AGU', 'AGUST'],
  ['SEP', 'SEPT', 'SEPTEMBER', 'SEPEMBER', 'SEPTMBER', 'SEPTEMER', 'SEPTEBER', 'SEPTMEBER', 'SEPTEMEBER'],
  ['OCT', 'OCTOBER', 'OCTBER', 'OCTOBR'],
  ['NOV', 'NOVEMBER', 'NOVMBER', 'NOVEMER', 'NOVEMEBER'],
  ['DEC', 'DECEMBER', 'DECMBER', 'DECEMER', 'DECEMEBER']
] as const;
const monthAliases = new Map<string, number>(
    monthSpellings.flatMap((spellings, index) => spellings.map(spelling => [spelling, index + 1] as const))
  ),
  monthNamePattern = [...monthAliases.keys()].sort((left, right) => right.length - left.length).join('|');
const clean = (value: string, max = 500) =>
  value
    .replace(/[\r\n\u0000-\u001f\u007f]/g, ' ')
    .trim()
    .slice(0, max);
const documentTitleIdentityWords = new Set([
  'ACCESS',
  'AGREEMENT',
  'AWARENESS',
  'CERTIFICATE',
  'CHALLENGE',
  'COMPLETION',
  'COURSE',
  'CYBER',
  'DOD',
  'GENERAL',
  'INFORMATION',
  'NAME',
  'PRIVILEGED',
  'REQUEST',
  'SECURITY',
  'SYSTEM',
  'TRAINING',
  'USER'
]);
type DateMatch = {
  date: Date;
  start: number;
  end: number;
  normalized: string;
  defaultFormat: boolean;
  ambiguous?: boolean;
};
// Large systems pass well over 20,000 distinct filenames in one directory pass, so the limit leaves room for them.
const filenameCacheLimit = 100000,
  dateCache = new Map<string, DateMatch | null>(),
  tokenListCache = new Map<string, string[]>(),
  tokenSetCache = new Map<string, Set<string>>(),
  compactCache = new Map<string, string>(),
  organizationCache = new Map<string, string | null>(),
  identityCache = new Map<string, {last: string; first: string} | null>(),
  artifactKindCache = new Map<string, ArtifactKind | null>();
// At the limit the oldest entry is dropped (a Map keeps insertion order), so a full pass never empties the cache.
function remember<K, V>(cache: Map<K, V>, key: K, value: V) {
  if (cache.size >= filenameCacheLimit) cache.delete(cache.keys().next().value as K);
  cache.set(key, value);
  return value;
}

export const fileTokenList = (value: string) =>
  tokenListCache.get(value) ??
  remember(
    tokenListCache,
    value,
    value
      .toUpperCase()
      .split(/[^A-Z0-9]+/)
      .filter(Boolean)
  );
export const fileTokens = (value: string) =>
  tokenSetCache.get(value) ?? remember(tokenSetCache, value, new Set(fileTokenList(value)));
const compactFilename = (value: string) =>
  compactCache.get(value) ?? remember(compactCache, value, value.toUpperCase().replace(/[^A-Z0-9]+/g, ''));

const calendarDate = (year: number, month: number, day: number) => {
  const date = new Date(Date.UTC(year, month - 1, day));
  return year >= 1900 &&
    year <= 2099 &&
    date.getUTCFullYear() === year &&
    date.getUTCMonth() === month - 1 &&
    date.getUTCDate() === day
    ? date
    : undefined;
};
const ordinalDate = (year: number, dayOfYear: number) => {
  if (year < 1900 || year > 2099 || dayOfYear < 1 || dayOfYear > 366) return;
  const date = new Date(Date.UTC(year, 0, dayOfYear));
  return date.getUTCFullYear() === year ? date : undefined;
};
const monthNumber = (value: string) => (/^\d+$/.test(value) ? +value : (monthAliases.get(value.toUpperCase()) ?? 0));
const fourDigitYear = (value: string) => (value.length === 2 ? (+value >= 70 ? 1900 + +value : 2000 + +value) : +value);
/** A capture group that is not optional always participates in a match; a miss means the pattern and its caller disagree. */
export function requiredGroup(match: RegExpMatchArray, index: number) {
  const value = match[index];
  if (value === undefined) throw new Error(`Capture group ${String(index)} did not participate in the match.`);
  return value;
}
function computeDateMatch(filename: string): DateMatch | undefined {
  const value = filename.toUpperCase(),
    candidates: DateMatch[] = [];
  // Numeric month/day values are locale-dependent when both values are 1-12.
  // They must be resolved by an operator rather than silently interpreted as US order.
  if (
    [
      ...value.matchAll(/(?:^|[^A-Z0-9])(0?[1-9]|1[0-2])[-_. ](0?[1-9]|1[0-2])[-_. ]((?:19|20)\d{2})(?=$|[^A-Z0-9])/g)
    ].some(match => match[1] !== match[2])
  )
    return;
  // One separator class (not \s*[:#_-]*\s*) keeps this linear on long runs of spaces.
  const blockedIdentifierRanges = [
    ...value.matchAll(/(?:^|[^A-Z0-9])(?:EMPLOYEE[-_. ]*)?(?:ID|EDIPI|DOD[-_. ]*ID)[\s:#_-]*(\d{5,10})(?=$|[^A-Z0-9])/g)
  ].map(match => {
    const token = requiredGroup(match, 1),
      start = (match.index ?? 0) + match[0].lastIndexOf(token);
    return {start, end: start + token.length};
  });
  const blocked = (start: number, end: number) =>
    blockedIdentifierRanges.some(range => start < range.end && end > range.start);
  const bounded = (start: number, end: number) =>
    !/[A-Z0-9]/.test(value[start - 1] ?? '') && !/[A-Z0-9]/.test(value[end] ?? '');
  const push = (date: Date, start: number, end: number, defaultFormat = false, ambiguous = false) =>
    candidates.push({
      date,
      start,
      end,
      normalized: `${String(date.getUTCDate()).padStart(2, '0')}${months[date.getUTCMonth()]}${date.getUTCFullYear()}`,
      defaultFormat,
      ...(ambiguous ? {ambiguous} : {})
    });
  // `monthFirst` marks the numeric US-order rules. When the day could also be a month (03042026, 03-04-26, 030426),
  // the match is kept as an ambiguous candidate: it still wins over the shorter readings inside it, but yields no date,
  // so the file goes to review the same way 03-04-2026 does.
  const add = (
    pattern: RegExp,
    groups: [year: number, month: number, day: number],
    defaultFormat = false,
    monthFirst = false
  ) => {
    for (const match of value.matchAll(pattern)) {
      const start = match.index ?? 0,
        end = start + match[0].length,
        before = value[start - 1] ?? '',
        after = value[end] ?? '';
      if (/[A-Z0-9]/.test(before) || /[A-Z0-9]/.test(after) || blocked(start, end)) continue;
      const year = fourDigitYear(requiredGroup(match, groups[0])),
        month = monthNumber(requiredGroup(match, groups[1])),
        day = +requiredGroup(match, groups[2]),
        date = calendarDate(year, month, day);
      if (date) push(date, start, end, defaultFormat, monthFirst && day <= 12 && day !== month);
    }
  };
  const addOrdinal = (pattern: RegExp, groups: [year: number, ordinal: number]) => {
    for (const match of value.matchAll(pattern)) {
      const start = match.index ?? 0,
        end = start + match[0].length;
      if (!bounded(start, end) || blocked(start, end)) continue;
      const date = ordinalDate(fourDigitYear(requiredGroup(match, groups[0])), +requiredGroup(match, groups[1]));
      if (date) push(date, start, end);
    }
  };
  add(/(0[1-9]|[12]\d|3[01])(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)((?:19|20)\d{2})/g, [3, 2, 1], true);
  add(new RegExp(`(0[1-9]|[12]\\d|3[01])(${monthNamePattern})((?:19|20)\\d{2})`, 'g'), [3, 2, 1]);
  add(new RegExp(`([1-9])(${monthNamePattern})((?:19|20)\\d{2})`, 'g'), [3, 2, 1]);
  add(new RegExp(`(3[01]|[12]\\d|0?[1-9])[-_., ]+(${monthNamePattern})[-_., ]+((?:19|20)\\d{2})`, 'g'), [3, 2, 1]);
  add(new RegExp(`(${monthNamePattern})[-_., ]*(3[01]|[12]\\d|0?[1-9])[-_., ]*((?:19|20)\\d{2})`, 'g'), [3, 1, 2]);
  add(new RegExp(`((?:19|20)\\d{2})[-_., ]*(${monthNamePattern})[-_., ]*(3[01]|[12]\\d|0?[1-9])`, 'g'), [1, 2, 3]);
  add(new RegExp(`(3[01]|[12]\\d|0?[1-9])[-_., ]+(${monthNamePattern})[-_., ]+(\\d{2})`, 'g'), [3, 2, 1]);
  add(new RegExp(`(0[1-9]|[12]\\d|3[01])(${monthNamePattern})(\\d{2})`, 'g'), [3, 2, 1]);
  add(new RegExp(`([1-9])(${monthNamePattern})(\\d{2})`, 'g'), [3, 2, 1]);
  add(new RegExp(`(${monthNamePattern})[-_., ]*(3[01]|[12]\\d|0?[1-9])[-_., ]*(\\d{2})`, 'g'), [3, 1, 2]);
  add(new RegExp(`(3[2-9]|[4-9]\\d)[-_., ]*(${monthNamePattern})[-_., ]*(0[1-9]|[12]\\d|3[01])`, 'g'), [1, 2, 3]);
  add(/((?:19|20)\d{2})[-_., ]*(0[1-9]|1[0-2])[-_., ]*(0[1-9]|[12]\d|3[01])Z/g, [1, 2, 3]);
  add(/((?:19|20)\d{2})[-_., ]*(0[1-9]|1[0-2])[-_., ]*(0[1-9]|[12]\d|3[01])/g, [1, 2, 3]);
  add(/((?:19|20)\d{2})[-_., ]+(1[0-2]|0?[1-9])[-_., ]+(3[01]|[12]\d|0?[1-9])/g, [1, 2, 3]);
  add(/(0[1-9]|1[0-2])[-_., ]*(0[1-9]|[12]\d|3[01])[-_., ]*((?:19|20)\d{2})/g, [3, 1, 2], false, true);
  add(/(1[0-2]|0?[1-9])[-_., ]+(3[01]|[12]\d|0?[1-9])[-_., ]+((?:19|20)\d{2})/g, [3, 1, 2], false, true);
  add(/(1[3-9]|2\d|3[01])[-_., ]*(0[1-9]|1[0-2])[-_., ]*((?:19|20)\d{2})/g, [3, 2, 1]);
  add(/(1[3-9]|2\d|3[01])[-_., ]+(1[0-2]|0?[1-9])[-_., ]+((?:19|20)\d{2})/g, [3, 2, 1]);
  add(/(0[1-9]|1[0-2])[-_., ]*(0[1-9]|[12]\d|3[01])[-_., ]*(\d{2})/g, [3, 1, 2], false, true);
  add(/(1[0-2]|0?[1-9])[-_., ]+(3[01]|[12]\d|0?[1-9])[-_., ]+(\d{2})/g, [3, 1, 2], false, true);
  add(/(1[3-9]|2\d|3[01])[-_., ]*(0[1-9]|1[0-2])[-_., ]*(\d{2})/g, [3, 2, 1]);
  add(/(3[2-9]|[4-9]\d)[-_., ]*(0[1-9]|1[0-2])[-_., ]*(0[1-9]|[12]\d|3[01])/g, [1, 2, 3]);
  add(/((?:19|20)\d{2})[-_., ]+(1[3-9]|2\d|3[01])[-_., ]+(1[0-2]|0?[1-9])/g, [1, 3, 2]);
  addOrdinal(/(\d{2})[-_., ]+(\d{3})/g, [1, 2]);
  addOrdinal(/(\d{3})[-_., ]+(\d{2})/g, [2, 1]);
  addOrdinal(/((?:19|20)\d{2})[-_., ]+(\d{3})/g, [1, 2]);
  addOrdinal(/(\d{3})[-_., ]+((?:19|20)\d{2})/g, [2, 1]);
  for (const match of value.matchAll(/\d{7}|\d{5}/g)) {
    const start = match.index ?? 0,
      end = start + match[0].length;
    if (!bounded(start, end) || blocked(start, end)) continue;
    const token = match[0],
      possibilities =
        token.length === 5
          ? [
              ordinalDate(fourDigitYear(token.slice(0, 2)), +token.slice(2)),
              ordinalDate(fourDigitYear(token.slice(3)), +token.slice(0, 3))
            ]
          : [ordinalDate(+token.slice(0, 4), +token.slice(4)), ordinalDate(+token.slice(3), +token.slice(0, 3))];
    const valid = possibilities.filter((date): date is Date => !!date),
      unique = [...new Map(valid.map(date => [date.getTime(), date])).values()];
    const [only] = unique;
    if (unique.length === 1 && only !== undefined) push(only, start, end);
  }
  const maximal = candidates.filter(
    candidate =>
      !candidates.some(
        other =>
          other !== candidate &&
          other.start <= candidate.start &&
          other.end >= candidate.end &&
          other.end - other.start > candidate.end - candidate.start
      )
  );
  const chosen = maximal.sort(
    (left, right) => right.start - left.start || Number(right.defaultFormat) - Number(left.defaultFormat)
  )[0];
  return chosen?.ambiguous ? undefined : chosen;
}
function dateMatch(filename: string): DateMatch | undefined {
  const cached = dateCache.get(filename);
  if (cached !== undefined) return cached ?? undefined;
  return remember(dateCache, filename, computeDateMatch(filename) ?? null) ?? undefined;
}
export function parseDate(filename: string) {
  return dateMatch(filename)?.date;
}
/**
 * True when an evidence date is later than any place on Earth could call today.
 * UTC+14 runs one day ahead of UTC, so dates through tomorrow (UTC) are allowed.
 * A typo such as 2099 must never count as current evidence.
 */
export function evidenceDateIsInFuture(date: Date, now = new Date()) {
  return Math.floor(date.getTime() / 86_400_000) > Math.floor(now.getTime() / 86_400_000) + 1;
}
export function normalizeFilenameDate(filename: string) {
  const match = dateMatch(filename);
  if (!match) return;
  const normalized = `${filename.slice(0, match.start)}${match.normalized}${filename.slice(match.end)}`;
  return {date: match.date, normalized, changed: normalized.toUpperCase() !== filename.toUpperCase()};
}

export function organizationFrom(filename: string) {
  const cached = organizationCache.get(filename);
  if (cached !== undefined) return cached ?? undefined;
  const captured = filename.match(/\(([^()]{1,100})\)/)?.[1],
    organization = captured !== undefined ? clean(captured, 100) : '';
  return remember(organizationCache, filename, organization || null) ?? undefined;
}

function filenameDescriptor(filename: string) {
  const base = (filename.split(/[\\/]/).pop() ?? filename).replace(/(?:\.pdf)?\.zip$|\.pdf$/i, ''),
    organization = base.match(/\([^()]{1,100}\)/);
  const descriptor = organization ? base.slice((organization.index ?? 0) + organization[0].length) : base,
    dated = dateMatch(descriptor);
  return dated ? `${descriptor.slice(0, dated.start)}${descriptor.slice(dated.end)}` : descriptor;
}
const compactHasPair = (value: string, left: string, right: string) =>
  value.includes(`${left}${right}`) || value.includes(`${right}${left}`);
function saarDocumentMarker(filename: string) {
  const descriptor = filenameDescriptor(filename),
    tokens = fileTokens(descriptor),
    compact = compactFilename(descriptor);
  return (
    tokens.has('SAAR') ||
    compact.includes('GENSAAR') ||
    (tokens.has('2875') && (tokens.has('DD') || tokens.has('FORM'))) ||
    compactHasPair(compact, 'DD', '2875') ||
    compactHasPair(compact, 'FORM', '2875') ||
    (tokens.has('ACCESS') && tokens.has('REQUEST')) ||
    compactHasPair(compact, 'ACCESS', 'REQUEST')
  );
}
function saarMarkers(filename: string) {
  const upper = filenameDescriptor(filename).toUpperCase(),
    document =
      '(?:SAAR|(?:DD[^A-Z0-9]*)?FORM[^A-Z0-9]*2875|DD[^A-Z0-9]*2875|(?:SYSTEM[^A-Z0-9]*(?:AUTHORIZATION[^A-Z0-9]*)?)?ACCESS[^A-Z0-9]*REQUEST)',
    general = new RegExp(`(?:^|[^A-Z0-9])GEN(?:ERAL)?[^A-Z0-9]*${document}(?:[^A-Z0-9]|$)`).test(upper),
    privileged = upper.match(
      new RegExp(
        `(?:^|[^A-Z0-9])PRIV(?:ILEGED)?[^A-Z0-9]*((?:[A-Z0-9]+-)*[A-Z0-9]+?)[^A-Z0-9]*${document}(?:[^A-Z0-9]|$)`
      )
    );
  return {general, privilegedType: privileged?.[1]};
}
function hasSaarMarker(filename: string) {
  const markers = saarMarkers(filename);
  return saarDocumentMarker(filename) || markers.general || !!markers.privilegedType;
}
export function legacy8570MemoFilename(filename: string) {
  return !hasSaarMarker(filename) && fileTokens(filenameDescriptor(filename)).has('8570');
}

/**
 * Returns one unambiguous artifact type for a filename. Rules are deliberately
 * ordered from the most specific document markers to the broad legacy aliases.
 * Only the basename is inspected. When the required parenthesized organization
 * marker is present, its identity and organization prefix is excluded too.
 */
export function artifactKindFromFilename(filename: string) {
  const cached = artifactKindCache.get(filename);
  if (cached !== undefined) return cached ?? undefined;
  const descriptor = filenameDescriptor(filename),
    tokens = fileTokens(descriptor),
    compact = compactFilename(descriptor),
    has = (value: string) => tokens.has(value);
  const trainingWords = ['TRAINING', 'COURSE', 'RESPONSIBILITIES'],
    certificateWords = ['CERT', 'CERTIFICATE', 'CERTIFICATION'],
    evidenceWords = [...trainingWords, ...certificateWords],
    hasTrainingAlias = trainingWords.some(has),
    hasCertificateAlias = certificateWords.some(has),
    trainingPattern = '(?:TRAINING|COURSE|RESPONSIBILITIES|CERT|CERTIFICATE|CERTIFICATION)';
  const has8140DocumentAlias = certificateWords.some(certificate =>
    ['MEMO', 'LETTER'].some(
      document => (has(certificate) && has(document)) || compactHasPair(compact, certificate, document)
    )
  );
  const hasStrongCyberAlias =
    has('AWARENESS') ||
    ((has('DOD') || has('DOW')) && has('CYBER')) ||
    compactHasPair(compact, 'DOD', 'CYBER') ||
    compactHasPair(compact, 'DOW', 'CYBER') ||
    compactHasPair(compact, 'CYBER', 'AWARENESS') ||
    compactHasPair(compact, 'AWARENESS', 'CHALLENGE');
  const hasCyberCertificateAlias =
    (has('CYBER') && (has('CERT') || has('CERTIFICATE'))) ||
    compactHasPair(compact, 'CYBER', 'CERT') ||
    compactHasPair(compact, 'CYBER', 'CERTIFICATE');
  const hasDtaTrainingAlias =
    ((has('DTA') || compact.includes('DATATRANSFERAGENT')) && (hasTrainingAlias || hasCertificateAlias)) ||
    new RegExp(
      `^(?:(?:DTA|DATATRANSFERAGENT)(?:USER)?${trainingPattern}(?:CERT|CERTIFICATE|CERTIFICATION)?|${trainingPattern}(?:DTA|DATATRANSFERAGENT))$`
    ).test(compact) ||
    evidenceWords.some(value => compact === `DTA${value}` || compact === `${value}DTA`);
  const hasPrivilegedTrainingAlias =
    ((has('PRIV') || has('PRIVILEGED')) && (hasTrainingAlias || hasCertificateAlias)) ||
    new RegExp(
      `^(?:PRIV(?:ILEGED)?(?:USER|ACCESS)?(?:CYBERSECURITY)?${trainingPattern}(?:CERT|CERTIFICATE|CERTIFICATION)?|${trainingPattern}PRIV(?:ILEGED)?)$`
    ).test(compact) ||
    evidenceWords.some(
      value =>
        compact === `PRIV${value}` ||
        compact === `${value}PRIV` ||
        compact === `PRIVILEGED${value}` ||
        compact === `${value}PRIVILEGED`
    );
  // DTA Agreement is no longer a recognized artifact; only an explicit "User Agreement" survives a DTA marker.
  const retiredDtaAgreement =
    (has('DTA') ||
      compact.includes('DATATRANSFERAGENT') ||
      compact.includes('DTAAGREEMENT') ||
      compact.includes('AGREEMENTDTA')) &&
    !has('USER') &&
    !compact.includes('USERAGREEMENT');
  let result: ArtifactKind | undefined;
  if (hasSaarMarker(filename)) result = 'SAAR';
  else if (
    !retiredDtaAgreement &&
    (has('AGREEMENT') ||
      has('AGREEMENTS') ||
      compact.includes('AGREEMENT') ||
      compactHasPair(compact, 'ACCEPTABLE', 'USE'))
  )
    result = 'User Agreement';
  else if (has('8140') || compact.includes('8140') || has('8570')) result = '8140 Cert Memo';
  else if (hasDtaTrainingAlias) result = 'DTA Training';
  else if (hasPrivilegedTrainingAlias) result = 'Privileged User Training Cert';
  else if (hasStrongCyberAlias) result = 'DoD Cyber Cert';
  else if (has8140DocumentAlias) result = '8140 Cert Memo';
  else if (hasCyberCertificateAlias) result = 'DoD Cyber Cert';
  else if (has('RESPONSIBILITIES') || has('COURSE')) result = 'Privileged User Training Cert';
  return remember(artifactKindCache, filename, result ?? null) ?? undefined;
}
export function filenameMatchesKind(filename: string, kind: string) {
  return artifactKindFromFilename(filename) === canonicalArtifactKind(kind);
}
export function disabledSaarFilename(filename: string) {
  return filenameMatchesKind(filename, 'SAAR') && fileTokens(filename).has('DISABLED');
}
/** The General or Privileged label an existing SAAR filename carries, so a rename keeps it. Undefined when it shows neither or both. */
export function saarLabelFromFilename(
  filename: string
): {role: 'GEN' | 'PRIV'; privilegedType?: string | undefined} | undefined {
  const markers = saarMarkers(filename);
  if (markers.general === !!markers.privilegedType) return;
  return markers.general ? {role: 'GEN'} : {role: 'PRIV', privilegedType: markers.privilegedType};
}

const canonicalFilePart = (value: string, maxLength = 80) =>
  clean(value, maxLength)
    .replace(/[<>:"/\\|?*()]/g, ' ')
    .replace(/[^A-Za-z0-9'+.-]+/g, '_')
    .replace(/^_+|_+$/g, '');
export function organizationArtifactStorageFolder(kind: string, organization: string) {
  const folder = artifactStorageFolder(kind),
    prefix = canonicalFilePart(organization);
  return folder && prefix ? `${prefix} ${folder}` : undefined;
}
export function canonicalManualEvidenceFilename(input: {
  filename: string;
  embeddedPdfFilename?: string | undefined;
  kind: string;
  last: string;
  first: string;
  organization: string;
  role?: 'GEN' | 'PRIV' | undefined;
  privilegedType?: string | undefined;
  disabledSaar?: boolean | undefined;
}) {
  const date = parseDate(input.filename) ?? parseDate(input.embeddedPdfFilename ?? ''),
    kind = canonicalArtifactKind(input.kind),
    last = canonicalFilePart(input.last),
    first = canonicalFilePart(input.first),
    organization = canonicalFilePart(input.organization);
  if (!date || evidenceDateIsInFuture(date) || !isArtifactKind(kind) || !last || !first || !organization) return;
  let artifact = kind.replaceAll(' ', '_');
  if (kind === 'DTA Training') artifact = 'DTA_Training';
  if (kind === 'SAAR') {
    if (input.role === 'GEN') artifact = 'GEN_SAAR';
    else if (input.role === 'PRIV') {
      const privilegedType = canonicalFilePart(normalizePrivilegedType(input.privilegedType ?? ''));
      if (!privilegedType) return;
      artifact = `PRIV_${privilegedType}_SAAR`;
    } else return;
    if (input.disabledSaar) artifact += '_DISABLED';
  }
  const dateToken = `${String(date.getUTCDate()).padStart(2, '0')}${months[date.getUTCMonth()]}${date.getUTCFullYear()}`,
    target = `${last}_${first}_(${organization})_${artifact}_${dateToken}.pdf.zip`;
  return target.length <= 180 ? target : undefined;
}
/** A chosen evidence file's own name and, for a ZIP, the name of the PDF inside it. */
export type ManualEvidenceSource = {filename: string; pdfName?: string};
/**
 * The name a manually chosen file is stored under for this user. Store and the "will be stored as" line both use it,
 * so the line follows the name, organization, Access Role and privileged usernames as the operator edits them.
 */
export function manualEvidenceTarget(
  user: {
    last: string;
    first: string;
    organization: string;
    roles: readonly string[];
    privilegedTypes: readonly string[];
  },
  kind: string,
  source: ManualEvidenceSource,
  disabledSaar = false
) {
  return canonicalManualEvidenceFilename({
    filename: source.filename,
    embeddedPdfFilename: source.pdfName,
    kind,
    last: user.last,
    first: user.first,
    organization: user.organization,
    role: user.roles.includes('Privileged') ? 'PRIV' : 'GEN',
    privilegedType: user.privilegedTypes[0],
    disabledSaar: canonicalArtifactKind(kind) === 'SAAR' && disabledSaar
  });
}
const saarLabelText = (label: {role: 'GEN' | 'PRIV'; privilegedType?: string | undefined}) =>
  label.role === 'GEN' ? 'GEN' : `PRIV_${normalizePrivilegedType(label.privilegedType ?? '')}`;
/**
 * When a SAAR will be stored as General or Privileged, or with a privileged type, other than its own filename says,
 * the reason to show the operator. The stored type is the first privileged type listed (in Add User, the type of the first
 * privileged username), so a username such as casey_admin files a DOMAIN-ADMIN SAAR as ADMIN unless the operator notices.
 */
export function saarStoredLabelChange(sourceFilename: string, target: string | undefined) {
  const source = saarLabelFromFilename(sourceFilename),
    stored = target ? saarLabelFromFilename(target) : undefined;
  if (!source || !stored) return;
  const from = saarLabelText(source),
    to = saarLabelText(stored);
  if (from === to) return;
  return stored.role === 'PRIV' && source.role === 'PRIV'
    ? `This SAAR's filename says ${from}, but it will be stored as ${to} because the first privileged type listed is ${to.slice(5)}. List the SAAR's type first, or confirm ${to} is right.`
    : `This SAAR's filename says ${from}, but it will be stored as ${to} because of the Access Roles selected. Check the Access Roles before saving.`;
}
export function canonicalEvidenceFilename(filename: string, organizationOverride?: string) {
  if (legacy8570MemoFilename(filename)) return;
  const identity = identityFromFilename(filename),
    organization = organizationOverride || organizationFrom(filename),
    date = parseDate(filename),
    kind = artifactKindFromFilename(filename);
  if (!identity || !organization || !date || evidenceDateIsInFuture(date) || !kind) return;
  const last = canonicalFilePart(identity.last),
    first = canonicalFilePart(identity.first),
    org = canonicalFilePart(organization),
    dateToken = `${String(date.getUTCDate()).padStart(2, '0')}${months[date.getUTCMonth()]}${date.getUTCFullYear()}`;
  if (!last || !first || !org) return;
  let artifact = kind.replaceAll(' ', '_');
  if (kind === 'DTA Training') artifact = 'DTA_Training';
  if (kind === 'SAAR') {
    const markers = saarMarkers(filename);
    if (markers.general === !!markers.privilegedType) return;
    artifact = markers.general
      ? 'GEN_SAAR'
      : `PRIV_${canonicalFilePart(normalizePrivilegedType(markers.privilegedType ?? ''))}_SAAR`;
    if (artifact.includes('__')) return;
  }
  const extension = /\.zip$/i.test(filename) ? '.pdf.zip' : '.pdf',
    target = `${last}_${first}_(${org})_${artifact}_${dateToken}${extension}`;
  return target.length <= 180 ? target : undefined;
}

export function pdfFilenameNeedsRework(filename: string, organizationOverride?: string) {
  if (!filename.toLowerCase().endsWith('.pdf')) return false;
  return !evidenceFilenamePassesStorageGate(filename, organizationOverride);
}

export function zipFilenameNeedsRework(filename: string, organizationOverride?: string) {
  if (!filename.toLowerCase().endsWith('.zip')) return false;
  return !evidenceFilenamePassesStorageGate(filename, organizationOverride);
}

/**
 * The document-type organizer is intentionally fail-closed. Fault-tolerant input
 * names are normalized before this gate; only the resulting complete canonical
 * name may enter a managed document-type folder.
 */
export function evidenceFilenamePassesStorageGate(filename: string, organizationOverride?: string) {
  if (!/\.pdf(?:\.zip)?$/i.test(filename)) return false;
  if (legacy8570MemoFilename(filename)) {
    const identity = identityFromFilename(filename),
      organization = organizationFrom(filename),
      date = parseDate(filename);
    if (!identity || !organization || !date || evidenceDateIsInFuture(date)) return false;
    return !organizationOverride || clean(organization).toUpperCase() === clean(organizationOverride).toUpperCase();
  }
  if (
    filenameMatchesKind(filename, 'SAAR') &&
    !validateNewUserSaarFilename(filename, {organization: organizationOverride, allowDisabled: true}).valid
  )
    return false;
  const canonical = canonicalEvidenceFilename(filename, organizationOverride);
  return !!canonical && canonical.toUpperCase() === filename.toUpperCase();
}

/**
 * INCOMPLETE is an operator-applied disposition, not an evidence type. Match it
 * only as a standalone filename token so words such as "incompleteness" do not
 * trigger an irreversible cleanup action.
 */
export function operatorMarkedIncomplete(filename: string) {
  const base = filename.split(/[\\/]/).pop() ?? filename;
  return /(?:^|[^A-Z0-9])INCOMPLETE(?:[^A-Z0-9]|$)/i.test(base);
}

export function looksLikeEvidenceFilename(filename: string) {
  return !!parseDate(filename) && !!artifactKindFromFilename(filename);
}

/** Drop trailing _ , . - and whitespace in linear time (an end-anchored regex is quadratic on long inner runs). */
function trimTrailingSeparators(value: string) {
  let end = value.length;
  while (end > 0 && /[_,\s.-]/.test(value.charAt(end - 1))) end--;
  return value.slice(0, end);
}

export function identityFromFilename(filename: string) {
  const cached = identityCache.get(filename);
  if (cached !== undefined) return cached ?? undefined;
  const base = filename.split(/[\\/]/).pop() ?? filename,
    openParen = base.indexOf('('),
    prefix = trimTrailingSeparators(openParen === -1 ? base : base.slice(0, openParen)).trim(),
    comma = prefix.match(/^(.+?),\s*([^,\s_]+)/);
  let last = '',
    first = '';
  if (comma) {
    last = clean(requiredGroup(comma, 1));
    first = clean(requiredGroup(comma, 2));
  } else {
    const parts = prefix
        .split(/_+|\s+/)
        .map(value => clean(value))
        .filter(Boolean),
      suffixes = new Set(['JR', 'SR', 'II', 'III', 'IV', 'V']);
    if (suffixes.has(parts.at(-1)?.toUpperCase() ?? '')) parts.pop();
    if (parts.length >= 3 && parts.at(-1)?.length === 1) parts.pop();
    const [firstPart, secondPart] = parts,
      surnamePrefix = /^(?:VAN|VON|DE|DEL|DA|DI|LA|LE|ST|SAINT)$/i.test(firstPart ?? '');
    if (parts.length === 2 && firstPart !== undefined && secondPart !== undefined) {
      last = firstPart;
      first = secondPart;
    } else if (parts.length >= 3 && surnamePrefix) {
      const organizationIndex = parts.findIndex(value => value.startsWith('(')),
        nameParts = organizationIndex > 0 ? parts.slice(0, organizationIndex) : parts;
      last = nameParts.slice(0, -1).join(' ');
      first = nameParts.at(-1)!;
    } else if (parts.length >= 2 && firstPart !== undefined && secondPart !== undefined) {
      last = firstPart;
      first = secondPart;
    }
  }
  return (
    remember(identityCache, filename, last && first && plausiblePersonIdentity(last, first) ? {last, first} : null) ??
    undefined
  );
}
export function plausiblePersonIdentity(last: string, first: string) {
  const lastToken = clean(last, 80)
      .toUpperCase()
      .replace(/[^A-Z0-9]+/g, ''),
    firstToken = clean(first, 80)
      .toUpperCase()
      .replace(/[^A-Z0-9]+/g, '');
  if (!lastToken || !firstToken || (lastToken === 'LAST' && firstToken === 'FIRST')) return false;
  return !(documentTitleIdentityWords.has(lastToken) && documentTitleIdentityWords.has(firstToken));
}
/**
 * Words that are never a person's name when a file name is the only source for the person. After the name, those
 * outside `titleOnlyWords` are words such a file name is known to hold.
 */
const notPersonNameWords = new Set(
  (
    'CERT CERTIFICATION MEMO MEMORANDUM SAAR FORM AUP DTA PRIV GEN RESPONSIBILITIES ACCEPTABLE USE POLICY ACCOUNT ' +
    'ANNUAL DATA TRANSFER AGENT SIGNED UNSIGNED SCAN SCANNED COPY OF NEW OLD FINAL DRAFT VERSION DOCUMENT DOC DOCS ' +
    'FILE FILES PDF IMG IMAGE UNTITLED UNKNOWN TEST TEMPLATE BLANK REWORK INCOMPLETE DISABLED LAST FIRST MIDDLE ORG ' +
    'ORGANIZATION TYPE DATE AND THE FOR COMPLETED COMPLETE UPDATED CURRENT EXPIRED MEETING SUMMARY NOTES REPORT ' +
    'LETTER ROSTER LIST PAGE PAGES RECORD RECORDS BACKUP ARCHIVE INCOMING EMAIL ATTACHMENT DOWNLOAD SCREENSHOT ' +
    'JR SR II III IV ' +
    'INSIDER THREAT DERIVATIVE CLASSIFICATION CLASSIFIED PRIVACY ACT NETWORK PLUS DIAGRAM POSITION DESCRIPTION NON ' +
    'NONDISCLOSURE DISCLOSURE NDA BACKGROUND CHECK APPOINTMENT ORDERS ORDER COVER SHEET FAX ME README MICROSOFT ' +
    'WORD EXCEL PRINT JOB PROJECT PLAN QUARTERLY MONTHLY WEEKLY DAILY REVIEW KICKOFF AGENDA MINUTES RISK ASSESSMENT ' +
    'PASSWORD RESET SITE SURVEY TRAVEL VOUCHER MONDAY TUESDAY WEDNESDAY THURSDAY FRIDAY SATURDAY SUNDAY REFRESHER ' +
    'TRAINED COMPLETION RENEWAL RENEWED ACKNOWLEDGEMENT ACKNOWLEDGMENT BRIEFING BRIEF HANDBOOK GUIDE MANUAL ' +
    'INSTRUCTIONS CHECKLIST INVENTORY SCHEDULE CALENDAR INVOICE RECEIPT STATEMENT CONTRACT PROPOSAL PRESENTATION ' +
    'SLIDES OVERVIEW INTRODUCTION REQUIREMENTS STANDARD PROCEDURE PROCESS RULES BEHAVIOR SIGNATURE ORIGINAL ' +
    'DUPLICATE REVISED RESUBMIT CORRECTED CORRECTION PENDING APPROVED DENIED SUBMITTED WITH FROM NOT NO ' +
    'DD DOW AUTHORIZATION COMBINED CYBERSECURITY OPSEC REDO CERTS CERTIFICATES CERTIFICATIONS FORMS SAARS ' +
    'AGREEMENTS TRAININGS COURSES MEMOS HELP DESK TEAM PHOTO LUNCH MENU PARKING PHONE BUILDING PACKET STAFF ' +
    'DIRECTORY EMERGENCY CONTACT CONTACTS LASTNAME FIRSTNAME'
  ).split(' ')
);
const nameSuffixWords = new Set(['JR', 'SR', 'II', 'III', 'IV', 'V']);
/** Words of titles that refuse a name but are not known from the file names of people's documents. */
const titleOnlyWords = new Set(
  (
    'HELP DESK TEAM PHOTO LUNCH MENU PARKING PHONE BUILDING PACKET STAFF DIRECTORY EMERGENCY CONTACT CONTACTS ' +
    'LASTNAME FIRSTNAME'
  ).split(' ')
);
/** Words that show a file is a person's document, so an unknown word beside them can be a course or a type. */
const personDocumentWords = new Set(
  (
    'SAAR SAARS CERT CERTS CERTIFICATE CERTIFICATES CERTIFICATION CERTIFICATIONS TRAINING TRAININGS COURSE COURSES ' +
    'MEMO MEMOS MEMORANDUM FORM FORMS AUP DTA PRIV GEN PRIVILEGED AGREEMENT AGREEMENTS AWARENESS CHALLENGE ' +
    'COMPLETION CYBER CYBERSECURITY DOD OPSEC AUTHORIZATION REFRESHER ACKNOWLEDGEMENT ACKNOWLEDGMENT BRIEFING ' +
    'SECURITY PLUS NETWORK SIGNED COMPLETED TRAINED ANNUAL RENEWAL RENEWED NDA ACCESS REQUEST USER ' +
    'MONDAY TUESDAY WEDNESDAY THURSDAY FRIDAY SATURDAY SUNDAY'
  ).split(' ')
);
const personNameWord = /^\p{L}+(?:['’-]\p{L}+)*$/u,
  surnamePrefixWord = /^(?:VAN|VON|DE|DEL|DA|DI|LA|LE|ST|SAINT)$/i,
  lettersOf = (value: string) => value.toUpperCase().replace(/[^\p{L}]/gu, ''),
  knownFilenameWord = (key: string) =>
    documentTitleIdentityWords.has(key) || notPersonNameWords.has(key) || monthAliases.has(key) || key === 'V',
  /** A word that is never part of a name, even between hyphens: months and name suffixes can be. */
  documentWord = (key: string) => knownFilenameWord(key) && !monthAliases.has(key) && !nameSuffixWords.has(key),
  knownAfterName = (key: string) => knownFilenameWord(key) && !titleOnlyWords.has(key);

/**
 * Last and First Name from a PDF file name that fails the storage gate, or undefined unless the name plainly begins
 * with a person. `filename` is the name without a REWORK marker.
 *
 * The name is the first two words before any parenthesis (Last, then First; `Last, First` too), where words are split
 * at underscores, spaces and commas. Surname prefixes such as Van or St join the word after them when two more words
 * follow. Each name word is letters only (an inner apostrophe or hyphen is allowed), has two letters or more, and is
 * not a document word, a month, a weekday or a name suffix; no piece of it between hyphens or apostrophes is a
 * document word or weekday of three letters or more (`Min-Jun` and `Doe-May` are names).
 *
 * After the name a file name is known to hold one middle initial, text in parentheses, a part with a digit, and known
 * document words, months and name suffixes. Any other word there may be part of a longer name or title, so the reader
 * gives no person for it unless the name is also followed by a word of a person's document, a part with a digit (in
 * parentheses too), or parentheses where the organization tag goes, directly after the name and its initial: that
 * shows the file is a document of the person, as in `Doe_Jane_Phishing_Training`.
 *
 * `wordsAfter` holds the unknown words that directly follow the name, when there are any. The person may be named by
 * them and not by the first two words (`Mr_Doe_Jane_SAAR`), so callers use them to find the user it may be.
 */
export function personFromIncompleteFilename(
  filename: string
): {last: string; first: string; wordsAfter?: string[]} | undefined {
  const stem = (filename.split(/[\\/]/).pop() ?? filename).replace(/\.pdf$/i, '');
  if (stem.length > 500) return undefined;
  const open = stem.indexOf('('),
    head = open === -1 ? stem : stem.slice(0, open),
    tail = open === -1 ? '' : stem.slice(open).replace(/\([^()]*\)/g, ' '),
    comma = head.indexOf(','),
    wordsOf = (value: string) => value.split(/[_\s,]+/).filter(Boolean),
    lastWords = comma === -1 ? [] : wordsOf(head.slice(0, comma)),
    rest = wordsOf(comma === -1 ? head : head.slice(comma + 1));
  if (/[()]/.test(tail)) return undefined;
  if (comma === -1) {
    while (rest.length > 2 && surnamePrefixWord.test(rest[0] ?? '')) lastWords.push(...rest.splice(0, 1));
    lastWords.push(...rest.splice(0, 1));
  }
  const [first, ...after] = rest,
    surname = lastWords.at(-1);
  if (surname === undefined || first === undefined) return undefined;
  if (lastWords.slice(0, -1).some(word => !surnamePrefixWord.test(word))) return undefined;
  for (const word of [surname, first]) {
    const key = lettersOf(word);
    if (!personNameWord.test(word) || key.length < 2 || knownFilenameWord(key)) return undefined;
    if (word.split(/['’-]/).some(piece => piece.length > 2 && documentWord(piece.toUpperCase()))) return undefined;
  }
  const last = lastWords.join(' '),
    [initial] = after;
  if (lettersOf(last) === lettersOf(first)) return undefined;
  if (initial !== undefined && /^\p{L}\.?$/u.test(initial)) after.shift();
  const partsOf = (words: string[]) => words.flatMap(word => word.split(/[^\p{L}\p{N}]+/u)).filter(Boolean),
    headParts = partsOf(after),
    parts = [...headParts, ...partsOf(wordsOf(tail))],
    isUnknown = (part: string) => !/\d/.test(part) && !knownAfterName(part.toUpperCase()),
    firstKnown = headParts.findIndex(part => !isUnknown(part)),
    wordsAfter = firstKnown === -1 ? headParts : headParts.slice(0, firstKnown),
    // Parentheses directly after the name are where the organization tag goes; a digit in them marks a copy or a date.
    excused =
      parts.some(part => /\d/.test(part) || personDocumentWords.has(part.toUpperCase())) ||
      (open !== -1 && (!headParts.length || /\([^()]*\d[^()]*\)/.test(stem)));
  if (parts.some(isUnknown) && !excused) return undefined;
  return {last: clean(last), first: clean(first), ...(wordsAfter.length ? {wordsAfter} : {})};
}
export type NewUserSaarFilenameValidation =
  | {
      valid: true;
      identity: {last: string; first: string};
      organization: string;
      role: 'General' | 'Privileged';
      privilegedTypes: string[];
    }
  | {valid: false; reason: string};
const verifiedAccountDate = (date?: Date) =>
  date && !Number.isNaN(date.getTime()) && date.getUTCFullYear() >= 1900 && date.getUTCFullYear() <= 2099
    ? date
    : undefined;
export function validateNewUserSaarFilename(
  filename: string,
  fallback?: {
    identity?: {last: string; first: string} | undefined;
    organization?: string | undefined;
    accountActionDate?: Date | undefined;
    requestDate?: Date | undefined;
    allowDisabled?: boolean | undefined;
  }
): NewUserSaarFilenameValidation {
  if (!filenameMatchesKind(filename, 'SAAR'))
    return {valid: false, reason: 'The filename is not recognized as a SAAR.'};
  if (disabledSaarFilename(filename) && !fallback?.allowDisabled)
    return {
      valid: false,
      reason: 'A SAAR marked DISABLED is an archive record and cannot create or update an active user record.'
    };
  const filenameIdentity = identityFromFilename(filename),
    reservedIdentityTokens = new Set([
      'LAST',
      'FIRST',
      'ORG',
      'ORGANIZATION',
      'GEN',
      'PRIV',
      'SAAR',
      'DOD',
      'CYBER',
      'CERT',
      'USER',
      'AGREEMENT',
      'TRAINING',
      'MEMO',
      'TYPE'
    ]),
    filenameIdentityUsable =
      filenameIdentity &&
      !reservedIdentityTokens.has(filenameIdentity.last.toUpperCase()) &&
      !reservedIdentityTokens.has(filenameIdentity.first.toUpperCase()),
    identity = filenameIdentityUsable ? filenameIdentity : fallback?.identity;
  if (!identity) return {valid: false, reason: 'The SAAR filename must begin with Last Name followed by First Name.'};
  if (identity.last.toUpperCase() === 'LAST' && identity.first.toUpperCase() === 'FIRST')
    return {
      valid: false,
      reason:
        'The SAAR filename still contains the Last_First template placeholders and the form identity could not be read.'
    };
  const filenameOrganization = organizationFrom(filename),
    organization =
      filenameOrganization && !['ORG', 'ORGANIZATION'].includes(filenameOrganization.toUpperCase())
        ? filenameOrganization
        : fallback?.organization;
  if (!organization) return {valid: false, reason: 'The SAAR filename is missing its parenthesized organization.'};
  if (['ORG', 'ORGANIZATION'].includes(organization.toUpperCase()))
    return {
      valid: false,
      reason:
        'The SAAR filename still contains the organization template placeholder and the form organization could not be read.'
    };
  if (!parseDate(filename) && !verifiedAccountDate(fallback?.accountActionDate ?? fallback?.requestDate))
    return {
      valid: false,
      reason:
        'The SAAR filename is missing a valid recognized date, and no signed Part IV Created By or Disabled By account-action date could be read from the fillable form.'
    };
  const markers = saarMarkers(filename),
    hasGeneral = markers.general,
    hasPrivileged = !!markers.privilegedType;
  if (hasGeneral === hasPrivileged)
    return {valid: false, reason: 'The SAAR filename must identify exactly one role: GEN or PRIV.'};
  if (hasGeneral) return {valid: true, identity, organization, role: 'General', privilegedTypes: []};
  const privilegedType = normalizePrivilegedType(clean(markers.privilegedType ?? '', 200));
  if (!privilegedType || privilegedType === 'TYPE')
    return {
      valid: false,
      reason: 'A PRIV SAAR filename must contain the actual privileged account type between PRIV and SAAR.'
    };
  return {valid: true, identity, organization, role: 'Privileged', privilegedTypes: [privilegedType]};
}
export function canRecoverNewUserSaarFromForm(filename: string, fallback?: {organization?: string}) {
  if (validateNewUserSaarFilename(filename, fallback).valid) return false;
  return validateNewUserSaarFilename(filename, {
    identity: {last: 'RecoveredLast', first: 'RecoveredFirst'},
    organization: fallback?.organization || 'RecoveredOrganization',
    accountActionDate: new Date('2000-01-01T00:00:00.000Z')
  }).valid;
}
export function canonicalValidatedSaarFilename(
  filename: string,
  validation: Extract<NewUserSaarFilenameValidation, {valid: true}>,
  accountActionDate?: Date,
  disabled = false
) {
  const date = parseDate(filename) ?? verifiedAccountDate(accountActionDate),
    last = canonicalFilePart(validation.identity.last),
    first = canonicalFilePart(validation.identity.first),
    organization = canonicalFilePart(validation.organization),
    type =
      validation.role === 'Privileged'
        ? canonicalFilePart(normalizePrivilegedType(validation.privilegedTypes[0] ?? ''))
        : '';
  if (!date || !last || !first || !organization || (validation.role === 'Privileged' && !type)) return;
  const dateToken = `${String(date.getUTCDate()).padStart(2, '0')}${months[date.getUTCMonth()]}${date.getUTCFullYear()}`,
    artifact = validation.role === 'General' ? 'GEN_SAAR' : `PRIV_${type}_SAAR`,
    state = disabled ? '_DISABLED' : '',
    extension = /\.zip$/i.test(filename) ? '.pdf.zip' : '.pdf',
    target = `${last}_${first}_(${organization})_${artifact}${state}_${dateToken}${extension}`;
  return target.length <= 180 ? target : undefined;
}
export const identityKey = (last: string, first: string) =>
  `${clean(last).toUpperCase()}\u0000${clean(first).toUpperCase()}`;
export function filenameIdentityMatches(filename: string, user: {last: string; first: string}) {
  const identity = identityFromFilename(filename);
  return !!identity && identityKey(identity.last, identity.first) === identityKey(user.last, user.first);
}
export function preserveEvidenceExtension(sourceFilename: string, targetFilename: string) {
  const source = sourceFilename.match(/\.(pdf|zip)$/i)?.[0].toLowerCase(),
    target = targetFilename.match(/\.(pdf|zip)$/i)?.[0].toLowerCase();
  if (!source || source === target) return targetFilename;
  if (source === '.zip' && /\.pdf$/i.test(targetFilename)) return `${targetFilename}.zip`;
  if (source === '.pdf' && /\.pdf\.zip$/i.test(targetFilename)) return targetFilename.slice(0, -4);
  if (target) return `${targetFilename.slice(0, -target.length)}${source}`;
  return `${targetFilename}${source}`;
}
