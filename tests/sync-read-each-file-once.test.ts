import assert from 'node:assert/strict';
import test from 'node:test';
import {PDFDocument} from 'pdf-lib';
import {saarReadFromFields} from '../app/application/saar-read-result.ts';
import {createSyncDigests} from '../app/application/sync-file-digests.ts';
import {sha256Bytes} from '../app/backup-utils.ts';
import {runPdfCheck, type EvidenceCheck} from '../app/pdf-check-handler.ts';
import type {SaarFormFields} from '../app/saar-form-utils.ts';
import {readPageSource} from './page-source.ts';

const saar = 'Doe_Jane_(GOV)_GEN_SAAR_01JAN2026.pdf';
const digest = {containerSha256: 'a'.repeat(64), pdfSha256: 'b'.repeat(64), encryptedPdf: false, pdfName: saar};

test('a digest is found only for the same path, size and time it was recorded with', () => {
  const digests = createSyncDigests();
  digests.record('Organizations/GOV/Doe.pdf', {...digest, size: 100, lastModifiedUnixMs: 5});
  assert.ok(
    digests.find({path: 'organizations\\gov\\DOE.pdf', size: 100, lastModifiedUnixMs: 5}),
    'paths match ignoring case and slash direction'
  );
  assert.ok(digests.find({path: 'Organizations/GOV/Doe.pdf'}), 'a file known only by path matches by path');
  assert.equal(digests.find({path: 'Organizations/GOV/Doe.pdf', size: 101}), undefined, 'a changed size is read again');
  assert.equal(
    digests.find({path: 'Organizations/GOV/Doe.pdf', lastModifiedUnixMs: 6}),
    undefined,
    'a changed time is read again'
  );
  digests.forget('Organizations/GOV/Doe.pdf');
  assert.equal(digests.find({path: 'Organizations/GOV/Doe.pdf'}), undefined, 'a renamed file is forgotten');
  digests.record('a.pdf', digest);
  digests.clear();
  assert.equal(digests.size, 0, 'each Sync starts empty');
});

test('a SAAR read from known fields is the same result reading the file gives', () => {
  const fields: SaarFormFields = {
    fillable: true,
    format: 'AcroForm',
    identity: {last: 'Doe', first: 'Jane'},
    organization: 'GOV',
    email: ' jane.doe@example.test ',
    designation: 'CIV',
    createdBySigned: true,
    disabledBySigned: false,
    signedFieldNames: ['Created By'],
    createdDate: '2026-01-01'
  };
  const read = saarReadFromFields(fields, saar, false);
  assert.deepEqual(read, {
    email: 'jane.doe@example.test',
    emailSource: 'SAAR AcroForm',
    identity: {last: 'Doe', first: 'Jane'},
    organization: 'GOV',
    designation: 'CIV',
    requestDate: undefined,
    createdDate: '2026-01-01',
    disabledDate: undefined,
    createdBySigned: true,
    disabledBySigned: false,
    signedFieldNames: ['Created By'],
    format: 'AcroForm',
    pdfName: saar,
    emailRecoveryAttempted: true
  });
  assert.equal(saarReadFromFields({...fields, format: 'XFA'}, saar, true)?.emailSource, 'DD2875 XFA');
  const noEmail = {...fields, email: 'not an email'};
  assert.equal(
    saarReadFromFields(noEmail, saar, false)?.emailRecoveryAttempted,
    false,
    'without text recovery, a blank email is returned as read'
  );
  assert.equal(
    saarReadFromFields(noEmail, saar, true),
    undefined,
    'recovering the email from the PDF text needs the file, so it is read again'
  );
  assert.deepEqual(saarReadFromFields({fillable: false}, saar, false), {
    email: '',
    error: 'The SAAR is not a supported fillable AcroForm or DD2875 XFA PDF.',
    emailRecoveryAttempted: false
  });
});

test('the content check returns the hashes Sync would compute and a SAAR form when asked', async () => {
  const pdf = await PDFDocument.create();
  pdf.addPage();
  const bytes = await pdf.save();
  const request = {bytes, filename: saar, gateFilename: saar, path: `Organizations/GOV/${saar}`, rootName: 'Synthetic'};
  const plain = (await runPdfCheck({op: 'check-evidence', ...request})) as EvidenceCheck;
  assert.equal(plain.containerSha256, await sha256Bytes(bytes));
  assert.equal(plain.pdfSha256, plain.containerSha256);
  assert.equal(plain.saarFields, undefined, 'form fields are read only when asked');
  const withFields = (await runPdfCheck({op: 'check-evidence', ...request, readSaarFields: true})) as EvidenceCheck;
  assert.equal(withFields.saarFields?.fillable, false, 'the form is read while the bytes are in hand');
});

test('Sync uses what the content check learned instead of reading files again, except when applying a review', () => {
  const page = readPageSource();
  assert.match(page, /if\(depth===0\)syncDigests\.current\.clear\(\);/, 'each Sync starts with no digests');
  assert.match(
    page,
    /const result=await check;throwIfSyncCancelled\(signal\);syncDigests\.current\.record\(cleanPath,\{size:item\.size\?\?result\.file\.size,lastModifiedUnixMs:item\.lastModifiedUnixMs\?\?result\.file\.lastModified,containerSha256:result\.containerSha256,pdfSha256:result\.pdfSha256,encryptedPdf:result\.encryptedPdf,pdfName:result\.pdfName,saarFields:result\.saarFields\}\);/
  );
  assert.match(
    page,
    /const result=outcome\.value;if\(result\.collisionPath\)\{syncDigests\.current\.forget\(previousPath\);syncDigests\.current\.forget\(result\.path\);/,
    'a Document Renamer collision leaves neither path trusted, so both files are read again'
  );
  assert.match(
    page,
    /\}else\{(?:\/\/[^\n]*\n)?syncDigests\.current\.move\(previousPath,result\.path\);normalizedSourcePaths\.add\(scanPathKey\(previousPath\)\);/,
    'a SHA-256-verified Document Renamer rename carries the digest to the new name'
  );
  for (const call of [
    'readSaarOnce(entry.item,controller.signal,false)',
    'readSaarOnce(evidence,controller.signal,false)',
    'readSaarOnce(evidence,controller.signal,!existing.email.trim())',
    'readSaarOnce(selected.evidence,controller.signal,true)'
  ])
    assert.ok(page.includes(call), `${call} reuses the content check`);
  assert.doesNotMatch(
    page,
    /readSaar\((?:entry\.item|evidence|selected\.evidence)\.ref,controller\.signal/,
    'no Sync analysis step reads a SAAR directly'
  );
  assert.equal(
    page.split('hashPdfOnce(item,controller.signal)').length - 1,
    2,
    'collision and duplicate hashing reuse the content check'
  );
  assert.match(
    page,
    /known=digest\?\.saarFields&&!digest\.encryptedPdf\?saarReadFromFields\(digest\.saarFields,digest\.pdfName,recover\):undefined;return known\?\?readSaar\(evidence\.ref,signal,recover\)/
  );
  assert.match(
    page,
    /verifySyncProvenance\(targets,currentEvidence,match=>hashEvidenceContainer\(match\.ref,match\.filename\)/,
    'applying a review still reads each file for provenance'
  );
});
