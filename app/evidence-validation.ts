import {unzipSync} from 'fflate';
import type {PDFDocument} from 'pdf-lib';
import {organizationFromFolderPath} from './document-renamer-utils.ts';
import {errorDetail} from './error-utils.ts';
import {
  artifactKindFromFilename,
  evidenceFilenamePassesStorageGate,
  filenameIdentityMatches,
  filenameMatchesKind,
  identityFromFilename
} from './filename-utils.ts';
import {rawPdfHasSignature, requiresDigitalSignature, unsignedEvidenceMessage} from './evidence-signature.ts';

export const evidenceFileLimit = 100 * 1024 * 1024;
const zipEntryLimit = 8,
  zipExpansionRatioLimit = 200;
const textDecoder = new TextDecoder('utf-8', {fatal: true});

export type InspectedEvidence = {kind: 'pdf' | 'zip'; pdfName: string; pdfBytes: Uint8Array; encryptedPdf: boolean};

function hasSequence(bytes: Uint8Array, sequence: Uint8Array, start: number, end: number) {
  for (let offset = start; offset <= end - sequence.length; offset++) {
    let matches = true;
    for (let index = 0; index < sequence.length; index++)
      if (bytes[offset + index] !== sequence[index]) {
        matches = false;
        break;
      }
    if (matches) return true;
  }
  return false;
}

function validatePdf(name: string, bytes: Uint8Array) {
  if (bytes.length < 16 || bytes.length > evidenceFileLimit)
    throw new Error(`${name} is empty or exceeds the 100 MB evidence limit.`);
  const header = new Uint8Array([0x25, 0x50, 0x44, 0x46, 0x2d]),
    eof = new Uint8Array([0x25, 0x25, 0x45, 0x4f, 0x46]);
  if (!hasSequence(bytes, header, 0, Math.min(bytes.length, 1024)))
    throw new Error(`${name} does not contain a valid PDF header.`);
  if (!hasSequence(bytes, eof, Math.max(0, bytes.length - 4096), bytes.length))
    throw new Error(`${name} does not contain a valid PDF end marker.`);
}

function encryptedPdfDictionary(bytes: Uint8Array) {
  const marker = new Uint8Array([0x2f, 0x45, 0x6e, 0x63, 0x72, 0x79, 0x70, 0x74]);
  return hasSequence(bytes, marker, 0, bytes.length);
}

function safeZipPath(name: string) {
  if (!name || name.includes('\0') || name.includes('\\') || name.startsWith('/') || /^[A-Za-z]:/.test(name))
    return false;
  return name.split('/').every(part => part !== '.' && part !== '..');
}

function centralEntries(bytes: Uint8Array) {
  if (bytes.length < 22 || bytes.length > evidenceFileLimit)
    throw new Error('The ZIP is empty or exceeds the 100 MB evidence limit.');
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength),
    minimum = Math.max(0, bytes.length - 65557);
  let end = -1;
  for (let offset = bytes.length - 22; offset >= minimum; offset--)
    if (view.getUint32(offset, true) === 0x06054b50) {
      end = offset;
      break;
    }
  if (end < 0) throw new Error('The ZIP end record is missing.');
  const disk = view.getUint16(end + 4, true),
    centralDisk = view.getUint16(end + 6, true),
    diskEntries = view.getUint16(end + 8, true),
    entryCount = view.getUint16(end + 10, true),
    centralSize = view.getUint32(end + 12, true),
    centralOffset = view.getUint32(end + 16, true);
  if (disk !== 0 || centralDisk !== 0 || diskEntries !== entryCount)
    throw new Error('Multi-volume ZIP files are not accepted.');
  if (entryCount === 0 || entryCount === 0xffff || centralSize === 0xffffffff || centralOffset === 0xffffffff)
    throw new Error('Empty and ZIP64 archives are not accepted.');
  if (entryCount > zipEntryLimit) throw new Error(`ZIP files may contain at most ${zipEntryLimit} entries.`);
  if (centralOffset + centralSize > end || centralOffset < 0) throw new Error('The ZIP directory is invalid.');
  const entries: {name: string; compressed: number; uncompressed: number; directory: boolean}[] = [];
  let offset = centralOffset;
  for (let index = 0; index < entryCount; index++) {
    if (offset + 46 > bytes.length || view.getUint32(offset, true) !== 0x02014b50)
      throw new Error('The ZIP directory is malformed.');
    const flags = view.getUint16(offset + 8, true),
      method = view.getUint16(offset + 10, true),
      compressed = view.getUint32(offset + 20, true),
      uncompressed = view.getUint32(offset + 24, true),
      nameLength = view.getUint16(offset + 28, true),
      extraLength = view.getUint16(offset + 30, true),
      commentLength = view.getUint16(offset + 32, true),
      next = offset + 46 + nameLength + extraLength + commentLength;
    if (next > bytes.length) throw new Error('The ZIP entry metadata is truncated.');
    if ((flags & 1) !== 0) throw new Error('Password-protected or encrypted ZIP files are not accepted.');
    if (method !== 0 && method !== 8) throw new Error('The ZIP uses an unsupported compression method.');
    let name: string;
    try {
      name = textDecoder.decode(bytes.subarray(offset + 46, offset + 46 + nameLength));
    } catch {
      throw new Error('The ZIP contains an invalid entry name.');
    }
    if (!safeZipPath(name)) throw new Error('The ZIP contains an unsafe entry path.');
    if (compressed > evidenceFileLimit || uncompressed > evidenceFileLimit)
      throw new Error('A ZIP entry exceeds the 100 MB evidence limit.');
    if (uncompressed > 1024 * 1024 && uncompressed / Math.max(1, compressed) > zipExpansionRatioLimit)
      throw new Error('The ZIP expansion ratio exceeds the safety limit.');
    entries.push({name, compressed, uncompressed, directory: name.endsWith('/')});
    offset = next;
  }
  if (offset !== centralOffset + centralSize) throw new Error('The ZIP directory length is inconsistent.');
  return entries;
}

