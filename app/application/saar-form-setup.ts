import {sha256Bytes} from '../backup-utils.ts';
import {saarFieldMapProblems, saarStageKeys, suggestSaarFieldMap, type SaarFieldMap} from '../domain/saar-stages.ts';
import {
  printableSaarTemplateLabel,
  sameSignatureFieldSet,
  saarTemplateIdPattern,
  saarTemplateLabel,
  type SaarTemplate,
  type SaarTemplateProblem,
  type SaarTemplateSet,
  type StoredSaarTemplate
} from '../domain/saar-templates.ts';
import {
  decodeSaarFormStatus,
  decodeSaarTemplatesStatus,
  type SaarFormStatus,
  type SaarTemplatesStatus
} from '../infrastructure/saar-form-contract.ts';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders.ts';
import {readSaarSignatureFields, type SaarSignatureField} from '../saar-form-utils.ts';

export type SaarFormRequest = (action: string, init?: RequestInit) => Promise<Response>;
export type SaarFormAnalysis = {fields: SaarSignatureField[]; suggested: SaarFieldMap};

/**
 * How the stage picker names a field: its name, then its page and the label printed above it when known, for example
 * "Signature13 — page 1: ORGANIZATION PM/GOV SPONSOR'S DIGITAL SIGNATURE". A leading block number is left off the label.
 */
export function saarFieldChoiceLabel(field: Pick<SaarSignatureField, 'name' | 'page' | 'label'>): string {
  const printed = (field.label ?? '').replace(/^\d{1,2}[a-z]?\.\s*/i, '').trim(),
    label = printed.length > 120 ? `${printed.slice(0, 119)}…` : printed,
    where = field.page ? `page ${field.page}` : '';
  if (where && label) return `${field.name} — ${where}: ${label}`;
  if (where) return `${field.name} (${where})`;
  return label ? `${field.name} — ${label}` : field.name;
}

/** The launcher keeps the blank form within the 25 MB report limit. */
export const saarFormLimit = 25 * 1024 * 1024;

/**
 * Reads a chosen blank DD 2875: its signature fields in layout order, the label printed above each one, and the stage
 * each one's name suggests, or, for a field whose name says nothing (for example "Signature13"), its printed label. A
 * form with any field already signed is refused, because RAPTOR fills this form for every new request.
 */
export async function analyzeSaarForm(bytes: Uint8Array): Promise<SaarFormAnalysis> {
  if (!bytes.length || bytes.length > saarFormLimit) throw new Error('Choose a DD 2875 PDF of up to 25 MB.');
  const fields = await readSaarSignatureFields(bytes, {labels: true});
  if (!fields.length)
    throw new Error(
      'This PDF has no signature fields, so it is not a fillable DD 2875. Choose the official blank form.'
    );
  const signed = fields.filter(field => field.signed);
  if (signed.length)
    throw new Error(
      `This form is already signed (${signed.map(field => field.name).join(', ')}). Choose the blank DD 2875.`
    );
  return {fields, suggested: suggestSaarFieldMap(fields)};
}

/** Only the stages that have a field chosen, so an optional stage left blank is not sent. */
export function chosenSaarFieldMap(map: SaarFieldMap): SaarFieldMap {
  return Object.fromEntries(saarStageKeys.filter(stage => !!map[stage]).map(stage => [stage, map[stage]]));
}

/** The default template in the launcher's original shape. */
export async function readSaarFormStatus(request: SaarFormRequest): Promise<SaarFormStatus> {
  return decodeJsonResponse(await request('saar-form'), 'DD 2875 form', decodeSaarFormStatus);
}

/** Every stored template as the launcher lists it, without reading the blank PDFs. */
export async function readSaarTemplateStatus(request: SaarFormRequest): Promise<SaarTemplatesStatus> {
  return decodeJsonResponse(await request('saar-form'), 'DD 2875 form', decodeSaarTemplatesStatus);
}

/**
 * Signature field names of each blank already read, by its id and SHA-256, so a blank is downloaded once per session. A blank
 * whose download did not match that hash or whose PDF could not be read is remembered too, with its problem, so it is
 * not downloaded again on every read; a launcher that refused the download (for example while busy) is asked again.
 */
const blankFields = new Map<string, string[] | {problem: string}>();

async function templateFields(request: SaarFormRequest, template: StoredSaarTemplate): Promise<string[]> {
  const cached = blankFields.get(`${template.id}:${template.sha256}`);
  if (cached && 'problem' in cached) throw new Error(cached.problem);
  if (cached) return cached;
  const response = await request(`saar-file?file=${encodeURIComponent(template.id)}`);
  if (!response.ok)
    throw new Error(
      (await response.text().catch(() => '')).slice(0, 300) || `Template\\${template.filename} could not be read.`
    );
  const bytes = new Uint8Array(await response.arrayBuffer()),
    remember = (problem: string) => {
      blankFields.set(`${template.id}:${template.sha256}`, {problem});
      return new Error(problem);
    };
  if ((await sha256Bytes(bytes)) !== template.sha256)
    throw remember(`Template\\${template.filename} no longer matches the SHA-256 recorded when it was saved.`);
  let fields: string[];
  try {
    fields = (await readSaarSignatureFields(bytes)).map(field => field.name);
  } catch (caught) {
    throw remember(caught instanceof Error ? caught.message : `Template\\${template.filename} could not be read.`);
  }
  blankFields.set(`${template.id}:${template.sha256}`, fields);
  return fields;
}

