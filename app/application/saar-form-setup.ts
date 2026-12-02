import {sha256Bytes} from '../backup-utils.ts';
import {saarFieldMapProblems, saarStageKeys, suggestSaarFieldMap, type SaarFieldMap} from '../domain/saar-stages.ts';
import {decodeSaarFormStatus, type SaarFormStatus} from '../infrastructure/saar-form-contract.ts';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders.ts';
import {readSaarSignatureFields, type SaarSignatureField} from '../saar-form-utils.ts';

export type SaarFormRequest = (action: string, init?: RequestInit) => Promise<Response>;
export type SaarFormAnalysis = {fields: SaarSignatureField[]; suggested: SaarFieldMap};

/** The launcher keeps the blank form within the 25 MB report limit. */
export const saarFormLimit = 25 * 1024 * 1024;

/**
 * Reads a chosen blank DD 2875: its signature fields and the stage each one's name suggests. A form with any field
 * already signed is refused, because RAPTOR fills this form for every new request.
 */
export async function analyzeSaarForm(bytes: Uint8Array): Promise<SaarFormAnalysis> {
  if (!bytes.length || bytes.length > saarFormLimit) throw new Error('Choose a DD 2875 PDF of up to 25 MB.');
  const fields = await readSaarSignatureFields(bytes);
  if (!fields.length)
    throw new Error(
      'This PDF has no signature fields, so it is not a fillable DD 2875. Choose the official blank form.'
    );
  const signed = fields.filter(field => field.signed);
  if (signed.length)
    throw new Error(
      `This form is already signed (${signed.map(field => field.name).join(', ')}). Choose the blank DD 2875.`
    );
  return {fields, suggested: suggestSaarFieldMap(fields.map(field => field.name))};
}

/** Only the stages that have a field chosen, so an optional stage left blank is not sent. */
export function chosenSaarFieldMap(map: SaarFieldMap): SaarFieldMap {
  return Object.fromEntries(
    saarStageKeys.filter(stage => !!map[stage]).map(stage => [stage, map[stage]])
  ) as SaarFieldMap;
}

export async function readSaarFormStatus(request: SaarFormRequest): Promise<SaarFormStatus> {
  return decodeJsonResponse(await request('saar-form'), 'DD 2875 form', decodeSaarFormStatus);
}

const bytesToBase64 = (bytes: Uint8Array) => {
  let binary = '';
  for (let offset = 0; offset < bytes.length; offset += 0x8000)
    binary += String.fromCharCode(...bytes.subarray(offset, offset + 0x8000));
  return btoa(binary);
};

/** Stores the blank form and its signature map for the system, after checking the map against the form again. */
export async function saveSaarForm(
  request: SaarFormRequest,
  bytes: Uint8Array,
  map: SaarFieldMap
): Promise<SaarFormStatus> {
  const {fields} = await analyzeSaarForm(bytes),
    chosen = chosenSaarFieldMap(map),
    problems = saarFieldMapProblems(
      chosen,
      fields.map(field => field.name)
    );
  if (problems.length) throw new Error(problems.join(' '));
  const response = await request('saar-form', {
    method: 'POST',
    headers: {'Content-Type': 'application/json'},
    body: JSON.stringify({pdf: bytesToBase64(bytes), sha256: await sha256Bytes(bytes), map: chosen})
  });
  return decodeJsonResponse(response, 'DD 2875 form', decodeSaarFormStatus);
}
