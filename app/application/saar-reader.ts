import {errorDetail, oneLineText} from '../error-utils';
import {
  evidenceFileLimit,
  inspectEvidenceBytes,
  validateReadableOrStrictEncryptedEvidence
} from '../evidence-validation';
import {organizationFrom} from '../filename-utils';
import {OperationTimeoutError, withOperationTimeout} from '../operation-timeout';
import {
  notFillableSaarError,
  saarFieldEmail,
  saarReadBase,
  validSaarEmail,
  type SaarReadResult
} from './saar-read-result';
import {throwIfSyncCancelled} from '../sync-utils';

export type {SaarEmailSource, SaarReadResult} from './saar-read-result';

const validEmail = validSaarEmail;
const extractPdfText = async (
  bytes: Uint8Array,
  maxPages = 15,
  options: {signal?: AbortSignal | undefined; timeoutMs?: number | undefined} = {}
) => (await import('../pdf-text')).extractPdfText(bytes, maxPages, options);
const readSaarFormFields = async (bytes: Uint8Array, signal?: AbortSignal) =>
  (await import('../pdf-check-client')).readSaarFieldsOffThread(bytes, signal);

/** Reads only the bounded SAAR fields needed by ingestion and records where the email came from. */
export async function readSaarFileCore(
  source: File,
  recoverOfficialEmailFromText = true,
  signal?: AbortSignal
): Promise<SaarReadResult> {
  try {
    throwIfSyncCancelled(signal);
    if (source.size > evidenceFileLimit)
      return {
        email: '',
        error: 'The SAAR exceeds the 100 MB file limit.',
        emailRecoveryAttempted: recoverOfficialEmailFromText
      };
    const inspected = inspectEvidenceBytes(source.name, new Uint8Array(await source.arrayBuffer()));
    throwIfSyncCancelled(signal);
    if (
      inspected.encryptedPdf &&
      (await validateReadableOrStrictEncryptedEvidence(
        inspected,
        source.name,
        `Organizations/${organizationFrom(source.name) ?? ''}/${source.name}`
      ))
    )
      return {
        email: '',
        pdfName: inspected.pdfName,
        error:
          'The SAAR is encrypted. Its complete filename is accepted for evidence tracking, but its fields cannot be read; enter Official Email manually.',
        manualEntryAllowed: true,
        encryptedFilenameOverride: true,
        emailRecoveryAttempted: recoverOfficialEmailFromText
      };
    const fields = await readSaarFormFields(inspected.pdfBytes, signal);
    throwIfSyncCancelled(signal);
    if (!fields.fillable)
      return {email: '', error: notFillableSaarError, emailRecoveryAttempted: recoverOfficialEmailFromText};
    let {email, emailSource} = saarFieldEmail(fields);
    if (!email && recoverOfficialEmailFromText)
      try {
        const extracted = await extractPdfText(inspected.pdfBytes, 6, {signal, timeoutMs: 15000}),
          {officialEmailFromText, firstEmailFromText} = await import('../saar-form-utils'),
          textEmail = oneLineText(officialEmailFromText(extracted.text) ?? firstEmailFromText(extracted.text) ?? '');
        if (validEmail(textEmail)) {
          email = textEmail;
          emailSource = 'Selectable PDF Text';
        }
      } catch {}
    const base = saarReadBase(fields, email, emailSource, inspected.pdfName, recoverOfficialEmailFromText);
    if (!email && !recoverOfficialEmailFromText) return base;
    return email
      ? base
      : {
          ...base,
          error:
            'The SAAR OFFICIAL/ORGANIZATION E-MAIL ADDRESS field is empty or invalid, and no valid first email address was found from the top of the selectable PDF text.',
          manualEntryAllowed: true
        };
  } catch (error) {
    throwIfSyncCancelled(signal);
    if (error instanceof OperationTimeoutError) throw error;
    return {email: '', error: saarReadFailureMessage(error), emailRecoveryAttempted: recoverOfficialEmailFromText};
  }
}

const internalErrorNames = new Set(['TypeError', 'RangeError', 'ReferenceError', 'SyntaxError', 'InternalError']);
/** Operator wording for a SAAR that could not be parsed; internal parser faults such as "TypeError: Cannot read properties" are not shown. */
export function saarReadFailureMessage(error: unknown) {
  const internal = error instanceof Error && internalErrorNames.has(error.name),
    detail = internal ? '' : errorDetail(error, '');
  return `The SAAR is not a readable fillable PDF. ${detail || 'Its form fields could not be read. Attach the completed fillable SAAR, or check that the file opens normally in a PDF reader.'}`.trim();
}

export async function readSaarFile(
  source: File,
  recoverOfficialEmailFromText = true,
  signal?: AbortSignal
): Promise<SaarReadResult> {
  return withOperationTimeout(
    operationSignal => readSaarFileCore(source, recoverOfficialEmailFromText, operationSignal),
    {timeoutMs: 30000, message: 'The SAAR could not be read within 30 seconds.', signal}
  );
}
