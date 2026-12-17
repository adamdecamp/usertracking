import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {
  isRecordedEvidence,
  rawPdfHasSignature,
  recordedEvidenceKeys,
  requiresDigitalSignature,
  signatureCheckDue
} from '../app/evidence-signature.ts';
import {
  assertDigitalSignature,
  inspectEvidenceBytes,
  validateReadableOrStrictEncryptedEvidence
} from '../app/evidence-validation.ts';
import {readPageSource} from './page-source.ts';

const agreement = 'Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf',
  memo = 'Shaw_Vivian_(GOV)_8140_Cert_Memo_08JAN2026.pdf',
  cyber = 'Shaw_Vivian_(GOV)_DoD_Cyber_Cert_08JAN2026.pdf';
const pathFor = (filename: string) => `Organizations/GOV/${filename}`;

const placeholderRanges = '1111111111 2222222222 3333333333';

/** Writes the real offsets of the signature's hex /Contents into its /ByteRange, as a signer does. Zero padding keeps every offset in place. */
function frameSignature(bytes: Uint8Array) {
  const text = Buffer.from(bytes).toString('latin1'),
    start = text.indexOf('<00ff>'),
    end = start + '<00ff>'.length,
    pad = (value: number) => String(value).padStart(10, '0');
  const framed = text.replace(placeholderRanges, `${pad(start)} ${pad(end)} ${pad(text.length - end)}`);
  assert.notEqual(framed, text, 'the test PDF shows its signature dictionary');
  return new Uint8Array(Buffer.from(framed, 'latin1'));
}

/** A one-page PDF, optionally with a signature field that is signed or left empty. */
async function makePdf(options: {signature?: 'signed' | 'empty'; objectStreams?: boolean} = {}) {
  const pdf = await PDFDocument.create();
  pdf.addPage();
  if (options.signature) {
    const form = pdf.getForm(),
      field: Record<string, unknown> = {
        FT: 'Sig',
        T: PDFString.of('Signature1'),
        Type: 'Annot',
        Subtype: 'Widget',
        Rect: [0, 0, 0, 0]
      };
    if (options.signature === 'signed')
      field.V = pdf.context.register(
        pdf.context.obj({
          Type: 'Sig',
          Filter: 'Adobe.PPKLite',
          ByteRange: [0, 1111111111, 2222222222, 3333333333],
          Contents: PDFHexString.of('00ff')
        })
      );
    form.acroForm.addField(pdf.context.register(pdf.context.obj(field as never)));
  }
  const saved = await pdf.save({useObjectStreams: options.objectStreams ?? false});
  return options.signature === 'signed' && !options.objectStreams ? frameSignature(saved) : saved;
}

/** Marks a saved PDF as encrypted, as an owner-password PDF is; pdf-lib then refuses to open it. */
function encrypt(bytes: Uint8Array) {
  const text = Buffer.from(bytes).toString('latin1'),
    marked = text
      .replace(/\nxref\b/, '\n99 0 obj\n<< /Filter /Standard /V 1 /R 2 >>\nendobj\nxref')
      .replace(/trailer\s*<</, (match: string) => `${match}\n/Encrypt 99 0 R`);
  assert.notEqual(marked, text, 'the test PDF has a classic trailer to mark');
  return new Uint8Array(Buffer.from(marked, 'latin1'));
}

const validate = (bytes: Uint8Array, filename: string, requireSignature = true) =>
  validateReadableOrStrictEncryptedEvidence(
    inspectEvidenceBytes(filename, bytes),
    filename,
    pathFor(filename),
    '',
    undefined,
    {requireSignature}
  );

test('only User Agreements and 8140 Cert Memos need a digital signature', () => {
  assert.equal(requiresDigitalSignature('User Agreement'), true);
  assert.equal(requiresDigitalSignature('8140 Cert Memo'), true);
  for (const kind of ['SAAR', 'DoD Cyber Cert', 'Privileged User Training Cert', 'DTA Training', undefined])
    assert.equal(requiresDigitalSignature(kind), false);
});

