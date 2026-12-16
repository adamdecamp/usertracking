import {oneLineText} from '../error-utils.ts';
import type {SaarFormFields, SaarIdentity} from '../saar-form-utils.ts';

export type SaarEmailSource = 'SAAR AcroForm' | 'DD2875 XFA' | 'Selectable PDF Text';
export type SaarReadResult = {
  email: string;
  emailSource?: SaarEmailSource | undefined;
  identity?: SaarIdentity | undefined;
  organization?: string | undefined;
  designation?: 'MIL' | 'CIV' | 'CTR' | undefined;
  requestDate?: string | undefined;
  createdDate?: string | undefined;
  disabledDate?: string | undefined;
  createdBySigned?: boolean | undefined;
  disabledBySigned?: boolean | undefined;
  signedFieldNames?: string[] | undefined;
  format?: 'AcroForm' | 'XFA' | undefined;
  pdfName?: string | undefined;
  error?: string | undefined;
  manualEntryAllowed?: boolean | undefined;
  encryptedFilenameOverride?: boolean | undefined;
  emailRecoveryAttempted: boolean;
};

export const validSaarEmail = (value: string) =>
  value.length <= 254 && /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(value);
export const notFillableSaarError = 'The SAAR is not a supported fillable AcroForm or DD2875 XFA PDF.';

/** The SAAR result built from its form fields and the email that was found, exactly as reading the file produces it. */
export function saarReadBase(
  fields: SaarFormFields,
  email: string,
  emailSource: SaarEmailSource | undefined,
  pdfName: string,
  recoverOfficialEmailFromText: boolean
): SaarReadResult {
  return {
    email,
    emailSource,
    identity: fields.identity,
    organization: fields.organization,
    designation: fields.designation,
    requestDate: fields.requestDate,
    createdDate: fields.createdDate,
    disabledDate: fields.disabledDate,
    createdBySigned: fields.createdBySigned,
    disabledBySigned: fields.disabledBySigned,
    signedFieldNames: fields.signedFieldNames,
    format: fields.format,
    pdfName,
    emailRecoveryAttempted: !!email || recoverOfficialEmailFromText
  };
}

/** The email the form itself holds, and where it came from; empty when the field is blank or invalid. */
export function saarFieldEmail(fields: SaarFormFields): {email: string; emailSource?: SaarEmailSource} {
  const fieldEmail = oneLineText(fields.email ?? ''),
    email = validSaarEmail(fieldEmail) ? fieldEmail : '';
  return email ? {email, emailSource: fields.format === 'XFA' ? 'DD2875 XFA' : 'SAAR AcroForm'} : {email: ''};
}

/**
 * The SAAR result from form fields Sync already read during its content check, so the file is not read again. Undefined
 * when the email must be recovered from the PDF text, which needs the file itself.
 */
export function saarReadFromFields(
  fields: SaarFormFields,
  pdfName: string,
  recoverOfficialEmailFromText: boolean
): SaarReadResult | undefined {
  if (!fields.fillable)
    return {email: '', error: notFillableSaarError, emailRecoveryAttempted: recoverOfficialEmailFromText};
  const {email, emailSource} = saarFieldEmail(fields);
  if (!email && recoverOfficialEmailFromText) return undefined;
  return saarReadBase(fields, email, emailSource, pdfName, recoverOfficialEmailFromText);
}
