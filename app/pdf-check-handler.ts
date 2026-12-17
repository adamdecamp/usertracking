import {inspectEvidenceBytes, validateReadableOrStrictEncryptedEvidence} from './evidence-validation.ts';
import type {SaarFormFields, SaarSignatureField} from './saar-form-utils.ts';

/** CPU-heavy PDF work that runs in a background worker so Sync does not freeze the page. */
export type PdfCheckRequest =
  | {
      id: number;
      op: 'check-evidence';
      bytes: Uint8Array;
      filename: string;
      gateFilename: string;
      path: string;
      rootName: string;
      requireSignature?: boolean;
      readSaarFields?: boolean;
    }
  | {id: number; op: 'saar-fields'; bytes: Uint8Array}
  | {id: number; op: 'saar-copy-fields'; bytes: Uint8Array};
/** A returned SAAR copy's signature fields and, when they can be read, its person fields. */
export type SaarCopyFields = {signatures: SaarSignatureField[]; form?: SaarFormFields};
export type PdfCheckResponse =
  {id: number; ok: true; value: unknown} | {id: number; ok: false; name: string; message: string};
export type PdfCheckWork = PdfCheckRequest extends infer R ? (R extends {id: number} ? Omit<R, 'id'> : never) : never;

/**
 * One evidence file's full content check, and what Sync needs from it later while its bytes are already in hand: the
 * SHA-256 of the file and of the PDF inside it, and for a SAAR its form fields. `saarFields` is absent for an encrypted
 * PDF or when the form cannot be read; Sync then reads the SAAR as before, which reports the problem.
 */
export type EvidenceCheck = {
  encryptedPdf: boolean;
  containerSha256: string;
  pdfSha256: string;
  pdfName: string;
  saarFields?: SaarFormFields;
};

/** Lowercase hex SHA-256, the same value as sha256Bytes in backup-utils, without loading that module into the worker. */
export async function sha256Digest(value: Uint8Array) {
  // Web Crypto copies its input itself; only a view on shared memory needs copying first.
  let source: Uint8Array<ArrayBuffer>;
  if (value.buffer instanceof ArrayBuffer) source = value as Uint8Array<ArrayBuffer>;
  else {
    source = new Uint8Array(value.byteLength);
    source.set(value);
  }
  const digest = await globalThis.crypto.subtle.digest('SHA-256', source);
  return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, '0')).join('');
}

/** Runs one request in the current thread. The worker uses it, and so does the page when no worker can start. */
export async function runPdfCheck(request: PdfCheckWork): Promise<EvidenceCheck | SaarFormFields | SaarCopyFields> {
  if (request.op === 'check-evidence') {
    const inspected = inspectEvidenceBytes(request.filename, request.bytes);
    const encryptedPdf = await validateReadableOrStrictEncryptedEvidence(
      inspected,
      request.gateFilename,
      request.path,
      request.rootName,
      undefined,
      {requireSignature: !!request.requireSignature}
    );
    // A plain PDF is its own container, so it is hashed once.
    const containerSha256 = await sha256Digest(request.bytes),
      pdfSha256 = inspected.pdfBytes === request.bytes ? containerSha256 : await sha256Digest(inspected.pdfBytes);
    let saarFields: SaarFormFields | undefined;
    // A SAAR whose form cannot be read is still valid evidence; Sync reads it again later and reports why.
    if (request.readSaarFields && !encryptedPdf)
      try {
        saarFields = await (await import('./saar-form-utils.ts')).readSaarFormFields(inspected.pdfBytes);
      } catch {
        saarFields = undefined;
      }
    return {encryptedPdf, containerSha256, pdfSha256, pdfName: inspected.pdfName, ...(saarFields ? {saarFields} : {})};
  }
  if (request.op === 'saar-fields') return (await import('./saar-form-utils.ts')).readSaarFormFields(request.bytes);
  if (request.op === 'saar-copy-fields') {
    const {readSaarSignatureFields, readSaarFormFields} = await import('./saar-form-utils.ts');
    const signatures = await readSaarSignatureFields(request.bytes),
      // Only the person and email are needed, so the printed Part IV labels are not read; a form whose person fields
      // cannot be read still has its signatures read.
      form = await readSaarFormFields(request.bytes, {partIvLabels: false}).catch(() => undefined);
    const copy: SaarCopyFields = {signatures, ...(form ? {form} : {})};
    return copy;
  }
  throw new Error('Unknown PDF check request.');
}

/** Turns a request into a message-safe response; errors keep their name and message. */
export async function handlePdfCheckRequest(request: PdfCheckRequest): Promise<PdfCheckResponse> {
  try {
    return {id: request.id, ok: true, value: await runPdfCheck(request)};
  } catch (error) {
    return {
      id: request.id,
      ok: false,
      name: error instanceof Error ? error.name : 'Error',
      message: error instanceof Error ? error.message : String(error)
    };
  }
}

export function errorFromPdfCheck(response: {name: string; message: string}) {
  const error = new Error(response.message);
  error.name = response.name;
  return error;
}
