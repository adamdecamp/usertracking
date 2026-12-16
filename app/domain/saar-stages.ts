import {labelNamesBothPartIvColumns, laterChangeSignatureRow} from './saar-signature-labels.ts';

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
 * "Supervisor User Signature" is the supervisor's and "PM/GOV Sponsor" is the sponsor's, not the PM's (the sponsor is
 * checked before "PM" and "PROGRAM MANAGER").
 */
const stagePatterns: readonly [SaarStageKey, RegExp][] = [
  ['accountCreated', /\b(?:CREATED|PROCESSED)\b/],
  ['securityManager', /\bSECURITY ?MANAGER\b|\bSEC ?MGR\b|\bSECMGR\b/],
  ['isso', /\b(?:IAO|ISSO|IASO|ISSM|APPOINTEE)\b/],
  ['supervisor', /\b(?:SUPERVISOR|SUPV|SPONSOR)\b/],
  ['informationOwner', /\b(?:OWNER|OPR|PM)\b|\bPROGRAM MANAGER\b/],
  ['requester', /\b(?:USER|REQUESTER|REQUESTOR|APPLICANT)\b/]
];

/**
 * Fields that never sign a new request: disabling an account, the account-modification blocks, and the Part IV rows
 * after the first, which record later accounts on the same form.
 */
const notARequestStage = /\b(?:DISABLED|MOD|MODIFICATION)\b|\bROW [2-9]\b/;
/** A printed label also rules out the annual revalidation blocks. */
const notARequestLabel = /\b(?:DISABLED|MOD|MODIFICATION|REVALIDATION)\b/;

/** A signature field as setup reads it: its name and, when the page prints one, the label above it and that row. */
export type SaarSignatureFieldText = {name: string; label?: string | undefined; labelRow?: string | undefined};

const stageFromWords = (words: string) => stagePatterns.find(([, pattern]) => pattern.test(words))?.[0];

/** True when a signature field's name says nothing about whose signature it is, for example "Signature13". */
export function saarSignatureNameIsGeneric(fieldName: string): boolean {
  const name = normalized(fieldName);
  return !notARequestStage.test(name) && !stageFromWords(name);
}

/**
 * The stage a field suggests, and whether only its printed label said so. The name decides first; the label is read
 * only when the name says nothing at all (for example "Signature13"), and never in an account-modification or
 * revalidation row or from a label that names both Part IV columns (a whole row read as one).
 */
function stageSource(field: SaarSignatureFieldText): {stage: SaarStageKey; fromLabel: boolean} | undefined {
  const name = normalized(field.name);
  if (notARequestStage.test(name)) return;
  const fromName = stageFromWords(name);
  if (fromName) return {stage: fromName, fromLabel: false};
  if (
    !field.label ||
    laterChangeSignatureRow({label: field.label, row: field.labelRow ?? ''}) ||
    labelNamesBothPartIvColumns(field.label)
  )
    return;
  const label = normalized(field.label);
  if (notARequestLabel.test(label)) return;
  const fromLabel = stageFromWords(label);
  return fromLabel ? {stage: fromLabel, fromLabel: true} : undefined;
}

/**
 * The stage a signature field suggests, or undefined when it does not say. The field name decides first; only a name
 * that says nothing (for example "Signature13") falls back to the label printed above the field.
 */
export function suggestedSaarStage(
  fieldName: string,
  printed: {label?: string | undefined; labelRow?: string | undefined} = {}
): SaarStageKey | undefined {
  return stageSource({...printed, name: fieldName})?.stage;
}

/**
 * A stage is suggested only when exactly one signature field's name says it, or, when no name does, exactly one
 * field's printed label; otherwise the operator chooses. The one exception is Part IV on a form whose rows all print
 * "Created By" over generically named fields: the first of them, the top row as fields come in form order, is suggested.
 * Fields are names, or names with their printed labels.
 */
export function suggestSaarFieldMap(fields: readonly (string | SaarSignatureFieldText)[]): SaarFieldMap {
  const map: SaarFieldMap = {},
    read = fields.map(field => {
      const text = typeof field === 'string' ? {name: field} : field;
      return {name: text.name, source: stageSource(text)};
    });
  for (const stage of saarStageKeys) {
    const byName = read.filter(field => field.source?.stage === stage && !field.source.fromLabel),
      byLabel = read.filter(field => field.source?.stage === stage && field.source.fromLabel),
      [onlyName] = byName,
      [firstLabel] = byLabel;
    if (byName.length === 1 && onlyName) map[stage] = onlyName.name;
    else if (!byName.length && firstLabel && (byLabel.length === 1 || stage === 'accountCreated'))
      map[stage] = firstLabel.name;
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
