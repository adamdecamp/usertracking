import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {sha256Bytes} from '../app/backup-utils.ts';
import {
  analyzeSaarForm,
  chosenSaarFieldMap,
  readSaarFormStatus,
  saveSaarForm
} from '../app/application/saar-form-setup.ts';
import {decodeSaarFormStatus} from '../app/infrastructure/saar-form-contract.ts';
import {readSaarSignatureFields} from '../app/saar-form-utils.ts';
import {elementAt} from './support/defined.ts';

/** A two-page blank form with signature widgets on the pages named, optionally with some already signed. */
async function makeForm(fields: {name: string; page: number; signed?: boolean}[]) {
  const pdf = await PDFDocument.create(),
    pages = [pdf.addPage(), pdf.addPage()],
    form = pdf.getForm();
  for (const field of fields) {
    const page = elementAt(pages, field.page - 1),
      entry: Record<string, unknown> = {
        FT: 'Sig',
        T: PDFString.of(field.name),
        Type: 'Annot',
        Subtype: 'Widget',
        Rect: [0, 0, 100, 20],
        P: page.ref
      };
    if (field.signed)
      entry.V = pdf.context.register(
        pdf.context.obj({
          Type: 'Sig',
          Filter: 'Adobe.PPKLite',
          ByteRange: [0, 100, 300, 50],
          Contents: PDFHexString.of('00ff')
        })
      );
    const ref = pdf.context.register(pdf.context.obj(entry as never));
    form.acroForm.addField(ref);
    page.node.addAnnot(ref);
  }
  return pdf.save({useObjectStreams: false});
}

const blank = [
  {name: '11 USER SIGNATURE', page: 1},
  {name: '18 SUPERVISOR SIGNATURE', page: 1},
  {name: '21 SIGNATURE OF IAO OR APPOINTEE', page: 2},
  {name: '32 SECURITY MANAGER SIGNATURE', page: 2},
  {name: 'CREATED BY SIGNATURE', page: 2}
];

test('lists each signature field with its page and whether it is signed', async () => {
  const fields = await readSaarSignatureFields(
    await makeForm([...blank.slice(0, 2), {name: 'Signature3', page: 2, signed: true}])
  );
  assert.deepEqual(fields, [
    {name: '11 USER SIGNATURE', page: 1, signed: false},
    {name: '18 SUPERVISOR SIGNATURE', page: 1, signed: false},
    {name: 'Signature3', page: 2, signed: true}
  ]);
  await assert.rejects(readSaarSignatureFields(new TextEncoder().encode('not a pdf')), /could not be opened as a form/);
});

test('a blank DD 2875 is analyzed into its fields and suggested stages; a signed or field-less PDF is refused', async () => {
  const analysis = await analyzeSaarForm(await makeForm(blank));
  assert.equal(analysis.fields.length, 5);
  assert.deepEqual(analysis.suggested, {
    requester: '11 USER SIGNATURE',
    supervisor: '18 SUPERVISOR SIGNATURE',
    isso: '21 SIGNATURE OF IAO OR APPOINTEE',
    securityManager: '32 SECURITY MANAGER SIGNATURE',
    accountCreated: 'CREATED BY SIGNATURE'
  });
  await assert.rejects(
    analyzeSaarForm(await makeForm([{...elementAt(blank, 0), signed: true}, ...blank.slice(1)])),
    /already signed \(11 USER SIGNATURE\)\. Choose the blank DD 2875/
  );
  await assert.rejects(analyzeSaarForm(await makeForm([])), /no signature fields, so it is not a fillable DD 2875/);
  await assert.rejects(analyzeSaarForm(new Uint8Array()), /up to 25 MB/);
});

