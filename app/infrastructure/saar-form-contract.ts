import {saarStageKeys, type SaarFieldMap, type SaarStageKey} from '../domain/saar-stages.ts';
import {
  printableSaarTemplateLabel,
  saarTemplateIdPattern,
  type SaarTemplateProblem,
  type StoredSaarTemplate
} from '../domain/saar-templates.ts';
import {
  booleanValue,
  numberValue,
  objectValue,
  optionalString,
  RuntimeDecodeError,
  stringValue,
  type RuntimeDecoder
} from './runtime-decoders.ts';

/**
 * The launcher's record of a system's default blank DD 2875: its hash, when it was set up, and the signature map. The
 * top-level reply keeps this shape for the default template, so older readers still work.
 */
export type SaarFormStatus =
  | {configured: false; problem?: string}
  | {configured: true; filename: string; sha256: string; size: number; saved: string; map: SaarFieldMap};

/** Every DD 2875 template the system keeps: the usable ones, the default, and any template file with a problem. */
export type SaarTemplatesStatus = {
  form: SaarFormStatus;
  defaultId: string | null;
  templates: StoredSaarTemplate[];
  problems: SaarTemplateProblem[];
};

const context = 'DD 2875 form';
const maxSaarFormBytes = 25 * 1024 * 1024;

export function decodeSaarFieldMap(value: unknown, path: string): SaarFieldMap {
  const record = objectValue(value, context, path),
    map: SaarFieldMap = {};
  for (const [key, field] of Object.entries(record)) {
    if (!(saarStageKeys as readonly string[]).includes(key))
      throw new RuntimeDecodeError(context, `${path}.${key}`, 'a known signature stage');
    map[key as SaarStageKey] = stringValue(field, context, `${path}.${key}`, 300);
  }
  return map;
}

const sha256Value = (value: unknown, path: string) => {
  const sha256 = stringValue(value, context, path, 64);
  if (!/^[0-9a-f]{64}$/.test(sha256)) throw new RuntimeDecodeError(context, path, 'a SHA-256 hash');
  return sha256;
};

const templateIdValue = (value: unknown, path: string) => {
  const id = stringValue(value, context, path, 7);
  if (!saarTemplateIdPattern.test(id)) throw new RuntimeDecodeError(context, path, 'a DD 2875 template id');
  return id;
};

export const decodeSaarFormStatus: RuntimeDecoder<SaarFormStatus> = value => {
  const record = objectValue(value, context);
  if (!booleanValue(record.configured, context, '$.configured')) {
    const problem = optionalString(record, 'problem', context, 600);
    return problem ? {configured: false, problem} : {configured: false};
  }
  return {
    configured: true,
    filename: stringValue(record.filename, context, '$.filename', 180),
    sha256: sha256Value(record.sha256, '$.sha256'),
    size: numberValue(record.size, context, '$.size', 1, maxSaarFormBytes),
    saved: stringValue(record.saved, context, '$.saved', 40),
    map: decodeSaarFieldMap(record.map, '$.map')
  };
};

function decodeTemplateRow(value: unknown, path: string): StoredSaarTemplate | SaarTemplateProblem {
  const record = objectValue(value, context, path),
    id = templateIdValue(record.id, `${path}.id`),
    filename = stringValue(record.filename, context, `${path}.filename`, 180);
  if (record.problem !== undefined)
    return {id, filename, problem: stringValue(record.problem, context, `${path}.problem`, 600)};
  const label = record.label === undefined ? '' : stringValue(record.label, context, `${path}.label`, 80).trim();
  if (!printableSaarTemplateLabel(label)) throw new RuntimeDecodeError(context, `${path}.label`, 'printable text');
  if (record.default !== undefined) booleanValue(record.default, context, `${path}.default`);
  return {
    id,
    label,
    filename,
    sha256: sha256Value(record.sha256, `${path}.sha256`),
    size: numberValue(record.size, context, `${path}.size`, 1, maxSaarFormBytes),
    saved: stringValue(record.saved, context, `${path}.saved`, 40),
    map: decodeSaarFieldMap(record.map, `${path}.map`)
  };
}

/**
 * The template list. A reply from a launcher that keeps one form (no "templates") is read as that one form, the
 * template "blank". Rows come back first template first; an unusable row carries its problem instead of a map.
 */
export const decodeSaarTemplatesStatus: RuntimeDecoder<SaarTemplatesStatus> = value => {
  const form = decodeSaarFormStatus(value),
    record = objectValue(value, context);
  if (record.templates === undefined) {
    if (form.configured)
      return {form, defaultId: 'blank', templates: [{id: 'blank', label: '', ...form}], problems: []};
    return {
      form,
      defaultId: null,
      templates: [],
      problems: form.problem ? [{id: 'blank', filename: 'DD2875_Blank.pdf', problem: form.problem}] : []
    };
  }
  if (!Array.isArray(record.templates) || record.templates.length > 10000)
    throw new RuntimeDecodeError(context, '$.templates', 'an array of DD 2875 templates');
  const templates: StoredSaarTemplate[] = [],
    problems: SaarTemplateProblem[] = [],
    seen = new Set<string>();
  record.templates.forEach((item: unknown, index) => {
    const row = decodeTemplateRow(item, `$.templates[${index}]`);
    if (seen.has(row.id)) throw new RuntimeDecodeError(context, `$.templates[${index}].id`, 'a template id used once');
    seen.add(row.id);
    if ('problem' in row) problems.push(row);
    else templates.push(row);
  });
  const named =
    record.default === null || record.default === undefined ? null : templateIdValue(record.default, '$.default');
  // The launcher falls back to a usable template itself; a default that is not usable is never offered.
  const defaultId = templates.some(template => template.id === named) ? named : null;
  return {form, defaultId, templates, problems};
};
