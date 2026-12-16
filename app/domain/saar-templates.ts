import {saarStageKeys, type SaarFieldMap} from './saar-stages.ts';

/**
 * One blank DD 2875 a system keeps, with the signature map the operator confirmed for it. A system can keep several,
 * for example the current revision and the one being phased out, so returned copies on either form are recognized.
 * `fields` are the blank's signature field names, read by the application layer from the stored PDF.
 */
export type SaarTemplate = {
  id: string;
  label: string;
  filename: string;
  sha256: string;
  size: number;
  saved: string;
  map: SaarFieldMap;
  fields: string[];
};

/** A template as the launcher reports it, before its blank PDF is read. */
export type StoredSaarTemplate = Omit<SaarTemplate, 'fields'>;

/** A template file the launcher could not use, with the reason; the other templates still work. */
export type SaarTemplateProblem = {id: string; filename: string; problem: string};

/** Every usable template and the one new requests attach. */
export type SaarTemplateSet = {templates: SaarTemplate[]; defaultId: string | null};

/** Template ids the launcher accepts: the first template "blank", then rev2 through rev9999. */
export const saarTemplateIdPattern = /^(?:blank|rev(?:[2-9]|[1-9][0-9]{1,3}))$/;

/**
 * True for a label the launcher accepts once trimmed: up to 80 printable characters with no semicolon (the launcher
 * writes the label into a ';'-separated audit line). Control, format (bidi or zero-width), line and paragraph
 * separator, surrogate, private-use and unassigned characters are refused, as the launcher refuses them.
 */
export function printableSaarTemplateLabel(label: string): boolean {
  return (
    label.length <= 80 &&
    !/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\p{Co}\p{Cn};]/u.test(label) &&
    // The launcher checks UTF-16 units, so any surrogate (an emoji included) is refused there too.
    !/[\uD800-\uDFFF]/.test(label)
  );
}

/** The name the operator sees: the label, else "DD 2875 (first template)" for the original form, else the file name. */
export function saarTemplateLabel(template: Pick<StoredSaarTemplate, 'id' | 'label' | 'filename'>): string {
  return template.label || (template.id === 'blank' ? 'DD 2875 (first template)' : template.filename);
}

/** The default template, if it is usable. */
export function defaultSaarTemplate<T extends {id: string}>(set: {templates: T[]; defaultId: string | null}) {
  return set.templates.find(template => template.id === set.defaultId);
}

/** True when two forms have exactly the same signature field names (as readSaarSignatureFields cleans them). */
export function sameSignatureFieldSet(left: readonly string[], right: readonly string[]): boolean {
  const a = new Set(left),
    b = new Set(right);
  return a.size === b.size && [...a].every(name => b.has(name));
}

const mappedNames = (map: SaarFieldMap) =>
  saarStageKeys.map(stage => map[stage]).filter((name): name is string => !!name);

const sameMap = (left: SaarFieldMap, right: SaarFieldMap) =>
  saarStageKeys.every(stage => (left[stage] || '') === (right[stage] || ''));

export type SaarTemplateMatch =
  | {template: SaarTemplate}
  | {problem: 'none'; missing: {label: string; names: string[]}[]}
  | {problem: 'ambiguous'; labels: string[]};

/**
 * Which stored template a SAAR copy is, from its signature field names. Nothing is guessed:
 * 1. a template whose blank has exactly the copy's signature fields is the match;
 * 2. otherwise every template whose mapped fields are all on the copy is a candidate. When all candidates map the
 *    stages to the same fields the stages read the same either way, so the default (or the first) is used;
 * 3. candidates with different maps are ambiguous, and no candidate at all means the copy is none of these forms.
 */
export function matchSaarTemplate(
  copyFieldNames: readonly string[],
  templates: readonly SaarTemplate[],
  defaultId: string | null
): SaarTemplateMatch {
  const present = new Set(copyFieldNames),
    exact = templates.filter(
      template => template.fields.length > 0 && sameSignatureFieldSet(template.fields, copyFieldNames)
    );
  const [onlyExact] = exact;
  if (exact.length === 1 && onlyExact) return {template: onlyExact};
  const pool = exact.length
    ? exact
    : templates.filter(template => mappedNames(template.map).every(name => present.has(name)));
  const [first] = pool;
  if (!first)
    return {
      problem: 'none',
      missing: templates.map(template => ({
        label: saarTemplateLabel(template),
        names: mappedNames(template.map).filter(name => !present.has(name))
      }))
    };
  if (pool.every(template => sameMap(template.map, first.map)))
    return {template: pool.find(template => template.id === defaultId) ?? first};
  return {problem: 'ambiguous', labels: pool.map(saarTemplateLabel)};
}

/** A template problem as shown on its own, naming the file once (most launcher problems already name it). */
export function saarTemplateProblemText(problem: SaarTemplateProblem): string {
  const file = `Template\\${problem.filename}`;
  return problem.problem.includes(file) ? problem.problem : `${file}: ${problem.problem}`;
}