export type SaarTemplatesRead = SaarTemplateSet & {problems: SaarTemplateProblem[]};

export type ReadSaarTemplatesOptions = {
  /**
   * False skips the download when only one template is stored: matching a copy against a single template uses its map
   * alone, so its blank's fields change nothing. Saving a form still reads every blank.
   */
  readSingleBlank?: boolean | undefined;
};

/**
 * Every usable template with its blank's signature fields, which matching compares against each copy. A blank that
 * cannot be read stays usable by its map alone and is listed as a problem.
 */
export async function readSaarTemplates(
  request: SaarFormRequest,
  {readSingleBlank = true}: ReadSaarTemplatesOptions = {}
): Promise<SaarTemplatesRead> {
  const status = await readSaarTemplateStatus(request),
    problems = [...status.problems],
    templates: SaarTemplate[] = [];
  if (!readSingleBlank && status.templates.length === 1)
    return {
      templates: status.templates.map(template => ({...template, fields: []})),
      defaultId: status.defaultId,
      problems
    };
  for (const template of status.templates) {
    let fields: string[] = [];
    try {
      fields = await templateFields(request, template);
    } catch (caught) {
      problems.push({
        id: template.id,
        filename: template.filename,
        problem: caught instanceof Error ? caught.message : 'The blank form could not be read.'
      });
    }
    templates.push({...template, fields});
  }
  return {templates, defaultId: status.defaultId, problems};
}

const bytesToBase64 = (bytes: Uint8Array) => {
  let binary = '';
  for (let offset = 0; offset < bytes.length; offset += 0x8000)
    binary += String.fromCharCode(...bytes.subarray(offset, offset + 0x8000));
  return btoa(binary);
};

export type SaveSaarFormOptions = {
  /** A short name such as "Current (2022)"; up to 80 printable characters, with no semicolon. */
  label?: string | undefined;
  /** The template to replace; without it the form is added as a new template. */
  id?: string | undefined;
  /** Attach this form to new requests from now on. */
  makeDefault?: boolean | undefined;
};

/**
 * Stores a blank form and its signature map, after checking the map against the form again. Without an id it is added
 * as another template; with an id it replaces that template only. A form another template already holds, or one with
 * the same signature fields, is refused: RAPTOR could not tell their returned copies apart.
 */
export async function saveSaarForm(
  request: SaarFormRequest,
  bytes: Uint8Array,
  map: SaarFieldMap,
  options: SaveSaarFormOptions = {}
): Promise<SaarTemplatesStatus> {
  const {fields} = await analyzeSaarForm(bytes),
    names = fields.map(field => field.name),
    chosen = chosenSaarFieldMap(map),
    problems = saarFieldMapProblems(chosen, names),
    label = (options.label ?? '').trim();
  if (problems.length) throw new Error(problems.join(' '));
  if (!printableSaarTemplateLabel(label))
    throw new Error('Keep the label to 80 characters of plain text, with no semicolon.');
  if (options.id !== undefined && !saarTemplateIdPattern.test(options.id))
    throw new Error('That is not a DD 2875 template RAPTOR keeps.');
  const stored = await readSaarTemplates(request),
    sha256 = await sha256Bytes(bytes);
  if (
    options.id !== undefined &&
    !stored.templates.some(template => template.id === options.id) &&
    !stored.problems.some(problem => problem.id === options.id)
  )
    throw new Error('That template is no longer stored. Open DD 2875 Form again.');
  const others = stored.templates.filter(template => template.id !== options.id),
    duplicate = others.find(template => template.sha256 === sha256);
  if (duplicate) throw new Error(`This form is already stored as ${saarTemplateLabel(duplicate)}.`);
  const same = others.find(template => template.fields.length > 0 && sameSignatureFieldSet(template.fields, names));
  if (same) throw new Error(`This is the same form as ${saarTemplateLabel(same)}; use Replace on that template.`);
  const response = await request('saar-form', {
    method: 'POST',
    headers: {'Content-Type': 'application/json'},
    body: JSON.stringify({
      pdf: bytesToBase64(bytes),
      sha256,
      map: chosen,
      ...(label ? {label} : {}),
      ...(options.id !== undefined ? {id: options.id} : {}),
      ...(options.makeDefault ? {makeDefault: true} : {})
    })
  });
  return decodeJsonResponse(response, 'DD 2875 form', decodeSaarTemplatesStatus);
}

/** Makes a stored template the one new requests attach. */
export async function setSaarDefaultTemplate(request: SaarFormRequest, id: string): Promise<SaarTemplatesStatus> {
  if (!saarTemplateIdPattern.test(id)) throw new Error('That is not a DD 2875 template RAPTOR keeps.');
  const response = await request('saar-form', {
    method: 'POST',
    headers: {'Content-Type': 'application/json'},
    body: JSON.stringify({op: 'default', id})
  });
  return decodeJsonResponse(response, 'DD 2875 form', decodeSaarTemplatesStatus);
}
