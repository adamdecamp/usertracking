/**
 * The signature stages a DD 2875 (SAAR) passes through. Each information system maps every stage to one signature
 * field of its own blank form, because organizations and form revisions name, number and order their signature blocks
 * differently. A stage counts as signed only when its mapped field holds a completed digital signature; nothing is
 * inferred from names at signing time.
 */
export const saarStageKeys = [
  'requester',
  'supervisor',
  'informationOwner',
  'isso',
  'securityManager',
  'accountCreated'
] as const;
export type SaarStageKey = (typeof saarStageKeys)[number];
export type SaarFieldMap = {[Stage in SaarStageKey]?: string | undefined};

export const saarStageLabels: Record<SaarStageKey, string> = {
  requester: 'Requester',
  supervisor: 'Supervisor / Sponsor',
  informationOwner: 'Information Owner / PM',
  isso: 'ISSO / ISSM / IAO',
  securityManager: 'Security Manager',
  accountCreated: 'Account Created (Part IV)'
};

/** Only the Information Owner signature may be left out: many systems have no separate owner. */
export const saarStageOptional = (stage: SaarStageKey) => stage === 'informationOwner';

const normalized = (name: string) =>
  name
    .toUpperCase()
    .replace(/[^A-Z0-9]+/g, ' ')
    .trim();

/**
 * Words that name each stage's signature field, checked most specific first so that, for example, a field named
 * "Supervisor User Signature" is the supervisor's and "PM/GOV Sponsor" is the sponsor's, not the PM's.
 */
const stagePatterns: readonly [SaarStageKey, RegExp][] = [
  ['accountCreated', /\b(?:CREATED|PROCESSED)\b/],
  ['securityManager', /\bSECURITY ?MANAGER\b|\bSEC ?MGR\b|\bSECMGR\b/],
  ['isso', /\b(?:IAO|ISSO|IASO|ISSM|APPOINTEE)\b/],
  ['supervisor', /\b(?:SUPERVISOR|SUPV|SPONSOR)\b/],
  ['informationOwner', /\b(?:OWNER|OPR|PM)\b/],
  ['requester', /\b(?:USER|REQUESTER|REQUESTOR|APPLICANT)\b/]
];

/**
 * Fields that never sign a new request: disabling an account, the account-modification blocks, and the Part IV rows
 * after the first, which record later accounts on the same form.
 */
const notARequestStage = /\b(?:DISABLED|MOD|MODIFICATION)\b|\bROW [2-9]\b/;

/** The stage a signature field's name suggests, or undefined when the name does not say. */
export function suggestedSaarStage(fieldName: string): SaarStageKey | undefined {
  const name = normalized(fieldName);
  if (notARequestStage.test(name)) return;
  return stagePatterns.find(([, pattern]) => pattern.test(name))?.[0];
}

/** A stage is suggested only when exactly one signature field names it; otherwise the operator chooses. */
export function suggestSaarFieldMap(fieldNames: readonly string[]): SaarFieldMap {
  const map: SaarFieldMap = {};
  for (const stage of saarStageKeys) {
    const matches = fieldNames.filter(name => suggestedSaarStage(name) === stage);
    if (matches.length === 1) map[stage] = matches[0];
  }
  return map;
}

/** Problems that stop a map from being saved: a required stage with no field, a field the form lacks, or a field used twice. */
export function saarFieldMapProblems(map: SaarFieldMap, fieldNames: readonly string[]): string[] {
  const problems: string[] = [],
    available = new Set(fieldNames),
    used = new Map<string, SaarStageKey>();
  for (const stage of saarStageKeys) {
    const field = map[stage];
    if (!field) {
      if (!saarStageOptional(stage)) problems.push(`Choose the signature field for ${saarStageLabels[stage]}.`);
      continue;
    }
    if (!available.has(field))
      problems.push(`${saarStageLabels[stage]}: the form has no signature field named "${field}".`);
    const earlier = used.get(field);
    if (earlier)
      problems.push(`"${field}" is chosen for both ${saarStageLabels[earlier]} and ${saarStageLabels[stage]}.`);
    else used.set(field, stage);
  }
  return problems;
}

/**
 * The mapped stages in signing order: the order their signature fields appear on the form (page by page), with the
 * Part IV account-created signature always last. Forms differ here; one may have the Security Manager sign on page 1
 * before the sponsor. A field missing from the order keeps its place in the standard stage order after the others.
 */
export function saarStageOrder(map: SaarFieldMap, formFieldOrder: readonly string[] = []): SaarStageKey[] {
  const position = (stage: SaarStageKey) => {
    const index = formFieldOrder.indexOf(map[stage]!);
    return stage === 'accountCreated'
      ? Number.MAX_SAFE_INTEGER
      : index < 0
        ? formFieldOrder.length + saarStageKeys.indexOf(stage)
        : index;
  };
  return saarStageKeys.filter(stage => !!map[stage]).sort((left, right) => position(left) - position(right));
}

/** The mapped stages whose signature field is signed, in signing order. */
export function signedSaarStages(
  map: SaarFieldMap,
  signedFieldNames: readonly string[],
  formFieldOrder: readonly string[] = []
): SaarStageKey[] {
  const signed = new Set(signedFieldNames);
  return saarStageOrder(map, formFieldOrder).filter(stage => signed.has(map[stage]!));
}

/**
 * The stage a SAAR is waiting on: the first mapped stage in signing order that is not signed, or 'complete' once every
 * mapped stage is. A later signature never skips an earlier unsigned stage.
 */
export function nextSaarStage(
  map: SaarFieldMap,
  signedFieldNames: readonly string[],
  formFieldOrder: readonly string[] = []
): SaarStageKey | 'complete' {
  const signed = new Set(signedFieldNames);
  return saarStageOrder(map, formFieldOrder).find(stage => !signed.has(map[stage]!)) ?? 'complete';
}
