import {
  type ArtifactKind,
  artifactKindFromFilename,
  evidenceFilenamePassesStorageGate,
  identityFromFilename,
  legacy8570MemoFilename,
  plausiblePersonIdentity,
  requiredGroup,
  saarLabelFromFilename
} from './filename-utils.ts';
import {normalizePrivilegedType} from './privileged-type-utils.ts';
import {
  artifactKindCandidates,
  recognizeEvidence,
  type RecognitionCandidate
} from './application/evidence-recognition-service.ts';
import type {RecognitionAlias} from './domain/tracker-models.ts';

export type RenamerUser = {
  id?: string;
  first: string;
  last: string;
  organization: string;
  email?: string;
  disabled?: boolean;
  roles: string[];
  privilegedTypes: string[];
};
export type RenamerAnalysis = {
  kind: string;
  first: string;
  last: string;
  organization: string;
  date: string;
  role: 'GEN' | 'PRIV' | '';
  privilegedType: string;
  confidence: 'High' | 'Review' | 'Manual';
  evidence: string[];
  score?: number;
  margin?: number;
  vetoes?: string[];
  candidates?: RecognitionCandidate[];
  normalizedPattern?: string;
  decisionSource?: 'automatic' | 'alias' | 'review';
};

const months = ['JAN', 'FEB', 'MAR', 'APR', 'MAY', 'JUN', 'JUL', 'AUG', 'SEP', 'OCT', 'NOV', 'DEC'];
const clean = (value: string, max = 200) =>
  value
    .replace(/[\r\n\u0000-\u001f\u007f]/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
    .slice(0, max);
const token = (value: string, max = 80) =>
  clean(value, max)
    .replace(/[<>:"/\\|?*()]/g, ' ')
    .replace(/[^A-Za-z0-9'+.-]+/g, '_')
    .replace(/^_+|_+$/g, '');
const normalized = (value: string) =>
  clean(value, 100000)
    .toUpperCase()
    .replace(/[^A-Z0-9+]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim();
const organizationContainers = new Set(['ORGANIZATIONS', 'USER EVIDENCE']);
const organizationStructuralFolders = new Set([
  'ACTIVE',
  'ACTIVE EVIDENCE',
  'EVIDENCE',
  'GENERAL',
  'GENERAL USERS',
  'PRIVILEGED',
  'PRIVILEGED USERS',
  'USERS',
  'USER RECORDS',
  'USER ACCOUNTS',
  'SAAR',
  'DOD CYBER CERT',
  'USER AGREEMENT',
  '8140 CERTIFICATION MEMO',
  'PRIVILEGED USER TRAINING',
  'DTA TRAINING',
  'INCOMING',
  'NEW SAARS',
  'SYSTEM',
  'ERROR REPORTS',
  'AUDIT LOGS',
  'BACKUP',
  'ARCHIVE REVIEW',
  'REPORTS',
  'SYNC JOURNALS',
  'STORAGE TRANSACTIONS'
]);
export function validOrganizationFolderName(value: string) {
  const source = value.trim(),
    name = clean(source, 80),
    key = normalized(name),
    device = /^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?$/i.test(name);
  return (
    !!name &&
    source === name &&
    name.length <= 80 &&
    name !== '.' &&
    name !== '..' &&
    !device &&
    !/[<>:"/\\|?*\u0000-\u001f]/.test(name) &&
    !/[. ]$/.test(name) &&
    !organizationContainers.has(key) &&
    !organizationStructuralFolders.has(key) &&
    !key.endsWith(' REWORK') &&
    !key.endsWith(' ARCHIVE') &&
    !key.endsWith(' INCOMING') &&
    !key.endsWith(' NEW SAARS') &&
    // Mirrors ReservedNewSaarsOrganizationName in portable-launcher/PortableNewSaars.cs: "NewSAARs" is reserved too.
    key.replace(/[^A-Z0-9]/g, '') !== 'NEWSAARS'
  );
}

/** Folder at an index already known to lie inside `directories`. */
function directoryAt(directories: string[], index: number) {
  const directory = directories[index];
  if (directory === undefined) throw new Error(`Folder index ${String(index)} is outside the path.`);
  return directory;
}

export function organizationFromFolderPath(
  path: string,
  rootFallback = '',
  identityOverride?: {last: string; first: string}
) {
  const parts = path
    .replaceAll('\\', '/')
    .split('/')
    .map(part => clean(part))
    .filter(Boolean);
  const directories = parts.slice(0, -1);
  if (!directories.length) return clean(rootFallback);
  const containerIndex = directories.findIndex(part => organizationContainers.has(normalized(part)));
  const containerFolder = containerIndex >= 0 ? directories[containerIndex + 1] : undefined;
  if (containerFolder && validOrganizationFolderName(containerFolder)) return containerFolder.slice(0, 200);
  const wrappers = new Set(['ACTIVE', 'ACTIVE EVIDENCE', 'ORGANIZATIONS', 'USER EVIDENCE', 'EVIDENCE']),
    structural = new Set([...wrappers, ...organizationStructuralFolders]),
    filename = parts.at(-1) ?? '',
    filenameIdentity = filename.match(/^\s*([^_,()\s]+)\s*(?:_\s*|,\s*|\s+)([^_,()\s]+)/),
    identity =
      identityOverride ?? (filenameIdentity ? {last: filenameIdentity[1], first: filenameIdentity[2]} : undefined),
    identityDirectory = identity ? normalized(`${identity.last} ${identity.first}`) : '',
    identityIndex = identityDirectory
      ? directories.findLastIndex(part => {
          const value = normalized(part);
          return value === identityDirectory || value.startsWith(`${identityDirectory} `);
        })
      : -1;
  if (identityIndex > 0) {
    let parentIndex = identityIndex - 1;
    while (parentIndex > 0 && structural.has(normalized(directoryAt(directories, parentIndex)))) parentIndex--;
    const parent = directoryAt(directories, parentIndex);
    if (normalized(parent) !== 'USER EVIDENCE') return parent.slice(0, 200);
  }
  if (identityIndex === 0) return clean(rootFallback);
  const organization = directories.find(part => !structural.has(normalized(part)) && validOrganizationFolderName(part));
  return (organization ?? clean(rootFallback)).slice(0, 200);
}

export function organizationStorageLocation(path: string, rootFallback = '') {
  const parts = path
      .replaceAll('\\', '/')
      .split('/')
      .map(part => clean(part))
      .filter(Boolean),
    directories = parts.slice(0, -1),
    organization = organizationFromFolderPath(path, rootFallback);
  const organizationIndex = directories.findLastIndex(part => normalized(part) === normalized(organization));
  return {
    organization,
    relativeDirectory: organizationIndex >= 0 ? directories.slice(0, organizationIndex + 1).join('/') : ''
  };
}

/** Archive goes to the organization's Archive folder; Rework stays in the organization folder itself under a REWORK_ filename. */
export function organizationCleanupDirectory(path: string, rootFallback: string, category: 'Rework' | 'Archive') {
  const location = organizationStorageLocation(path, rootFallback),
    organization = token(location.organization, 60) || 'Organization',
    folder = category === 'Rework' ? '' : `${organization} ${category}`;
  return {...location, folder, path: [location.relativeDirectory, folder].filter(Boolean).join('/')};
}

export function insideArchiveTree(path: string) {
  const directories = path.replaceAll('\\', '/').split('/').slice(0, -1);
  return directories.some(segment => {
    const value = normalized(segment);
    return value === 'ARCHIVE' || value === 'ARCHIVE REVIEW' || value.endsWith(' ARCHIVE');
  });
}

export function documentNeedsFilenameNormalization(filename: string, path: string, rootFallback = '') {
  if (!/\.pdf$/i.test(filename)) return false;
  if (insideArchiveTree(path)) return false;
  if (legacy8570MemoFilename(filename)) return false;
  const organization = organizationFromFolderPath(path, rootFallback, identityFromFilename(filename));
  return !evidenceFilenamePassesStorageGate(filename, organization);
}

export function normalizeFilenameOrganization(filename: string, organization: string) {
  const safeOrganization = clean(organization, 100)
    .replace(/[()<>:"/\\|?*]/g, ' ')
    .replace(/\s+/g, ' ')
    .trim();
  if (!safeOrganization) return;
  const existing = filename.match(/\([^()]{1,100}\)/);
  let normalizedFilename: string;
  if (existing)
    normalizedFilename = `${filename.slice(0, existing.index)}(${safeOrganization})${filename.slice((existing.index ?? 0) + existing[0].length)}`;
  else {
    const identity = filename.match(/^(\s*[^_,()\s]+\s*(?:_\s*|,\s*|\s+)[^_,()\s]+)(.*)$/);
    if (!identity) return;
    const remainder = requiredGroup(identity, 2).replace(/^\s*[_,-]?\s*/, '');
    normalizedFilename = `${identity[1]}_(${safeOrganization})_${remainder}`;
  }
  return {normalized: normalizedFilename, organization: safeOrganization, changed: normalizedFilename !== filename};
}

const kindRules: [ArtifactKind, RegExp[]][] = [
  ['SAAR', [/\bDD\s*FORM\s*2875\b/i, /\bSYSTEM(?:\s+AUTHORIZATION)?\s+ACCESS\s+REQUEST\b/i, /\bSAAR\b/i]],
  ['User Agreement', [/\bAGREEMENTS?\b/i, /\bACCEPTABLE\s+USE(?:\s+POLICY)?\b/i]],
  [
    'DTA Training',
    [
      /\bDTA\b.{0,80}\b(?:TRAINING|COURSE|RESPONSIBILITIES)\b/i,
      /\bDATA TRANSFER AGENT\b.{0,80}\b(?:TRAINING|COURSE|RESPONSIBILITIES)\b/i
    ]
  ],
  [
    'Privileged User Training Cert',
    [
      /\bPRIV(?:ILEGED)?(?:\s+USER)?\b.{0,100}\bTRAINING\b/i,
      /\bPRIVILEGED ACCESS\b.{0,100}\bTRAINING\b/i,
      /\bPRIVILEGED USER CYBERSECURITY RESPONSIBILITIES\b/i
    ]
  ],
  [
    '8140 Cert Memo',
    [
      /\b8140(?:\.0+)?\b.{0,180}\b(?:MEMO|MEMORANDUM|CERTIFICATION|QUALIFICATION)\b/i,
      /\b(?:MEMO|MEMORANDUM)\b.{0,180}\b8140(?:\.0+)?\b/i
    ]
  ],
  [
    'DoD Cyber Cert',
    [
      /\b(?:(?:DOD|DOW)\s+)?CYBER\s+AWARENESS(?:\s+CHALLENGE)?(?:\s+(?:CERTIFICATE|CERTIFICATION))?\b/i,
      /\bAWARENESS\s+CHALLENGE(?:\s+(?:CERTIFICATE|CERTIFICATION))?\b/i,
      /\bINFORMATION\s+ASSURANCE\b.{0,80}\bAWARENESS\b/i
    ]
  ]
];

function detectKind(text: string, filename: string) {
  const filenameKind = artifactKindFromFilename(filename);
  if (filenameKind) return filenameKind;
  const filenameText = filename.replace(/[^A-Za-z0-9.]+/g, ' '),
    source = `${filenameText}\n${text}`.slice(0, 120000);
  for (const [kind, rules] of kindRules) if (rules.some(rule => rule.test(source))) return kind;
  return '';
}
function detectKinds(text: string, filename: string) {
  const source = `${filename}\n${text}`.slice(0, 120000),
    kinds = new Set(artifactKindCandidates(filename));
  for (const [kind, rules] of kindRules) if (rules.some(rule => rule.test(source))) kinds.add(kind);
  return [...kinds];
}

function identifyUsers(text: string, filename: string, users: RenamerUser[]) {
  const haystack = ` ${normalized(`${text}\n${filename}`)} `,
    scored = users
      .filter(user => plausiblePersonIdentity(user.last, user.first))
      .map(user => {
        const first = normalized(user.first),
          last = normalized(user.last);
        let score = 0;
        if (first && last) {
          if (haystack.includes(` ${first} ${last} `)) score += 5;
          if (haystack.includes(` ${last} ${first} `)) score += 4;
          if (haystack.includes(` ${last} ${first.charAt(0)} `)) score += 2;
          if (normalized(filename).startsWith(`${last} ${first}`)) score += 5;
        }
        return {user, score};
      })
      .filter(item => item.score > 0)
      .sort((a, b) => b.score - a.score);
  return scored;
}
function labeledName(text: string) {
  const word = "[A-Z][A-Z'’.-]{1,49}",
    middle = '[A-Z]',
    labels =
      '(?:FULL\\s+NAME|NAME\\s+OF\\s+(?:USER|INDIVIDUAL)|LEARNER\\s+NAME|RECIPIENT\\s+NAME|PARTICIPANT\\s+NAME|EMPLOYEE\\s+NAME|STUDENT\\s+NAME|CANDIDATE\\s+NAME|USER\\s+NAME|(?<!COURSE\\s)(?<!MODULE\\s)(?<!TRAINING\\s)(?<!DOCUMENT\\s)NAME)',
    candidates: {first: string; last: string}[] = [];
  const add = (match: RegExpMatchArray | null, order: 'last-first' | 'first-last') => {
    if (!match) return;
    const candidate =
      order === 'last-first'
        ? {last: clean(requiredGroup(match, 1)), first: clean(requiredGroup(match, 2))}
        : {first: clean(requiredGroup(match, 1)), last: clean(requiredGroup(match, 2))};
    if (plausiblePersonIdentity(candidate.last, candidate.first)) candidates.push(candidate);
  };
  add(text.match(new RegExp(`${labels}\\s*[:#-]\\s*(${word})\\s*,\\s*(${word})`, 'i')), 'last-first');
  add(text.match(new RegExp(`${labels}\\s*[:#-]\\s*(${word})(?:\\s+${middle}\\.?)?\\s+(${word})`, 'i')), 'first-last');
  add(text.match(new RegExp(`CERTIF(?:Y|IES)\\s+THAT\\s+(${word})\\s*,\\s*(${word})`, 'i')), 'last-first');
  add(
    text.match(new RegExp(`CERTIF(?:Y|IES)\\s+THAT\\s+(${word})(?:\\s+${middle}\\.?)?\\s+(${word})`, 'i')),
    'first-last'
  );
  add(
    text.match(new RegExp(`(?:PRESENTED|AWARDED|ISSUED)\\s+TO\\s+(${word})(?:\\s+${middle}\\.?)?\\s+(${word})`, 'i')),
    'first-last'
  );
  add(
    text.match(
      new RegExp(`(${word})(?:\\s+${middle}\\.?)?\\s+(${word})\\s+HAS\\s+(?:SUCCESSFULLY\\s+)?COMPLETED`, 'i')
    ),
    'first-last'
  );
  return candidates[0];
}

function parseCalendarDate(value: string) {
  const raw = value.trim().replace(/[,]/g, ' ').replace(/\s+/g, ' ');
  let year = 0,
    month = 0,
    day = 0,
    match: RegExpMatchArray | null;
  if ((match = raw.match(/^(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})$/))) {
    year = +requiredGroup(match, 1);
    month = +requiredGroup(match, 2);
    day = +requiredGroup(match, 3);
  } else if ((match = raw.match(/^(\d{1,2})[-/.](\d{1,2})[-/.](\d{2,4})$/))) {
    month = +requiredGroup(match, 1);
    day = +requiredGroup(match, 2);
    year = +requiredGroup(match, 3);
  } else if (
    (match = raw.match(
      /^(JAN(?:UARY)?|FEB(?:RUARY)?|MAR(?:CH)?|APR(?:IL)?|MAY|JUN(?:E)?|JUL(?:Y)?|AUG(?:UST)?|SEP(?:TEMBER)?|OCT(?:OBER)?|NOV(?:EMBER)?|DEC(?:EMBER)?)\s+(\d{1,2})\s+(\d{2,4})$/i
    ))
  ) {
    const monthName = requiredGroup(match, 1).toUpperCase();
    month = months.findIndex(item => monthName.startsWith(item)) + 1;
    day = +requiredGroup(match, 2);
    year = +requiredGroup(match, 3);
  } else if (
    (match = raw.match(
      /^(\d{1,2})\s+(JAN(?:UARY)?|FEB(?:RUARY)?|MAR(?:CH)?|APR(?:IL)?|MAY|JUN(?:E)?|JUL(?:Y)?|AUG(?:UST)?|SEP(?:TEMBER)?|OCT(?:OBER)?|NOV(?:EMBER)?|DEC(?:EMBER)?)\s+(\d{2,4})$/i
    ))
  ) {
    day = +requiredGroup(match, 1);
    const monthName = requiredGroup(match, 2).toUpperCase();
    month = months.findIndex(item => monthName.startsWith(item)) + 1;
    year = +requiredGroup(match, 3);
  } else return;
  if (year < 100) year = year >= 70 ? 1900 + year : 2000 + year;
  const date = new Date(Date.UTC(year, month - 1, day));
  if (
    year < 1900 ||
    year > 2099 ||
    date.getUTCFullYear() !== year ||
    date.getUTCMonth() !== month - 1 ||
    date.getUTCDate() !== day
  )
    return;
  return `${year}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`;
}

function signedDate(text: string, kind: string) {
  const datePattern =
    /(?:\d{4}[-/.]\d{1,2}[-/.]\d{1,2}|\d{1,2}[-/.]\d{1,2}[-/.]\d{2,4}|(?:JAN(?:UARY)?|FEB(?:RUARY)?|MAR(?:CH)?|APR(?:IL)?|MAY|JUN(?:E)?|JUL(?:Y)?|AUG(?:UST)?|SEP(?:TEMBER)?|OCT(?:OBER)?|NOV(?:EMBER)?|DEC(?:EMBER)?)\s+\d{1,2},?\s+\d{2,4}|\d{1,2}\s+(?:JAN(?:UARY)?|FEB(?:RUARY)?|MAR(?:CH)?|APR(?:IL)?|MAY|JUN(?:E)?|JUL(?:Y)?|AUG(?:UST)?|SEP(?:TEMBER)?|OCT(?:OBER)?|NOV(?:EMBER)?|DEC(?:EMBER)?)\s+\d{2,4})/gi;
  const certificateKind = /CERT|TRAINING|8140/i.test(kind),
    completion = /(?:DATE\s+(?:OF\s+)?COMPLETION|COMPLETION\s+DATE|DATE\s+COMPLETED|COMPLETED\s+(?:ON|DATE))/i,
    certification = /(?:DATE\s+CERTIFIED|CERTIFICATION\s+DATE|CERTIFICATE\s+DATE|DATE\s+EARNED)/i,
    issued = /(?:DATE\s+ISSUED|ISSUE\s+DATE|ISSUED\s+ON)/i,
    signature = /(?:DATE\s+(?:SIGNED|OF\s+SIGNATURE)|SIGNED\s+(?:ON|DATE)|SIGNATURE\s+DATE)/i,
    excluded =
      /(?:EXPIR(?:ATION|Y|ES?)\s*(?:DATE)?|VALID\s+(?:THROUGH|UNTIL)|RENEW(?:AL)?\s*(?:DATE)?|PRINT(?:ED)?\s*(?:ON|DATE)?|DATE\s+PRINTED|GENERATED\s*(?:ON|DATE)?|DATE\s+GENERATED|DOWNLOAD(?:ED)?\s*(?:ON|DATE)?|DATE\s+OF\s+BIRTH|\bDOB\b|REVISION\s+DATE|MODIFIED\s+(?:ON|DATE)?|CURRENT\s+DATE)/i;
  const candidates: {date: string; score: number; context: string}[] = [];
  for (const match of text.matchAll(datePattern)) {
    const date = parseCalendarDate(match[0]);
    if (!date) continue;
    const index = match.index ?? 0,
      before = clean(text.slice(Math.max(0, index - 120), index), 160).toUpperCase(),
      after = clean(
        text.slice(index + match[0].length, Math.min(text.length, index + match[0].length + 120)),
        160
      ).toUpperCase(),
      beforeNear = before.slice(-80),
      afterNear = after.slice(0, 80),
      context = clean(text.slice(Math.max(0, index - 120), Math.min(text.length, index + match[0].length + 120)), 340),
      labelBefore = (pattern: RegExp) => new RegExp(`(?:${pattern.source})\\s*[:#-]?\\s*$`, 'i').test(beforeNear),
      labelAfter = (pattern: RegExp) => new RegExp(`^\\s*[:#-]?\\s*(?:${pattern.source})`, 'i').test(afterNear),
      labelNear = (pattern: RegExp) => labelBefore(pattern) || labelAfter(pattern);
    let score = 0;
    if (labelNear(completion)) score = 30;
    else if (labelNear(certification)) score = 28;
    else if (labelNear(signature)) score = 26;
    else if (labelNear(issued)) score = 24;
    else if (!certificateKind && /(?:^|\s)DATE\s*[:#-]?\s*$/i.test(beforeNear)) score = 3;
    if (labelBefore(excluded)) score = -50;
    candidates.push({date, score, context});
  }
  const usable = candidates
      .filter(candidate => candidate.score >= (certificateKind ? 20 : 2))
      .sort((a, b) => b.score - a.score),
    best = usable[0],
    runnerUp = usable.find(candidate => candidate.date !== best?.date);
  if (!best || runnerUp?.score === best.score) return;
  return best;
}

export function analyzeDocumentText(
  text: string,
  filename: string,
  users: RenamerUser[],
  defaultOrganization = '',
  aliases: RecognitionAlias[] = []
): RenamerAnalysis {
  const legacyKind = detectKind(text, filename),
    pdfIdentity = labeledName(text),
    contentMatches = identifyUsers(text, filename, users),
    [topMatch, nextMatch] = contentMatches,
    legacyMatched =
      topMatch && (nextMatch === undefined || topMatch.score > nextMatch.score) ? topMatch.user : undefined,
    onlyPrivilegedType = legacyMatched?.privilegedTypes.length === 1 ? legacyMatched.privilegedTypes[0] : undefined,
    signed = signedDate(text, legacyKind),
    documentDate = signed && signed.score >= 2 ? signed : undefined,
    upper = normalized(`${text}\n${filename}`),
    // The filename's GEN or PRIV marker decides the role: every DD2875 prints "PRIVILEGED" as a checkbox label, so the
    // form's text names that role on a General SAAR too. The text is read only when the filename carries no marker.
    filenameLabel = legacyKind === 'SAAR' ? saarLabelFromFilename(filename) : undefined,
    role: RenamerAnalysis['role'] =
      legacyKind !== 'SAAR'
        ? ''
        : filenameLabel
          ? filenameLabel.role
          : /\bPRIV(?:ILEGED)?\b/.test(upper)
            ? 'PRIV'
            : /\bGEN(?:ERAL)?\b/.test(upper)
              ? 'GEN'
              : '',
    privilegedType =
      role !== 'PRIV'
        ? ''
        : filenameLabel?.privilegedType
          ? normalizePrivilegedType(filenameLabel.privilegedType)
          : onlyPrivilegedType !== undefined
            ? normalizePrivilegedType(onlyPrivilegedType)
            : '',
    matchable = users.map((user, index) => ({
      id: user.id ?? `renamer-${index}`,
      last: user.last,
      first: user.first,
      organization: user.organization,
      email: user.email ?? '',
      disabled: user.disabled ?? false
    }));
  const decision = recognizeEvidence({
    filename,
    authoritativeOrganization: defaultOrganization,
    users: matchable,
    pdfIdentity,
    pdfDate: documentDate?.date,
    pdfArtifactKinds: detectKinds(text, filename),
    role,
    privilegedType,
    aliases,
    contentCandidateUserIds: contentMatches
      .map(match => matchable[users.indexOf(match.user)]?.id)
      .filter((value): value is string => !!value),
    canonicalFilename: proposal =>
      buildTrackerFilename({
        kind: proposal.artifactKind ?? '',
        first: proposal.identity?.first ?? '',
        last: proposal.identity?.last ?? '',
        organization: proposal.organization ?? '',
        date: proposal.date ?? '',
        role: proposal.role ?? '',
        privilegedType: proposal.privilegedType ?? ''
      })
  });
  const proposal = decision.proposal,
    evidence = [
      `Original filename: ${filename}`,
      ...decision.reasons,
      ...decision.vetoes.map(value => `Review required: ${value}`)
    ];
  if (documentDate) evidence.push(`Document date source: ${documentDate.context}`);
  const result = {
    kind: proposal?.artifactKind ?? legacyKind,
    first: proposal?.identity?.first ?? pdfIdentity?.first ?? '',
    last: proposal?.identity?.last ?? pdfIdentity?.last ?? '',
    organization: proposal?.organization ?? defaultOrganization,
    date: proposal?.date ?? documentDate?.date ?? '',
    role,
    privilegedType,
    evidence
  };
  const complete =
      !!result.kind &&
      !!result.first &&
      !!result.last &&
      !!result.organization &&
      !!result.date &&
      (result.kind !== 'SAAR' || !!result.role) &&
      (result.role !== 'PRIV' || !!result.privilegedType),
    reviewable =
      !!result.first && !!result.last && !!result.organization && !!result.date && decision.vetoes.length > 0;
  return {
    ...result,
    confidence: decision.automatic ? 'High' : complete || reviewable ? 'Review' : 'Manual',
    score: decision.score,
    margin: decision.margin,
    vetoes: decision.vetoes,
    candidates: decision.candidates,
    normalizedPattern: decision.normalizedPattern,
    decisionSource: decision.decisionSource
  };
}

export function applySaarFormFallback(
  analysis: RenamerAnalysis,
  identity?: {first: string; last: string},
  organization?: string
): RenamerAnalysis {
  return {
    ...analysis,
    kind: 'SAAR',
    first: analysis.first || clean(identity?.first ?? '', 100),
    last: analysis.last || clean(identity?.last ?? '', 100),
    organization: analysis.organization || clean(organization ?? '', 100)
  };
}

export function buildTrackerFilename(
  input: Pick<RenamerAnalysis, 'kind' | 'first' | 'last' | 'organization' | 'date' | 'role' | 'privilegedType'>
) {
  const last = token(input.last),
    first = token(input.first),
    organization = token(input.organization),
    dateMatch = input.date.match(/^(\d{4})-(\d{2})-(\d{2})$/);
  if (!last || !first || !organization || !dateMatch || !input.kind) return;
  const month = +requiredGroup(dateMatch, 2),
    date = `${dateMatch[3]}${months[month - 1] ?? ''}${dateMatch[1]}`;
  if (!months[month - 1]) return;
  let kind = input.kind === 'DTA Training' ? 'DTA_Training' : token(input.kind);
  if (input.kind === 'SAAR') {
    if (!input.role) return;
    kind = input.role === 'PRIV' ? `PRIV_${token(normalizePrivilegedType(input.privilegedType))}_SAAR` : 'GEN_SAAR';
    if (kind.includes('__')) return;
  }
  const value = `${last}_${first}_(${organization})_${kind}_${date}.pdf`;
  return value.length <= 180 ? value : undefined;
}