test('a completed signature is found in the raw PDF; an empty field or a placeholder is not', async () => {
  assert.equal(rawPdfHasSignature(await makePdf({signature: 'signed'})), true);
  assert.equal(rawPdfHasSignature(await makePdf({signature: 'empty'})), false);
  assert.equal(rawPdfHasSignature(await makePdf()), false);
  assert.equal(
    rawPdfHasSignature(
      new TextEncoder().encode('%PDF-1.7 /ByteRange [0 /********** /********** /**********] /Contents <0000> %%EOF')
    ),
    false,
    'a signature still being prepared has no numeric ranges'
  );
  assert.equal(
    rawPdfHasSignature(new TextEncoder().encode('%PDF-1.7 /ByteRange [0 0 0 0] /Contents <00> %%EOF')),
    false
  );
});

test('a signature counts only when its ranges frame the hex /Contents string in this file', async () => {
  const signed = await makePdf({signature: 'signed'}),
    text = Buffer.from(signed).toString('latin1'),
    pad = (value: number) => String(value).padStart(10, '0');
  const ranges = /\/ByteRange\s*\[\s*0\s+(\d{10})\s+(\d{10})\s+(\d{10})\s*\]/.exec(text);
  assert.ok(ranges, 'the signed test PDF shows its ranges');
  const firstLength = Number(ranges[1]),
    second = Number(ranges[2]),
    secondLength = Number(ranges[3]),
    framed = `${ranges[1]} ${ranges[2]} ${ranges[3]}`;
  // Each change keeps the file's length, so every other offset stays where it was.
  const change = (from: string, to: string) => {
    assert.equal(to.length, from.length);
    const changed = text.replace(from, to);
    assert.notEqual(changed, text);
    return new Uint8Array(Buffer.from(changed, 'latin1'));
  };
  assert.equal(rawPdfHasSignature(signed), true);
  const appended = new Uint8Array(signed.length + 40);
  appended.set(signed);
  appended.set(new TextEncoder().encode('\n% a later incremental update\n%%EOF\n'), signed.length);
  assert.equal(rawPdfHasSignature(appended), true, 'an incremental update after signing keeps the signature');
  assert.equal(
    rawPdfHasSignature(change(framed, `${pad(100)} ${pad(300)} ${pad(50)}`)),
    false,
    'ranges copied from another file do not frame /Contents here'
  );
  assert.equal(
    rawPdfHasSignature(change(framed, `${pad(firstLength)} ${pad(second)} ${pad(secondLength + 1)}`)),
    false,
    'the second range ends inside the file'
  );
  assert.equal(
    rawPdfHasSignature(change(framed, `${pad(firstLength + 1)} ${pad(second)} ${pad(secondLength)}`)),
    false,
    'the gap is exactly the hex string'
  );
  assert.equal(
    rawPdfHasSignature(change(ranges[0], ranges[0].replace(/\[(\s*)0/, '[$11'))),
    false,
    'the first range starts at the beginning of the file'
  );
  assert.equal(
    rawPdfHasSignature(new TextEncoder().encode('%PDF-1.7 /ByteRange [0 10 300 50] /Contents <00ff> %%EOF')),
    false,
    'a pasted signature dictionary is not a signature'
  );
});

test('Sync and uploads reject an unsigned User Agreement or 8140 Cert Memo', async () => {
  const unsigned = await makePdf();
  await assert.rejects(
    validate(unsigned, agreement),
    /is not digitally signed\. A User Agreement must carry a digital signature/
  );
  await assert.rejects(validate(unsigned, memo), /A 8140 Cert Memo must carry a digital signature/);
  await assert.rejects(
    validate(await makePdf({signature: 'empty'}), agreement),
    /is not digitally signed/,
    'an unsigned signature field does not count'
  );
  assert.equal(await validate(unsigned, cyber), false, 'other evidence types need no signature');
  assert.equal(await validate(unsigned, agreement, false), false, 'evidence already recorded is not held to the rule');
});

test('a signed agreement is accepted whether its signature is in the raw file or inside an object stream', async () => {
  assert.equal(await validate(await makePdf({signature: 'signed'}), agreement), false);
  const compressed = await makePdf({signature: 'signed', objectStreams: true});
  assert.equal(
    rawPdfHasSignature(compressed),
    false,
    'the signature dictionary is compressed, so only the signature field shows it'
  );
  assert.equal(await validate(compressed, memo), false);
});

test('an encrypted agreement is accepted only when its raw bytes show a completed signature', async () => {
  assert.equal(await validate(encrypt(await makePdf({signature: 'signed'})), agreement), true);
  await assert.rejects(validate(encrypt(await makePdf()), agreement), /is not digitally signed/);
});

test('an unsigned upload is refused as soon as it is chosen', async () => {
  const storage = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8'),
    selection = storage.slice(
      storage.indexOf('export async function validateManualEvidenceSelection('),
      storage.indexOf('export async function storeEvidence(')
    );
  assert.match(
    selection,
    /try\{await assertDigitalSignature\(inspected,source\.name,kind\)\}catch\(error\)\{throw new InputError\(error instanceof Error\?error\.message:String\(error\)\)\}/,
    'the operator sees the reason as an input problem'
  );
  await assert.rejects(
    assertDigitalSignature(inspectEvidenceBytes(agreement, await makePdf()), agreement, 'User Agreement'),
    /is not digitally signed/
  );
  await assertDigitalSignature(
    inspectEvidenceBytes(agreement, await makePdf({signature: 'signed'})),
    agreement,
    'User Agreement'
  );
  await assertDigitalSignature(inspectEvidenceBytes(cyber, await makePdf()), cyber, 'DoD Cyber Cert');
});

test('evidence already recorded for a user is recognized by filename or path', () => {
  const keys = recordedEvidenceKeys([
    {
      systemId: 'system-a',
      artifacts: [
        {
          filename: 'Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf.zip',
          path: 'Organizations/GOV/GOV User Agreement/Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf.zip'
        }
      ]
    }
  ]);
  assert.equal(
    isRecordedEvidence(
      keys,
      'system-a',
      'shaw_vivian_(gov)_user_agreement_08jan2026.pdf.zip',
      'Organizations/GOV/Moved/x.pdf.zip'
    ),
    true
  );
  assert.equal(
    isRecordedEvidence(keys, 'system-a', 'REWORK_Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf.zip', ''),
    true
  );
  for (const marked of [
    'REWORK-Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf.zip',
    'rework Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf.zip',
    'REWORK_REWORK_Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf.zip'
  ])
    assert.equal(
      isRecordedEvidence(keys, 'system-a', marked, ''),
      true,
      `${marked} is recorded evidence under any REWORK marker Sync drops`
    );
  assert.equal(
    isRecordedEvidence(
      keys,
      'system-a',
      'other.pdf.zip',
      'Organizations\\GOV\\GOV User Agreement\\Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf.zip'
    ),
    true
  );
  assert.equal(
    isRecordedEvidence(
      keys,
      'system-a',
      'Shaw_Vivian_(GOV)_User_Agreement_09FEB2026.pdf',
      'Organizations/GOV/Shaw_Vivian_(GOV)_User_Agreement_09FEB2026.pdf'
    ),
    false
  );
});

test('evidence recorded in one system does not excuse a file of the same name in another', () => {
  const filename = 'Shaw_Vivian_(GOV)_User_Agreement_08JAN2026.pdf.zip',
    path = `Organizations/GOV/GOV User Agreement/${filename}`,
    keys = recordedEvidenceKeys([{systemId: 'system-a', artifacts: [{filename, path}]}]);
  assert.equal(isRecordedEvidence(keys, 'system-a', filename, path), true);
  assert.equal(
    isRecordedEvidence(keys, 'system-b', filename, path),
    false,
    'the same path in another system is new evidence there'
  );
  assert.equal(
    isRecordedEvidence(keys, 'system-b', filename, ''),
    false,
    'the same filename in another system is new evidence there'
  );
});

test('an unrecorded agreement or memo is checked again even when the launcher reports it unchanged', () => {
  const keys = recordedEvidenceKeys([
      {systemId: 'system-a', artifacts: [{filename: agreement, path: pathFor(agreement)}]}
    ]),
    newAgreement = 'Shaw_Vivian_(GOV)_User_Agreement_09FEB2026.pdf';
  assert.equal(
    signatureCheckDue(keys, 'system-a', newAgreement, pathFor(newAgreement)),
    true,
    'a refused unsigned agreement stays refused on the next Sync'
  );
  assert.equal(signatureCheckDue(keys, 'system-a', `REWORK_${newAgreement}`, pathFor(`REWORK_${newAgreement}`)), true);
  assert.equal(signatureCheckDue(keys, 'system-a', memo, pathFor(memo)), true);
  assert.equal(
    signatureCheckDue(keys, 'system-a', agreement, pathFor(agreement)),
    false,
    'recorded evidence is skipped as before'
  );
  assert.equal(
    signatureCheckDue(keys, 'system-a', cyber, pathFor(cyber)),
    false,
    'types without the rule are skipped as before'
  );
  const page = readPageSource();
  assert.match(
    page,
    /skip=!!item\.unchanged&&!item\.encryptedPdf&&!signatureCheckDue\(recordedEvidence,dir\.systemId,cleanName,cleanPath\)/
  );
  assert.match(page, /item\.accepted!==false&&!skip\?recheck\(/, 'a file due a signature check is read again');
  assert.match(page, /if\(skip\)unchanged\+\+;else validated\+\+;/);
  assert.match(
    page,
    /if\(skip\|\|historicalSaar\)\{found\.push\(cleanName\);/,
    'only a skipped file is passed through unchecked'
  );
  assert.doesNotMatch(page, /item\.unchanged&&!item\.encryptedPdf\)\|\|historicalSaar/);
});

test('Sync applies the rule to every file it checks except evidence already recorded', () => {
  const page = readPageSource(),
    recheck = readSource(new URL('../app/application/evidence-recheck.ts', import.meta.url), 'utf8'),
    storage = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8');
  assert.match(page, /const recordedEvidence=useMemo\(\(\)=>recordedEvidenceKeys\(users\),\[users\]\);/);
  assert.match(
    page,
    /recheck\(operationSignal=>portableFile\(ref,operationSignal\),cleanName,cleanPath,!isRecordedEvidence\(recordedEvidence,dir\.systemId,cleanName,cleanPath\),filenameMatchesKind\(withoutReworkMarker\(cleanName\),'SAAR'\)\|\|isHeldSaarTemplateName\(dir\.systemId,cleanName\)\)/
  );
  assert.match(
    page,
    /validateReadableOrStrictEncryptedEvidence\(inspected,withoutReworkMarker\(cleanName\),path,'',undefined,\{requireSignature:!isRecordedEvidence\(recordedEvidence,effectiveSelected,cleanName,path\)\}\)/
  );
  assert.match(
    recheck,
    /checkEvidenceOffThread\(loaded\.bytes,filename,withoutReworkMarker\(filename\),path,rootName,operationSignal,\{requireSignature,readSaarFields\}\)/
  );
  assert.match(
    storage,
    /organization:user\.organization,kind\},\{requireSignature:true\}\)/,
    'a stored upload must be signed'
  );
});

test('the signature check reuses the PDF the content check already opened', () => {
  const validation = readSource(new URL('../app/evidence-validation.ts', import.meta.url), 'utf8');
  assert.match(validation, /opened=await PDFDocument\.load\(inspected\.pdfBytes\)/);
  assert.match(
    validation,
    /await assertDigitalSignature\(inspected,filename,expected\?\.kind\?\?artifactKindFromFilename\(filename\),opened\);/
  );
  assert.match(
    validation,
    /pdfHasSignedSignatureField\(opened\?\?\(?await/,
    'a PDF is opened again only when the caller has none'
  );
});