test('saving sends the form, its SHA-256 and only the chosen stages, after checking the map again', async () => {
  const bytes = await makeForm(blank),
    analysis = await analyzeSaarForm(bytes),
    sent: {action: string; init?: RequestInit | undefined}[] = [];
  const status = {
    configured: true,
    filename: 'DD2875_Blank.pdf',
    sha256: await sha256Bytes(bytes),
    size: bytes.length,
    saved: '2026-12-02T00:00:00.000Z',
    map: analysis.suggested
  };
  // Before saving, the stored templates are listed (none yet) so a duplicate form can be refused.
  const request = async (action: string, init?: RequestInit) => {
    sent.push({action, init});
    return new Response(JSON.stringify(init?.method === 'POST' ? status : {configured: false}), {
      headers: {'Content-Type': 'application/json'}
    });
  };
  assert.deepEqual(await saveSaarForm(request, bytes, {...analysis.suggested, informationOwner: undefined}), {
    form: status,
    defaultId: 'blank',
    templates: [{id: 'blank', label: '', ...status}],
    problems: []
  });
  assert.deepEqual(
    sent.map(item => [item.action, item.init?.method]),
    [
      ['saar-form', undefined],
      ['saar-form', 'POST']
    ]
  );
  const body = JSON.parse(String(elementAt(sent, 1).init?.body));
  assert.equal(body.sha256, await sha256Bytes(bytes));
  assert.deepEqual(new Uint8Array(Buffer.from(body.pdf, 'base64')), bytes);
  assert.deepEqual(body.map, analysis.suggested, 'an optional stage left blank is not sent');
  assert.deepEqual(Object.keys(body).sort(), ['map', 'pdf', 'sha256'], 'no label, id or default unless chosen');
  await assert.rejects(
    saveSaarForm(request, bytes, {...analysis.suggested, securityManager: undefined}),
    /Choose the signature field for Security Manager/
  );
  assert.equal(sent.length, 2, 'an incomplete map is never sent');
  assert.deepEqual(chosenSaarFieldMap({requester: 'A', informationOwner: ''}), {requester: 'A'});
});

test('the launcher status is decoded strictly', async () => {
  assert.deepEqual(decodeSaarFormStatus({configured: false}), {configured: false});
  assert.deepEqual(decodeSaarFormStatus({configured: false, problem: 'Set up the form again.'}), {
    configured: false,
    problem: 'Set up the form again.'
  });
  assert.throws(
    () =>
      decodeSaarFormStatus({
        configured: true,
        filename: 'DD2875_Blank.pdf',
        sha256: 'xyz',
        size: 10,
        saved: '',
        map: {}
      }),
    /SHA-256/
  );
  assert.throws(
    () =>
      decodeSaarFormStatus({
        configured: true,
        filename: 'DD2875_Blank.pdf',
        sha256: 'a'.repeat(64),
        size: 10,
        saved: '',
        map: {approver: 'X'}
      }),
    /known signature stage/
  );
  const read = await readSaarFormStatus(async action => {
    assert.equal(action, 'saar-form');
    return new Response(JSON.stringify({configured: false}), {headers: {'Content-Type': 'application/json'}});
  });
  assert.deepEqual(read, {configured: false});
});

test('System Tools opens the DD 2875 Form screen; it shows status to Read-Only Access and changes only with Full Access', () => {
  const header = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8'),
    setup = readSource(new URL('../app/components/SaarFormSetup.tsx', import.meta.url), 'utf8');
  assert.match(
    header,
    /\{props\.portableHost&&<button disabled=\{!mapped\} onClick=\{\(\)=>runMenuAction\(props\.onSaarForm\)\}>DD 2875 Form<\/button>\}/
  );
  assert.match(setup, /\{canWrite&&request&&<>/, 'only Full Access sees the controls that replace the form');
  const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
  assert.match(
    policy,
    /\|\| String\.Equals\(action, "saar-form", StringComparison\.Ordinal\)/,
    'Read-Only Access may read the form status'
  );
  assert.match(policy, /if \(action == "saar-form"\) return 40L \* MiB;/);
});