export function inspectEvidenceBytes(filename: string, bytes: Uint8Array): InspectedEvidence {
  const lower = filename.toLowerCase();
  if (lower.endsWith('.pdf')) {
    validatePdf(filename, bytes);
    return {kind: 'pdf', pdfName: filename, pdfBytes: bytes, encryptedPdf: encryptedPdfDictionary(bytes)};
  }
  if (!lower.endsWith('.zip'))
    throw new Error(`${filename} is not accepted. Select a PDF or a ZIP containing one PDF.`);
  const entries = centralEntries(bytes),
    files = entries.filter(entry => !entry.directory),
    [entry] = files;
  if (
    files.length !== 1 ||
    entry === undefined ||
    entries.some(entry => !entry.directory && !entry.name.toLowerCase().endsWith('.pdf'))
  )
    throw new Error(`${filename} must contain exactly one PDF and no other files.`);
  const unzipped = unzipSync(bytes),
    pdfBytes = unzipped[entry.name];
  if (!pdfBytes || pdfBytes.length !== entry.uncompressed)
    throw new Error(`${filename} could not be safely extracted.`);
  validatePdf(entry.name, pdfBytes);
  return {kind: 'zip', pdfName: entry.name, pdfBytes, encryptedPdf: encryptedPdfDictionary(pdfBytes)};
}

export function acceptsEvidenceExtension(filename: string) {
  const lower = filename.toLowerCase();
  return lower.endsWith('.pdf') || lower.endsWith('.zip');
}

type ExpectedEvidenceIdentity = {last: string; first: string; organization: string; kind: string};

function encryptedFilenameOverrideAllowed(
  filename: string,
  path: string,
  rootName = '',
  expected?: ExpectedEvidenceIdentity
) {
  const identity = identityFromFilename(filename),
    organization = organizationFromFolderPath(path, rootName, identity);
  return (
    evidenceFilenamePassesStorageGate(filename, organization) &&
    (!expected ||
      (filenameIdentityMatches(filename, expected) &&
        organization.toUpperCase() === expected.organization.toUpperCase() &&
        filenameMatchesKind(filename, expected.kind)))
  );
}

/**
 * True when the PDF carries a completed digital signature, found in its raw bytes (any PDF) or in a signature field (a PDF
 * that opens). `opened` is the document the content check already loaded, so a large PDF is not parsed a second time.
 */
async function pdfDigitallySigned(inspected: InspectedEvidence, opened?: PDFDocument) {
  if (rawPdfHasSignature(inspected.pdfBytes)) return true;
  if (inspected.encryptedPdf) return false;
  try {
    const {pdfHasSignedSignatureField} = await import('./saar-form-utils.ts');
    return pdfHasSignedSignatureField(opened ?? (await (await import('pdf-lib')).PDFDocument.load(inspected.pdfBytes)));
  } catch {
    return false;
  }
}

/** Rejects a User Agreement or 8140 Cert Memo that is not digitally signed. Other kinds pass unchanged. */
export async function assertDigitalSignature(
  inspected: InspectedEvidence,
  filename: string,
  kind: string | undefined,
  opened?: PDFDocument
) {
  if (!requiresDigitalSignature(kind) || (await pdfDigitallySigned(inspected, opened))) return;
  throw new Error(unsignedEvidenceMessage(filename, kind!));
}

/**
 * Full content check of one evidence file; true when it is an encrypted PDF accepted by its filename.
 * With `requireSignature`, a User Agreement or 8140 Cert Memo must also be digitally signed. Its kind is the
 * expected kind of an upload, or the kind its filename shows.
 */
export async function validateReadableOrStrictEncryptedEvidence(
  inspected: InspectedEvidence,
  filename: string,
  path: string,
  rootName = '',
  expected?: ExpectedEvidenceIdentity,
  options: {requireSignature?: boolean} = {}
) {
  let encrypted = false,
    opened: PDFDocument | undefined;
  try {
    const {PDFDocument} = await import('pdf-lib');
    opened = await PDFDocument.load(inspected.pdfBytes);
  } catch (error) {
    if (!inspected.encryptedPdf || !/encrypt/i.test(errorDetail(error, 'PDF validation failed.'))) throw error;
    encrypted = true;
  }
  if (encrypted && !encryptedFilenameOverrideAllowed(filename, path, rootName, expected))
    throw new Error(
      'The encrypted PDF cannot be content-validated and its filename does not pass the complete Last_First_(ORG)_Artifact_DDMMMYYYY gate. Mark it REWORK for correction.'
    );
  if (options.requireSignature)
    await assertDigitalSignature(inspected, filename, expected?.kind ?? artifactKindFromFilename(filename), opened);
  return encrypted;
}
