import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {sha256Bytes} from '../app/backup-utils.ts';
import {
  openSaarDraft,
  readReturnedSaarCopy,
  readSaarCopy,
  saarCopyAttachmentName,
  saarDraftMessage,
  storeSaarCopy,
  suggestedSaarRecipient,
  withReturnedSaarCopy,
  withSaarDraft
} from '../app/application/saar-routing.ts';
import {createSaarRequest, type SaarRequest} from '../app/domain/saar-requests.ts';
import type {SaarFieldMap} from '../app/domain/saar-stages.ts';
import {elementAt} from './support/defined.ts';
import {oneSaarTemplate} from './support/saar-templates.ts';

const context = {id: 'req-1', now: '2026-12-01T15:00:00.000Z', actor: 'Synthetic Operator'};
const request = createSaarRequest(
  {
    person: {
      last: 'Rivera',
      first: 'Ana',
      middle: 'M',
      organization: 'Example Org',
      email: 'ana.rivera@example.test',
      designation: 'CIV'
    },
    accountType: 'Privileged',
    privilegedTypes: ['Admin'],
    justification: 'Lab administration.'
  },
  context
);
const delegated = createSaarRequest(
  {
    person: request.person,
    accountType: 'General',
    privilegedTypes: [],
    justification: 'Lab access.',
    delegatedTo: {organization: 'Partner Org', email: 'accounts@partner.example.test'}
  },
  {...context, id: 'req-2'}
);
const email = (value: string) => [{type: 'Email' as const, value}];
const contacts = [
  {id: '1', organization: 'Example Org', position: 'Program Manager', name: 'P', methods: email('pm@example.test')},
  {id: '2', organization: 'Example Org', position: 'ISSO', name: 'I', methods: email('isso@example.test')},
  {id: '3', organization: 'Example Org', position: 'CPSO/FSO/GSSO', name: 'S', methods: email('fso@example.test')},
  {
    id: '4',
    organization: 'Owner Org',
    position: 'System Administrator',
    name: 'A',
    methods: email('sa@owner.example.test')
  }
];

/** The customized SAAR's signature fields, in form order, plus the requester's email text field. */
const signatureNames = [
  '12 User Signature',
  '14a Security Manager Digital Signature',
  '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
  '22 SIL ISSM/O DIGITAL SIGNATURE',
  'Part IV Row 1 Created By Digital Signature'
];
const map: SaarFieldMap = {
  requester: signatureNames[0],
  securityManager: signatureNames[1],
  supervisor: signatureNames[2],
  isso: signatureNames[3],
  accountCreated: signatureNames[4]
};
const templates = oneSaarTemplate(map);
async function makeCopy(signed: readonly string[], options: {email?: string; names?: readonly string[]} = {}) {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage(),
    form = pdf.getForm();
  if (options.email !== undefined) form.createTextField('4 OFFICIAL EMAIL ADDRESS').setText(options.email);
  for (const name of options.names ?? signatureNames) {
    const entry: Record<string, unknown> = {
      FT: 'Sig',
      T: PDFString.of(name),
      Type: 'Annot',
      Subtype: 'Widget',
      Rect: [0, 0, 100, 20],
      P: page.ref
    };
    if (signed.includes(name))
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

test('the suggested signer follows the stage: requester, organization contacts, then whoever creates the account', () => {
  assert.equal(suggestedSaarRecipient(request, 'requester', contacts, 'Owner Org'), 'ana.rivera@example.test');
  assert.equal(suggestedSaarRecipient(request, 'supervisor', contacts, 'Owner Org'), 'pm@example.test');
  assert.equal(suggestedSaarRecipient(request, 'isso', contacts, 'Owner Org'), 'isso@example.test');
  assert.equal(suggestedSaarRecipient(request, 'securityManager', contacts, 'Owner Org'), 'fso@example.test');
  assert.equal(
    suggestedSaarRecipient(request, 'accountCreated', contacts, 'Owner Org'),
    'sa@owner.example.test',
    "the system owner's System Administrator creates the account"
  );
  assert.equal(
    suggestedSaarRecipient(delegated, 'accountCreated', contacts, 'Owner Org'),
    'accounts@partner.example.test',
    'a delegated organization signs Part IV at its return address'
  );
  assert.equal(
    suggestedSaarRecipient(request, 'informationOwner', [], 'Owner Org'),
    '',
    'no contact leaves the address for the operator'
  );
});

test('drafts attach the blank form first and the latest copy after, and never send', async () => {
  const sent: {action: string; body: Record<string, unknown>}[] = [],
    send = async (action: string, init?: RequestInit) => {
      sent.push({action, body: JSON.parse(String(init?.body))});
      return new Response(JSON.stringify({operationId: 'op-1'}), {headers: {'Content-Type': 'application/json'}});
    };
  assert.deepEqual(
    await openSaarDraft(send, request, 'requester', ' Ana.Rivera@example.test ', 'Lab System', map.requester),
    {operationId: 'op-1'}
  );
  assert.equal(elementAt(sent, 0).action, 'outlook-draft');
  assert.deepEqual(elementAt(sent, 0).body.templateTypes, ['saar-form']);
  assert.equal(elementAt(sent, 0).body.to, 'Ana.Rivera@example.test');
  assert.equal('saarRequest' in elementAt(sent, 0).body, false);
  assert.match(
    String(elementAt(sent, 0).body.body),
    /sign it digitally with your CAC in the "12 User Signature" field/
  );
  const withCopy: SaarRequest = {
    ...request,
    copies: [
      {
        filename: '01.pdf',
        sha256: 'a'.repeat(64),
        received: context.now,
        receivedBy: context.actor,
        signedStages: ['requester']
      }
    ]
  };
  await openSaarDraft(send, withCopy, 'securityManager', 'fso@example.test', 'Lab System');
  assert.deepEqual(
    {
      saarRequest: elementAt(sent, 1).body.saarRequest,
      saarFile: elementAt(sent, 1).body.saarFile,
      saarAttachmentName: elementAt(sent, 1).body.saarAttachmentName,
      templateTypes: elementAt(sent, 1).body.templateTypes
    },
    {
      saarRequest: 'req-1',
      saarFile: '01.pdf',
      saarAttachmentName: 'Rivera_Ana_(Example_Org)_SAAR_copy_01.pdf',
      templateTypes: undefined
    }
  );
  await assert.rejects(openSaarDraft(send, request, 'supervisor', 'nobody', 'Lab System'), /Enter the email address/);
  assert.equal(sent.length, 2);
  assert.deepEqual(withSaarDraft(request, 'supervisor', 'PM@Example.test', context.now, context.actor).drafts, [
    {stage: 'supervisor', to: 'pm@example.test', at: context.now, by: context.actor}
  ]);
});

test('the draft message names the stage, and a delegated Part IV asks for the completed SAAR back', () => {
  assert.equal(
    saarDraftMessage(request, 'isso', 'Lab System').subject,
    'SAAR for Rivera, Ana M (Example Org): ISSO / ISSM / IAO signature needed'
  );
  assert.match(
    saarDraftMessage(delegated, 'accountCreated', 'Lab System').body,
    /create the account, sign Part IV "Created By"[\s\S]*reply with the completed SAAR attached/
  );
  assert.match(
    saarCopyAttachmentName(
      {...request, person: {...request.person, last: "O'Neil/..", organization: 'A&B Org'}},
      {filename: '03.pdf', sha256: '', received: '', receivedBy: '', signedStages: []}
    ),
    /^[A-Za-z0-9_()-]+_SAAR_copy_03\.pdf$/,
    'only filename-safe characters reach the launcher'
  );
});

test('a returned copy is read against the form map and moves the request to the first unsigned stage in form order', async () => {
  const read = await readReturnedSaarCopy(
    await makeCopy([elementAt(signatureNames, 0), elementAt(signatureNames, 2)], {email: 'ana.rivera@example.test'}),
    templates,
    request
  );
  assert.deepEqual(read.signedFieldNames, [signatureNames[0], signatureNames[2]]);
  const next = withReturnedSaarCopy(
    request,
    {filename: '01.pdf', sha256: 'b'.repeat(64)},
    read,
    '2026-12-03T00:00:00.000Z',
    context.actor
  );
  assert.deepEqual(next.copies.at(-1)?.signedStages, ['requester', 'supervisor']);
  assert.equal(
    next.stage,
    'securityManager',
    'the Security Manager signs on page 1 before the sponsor, so a sponsor signature does not skip it'
  );
  assert.equal(next.stageSince, '2026-12-03T00:00:00.000Z');
  const same = withReturnedSaarCopy(
    next,
    {filename: '02.pdf', sha256: 'c'.repeat(64)},
    read,
    '2026-12-04T00:00:00.000Z',
    context.actor
  );
  assert.equal(same.stageSince, '2026-12-03T00:00:00.000Z', 'a copy that changes nothing keeps the days at the stage');
  const complete = withReturnedSaarCopy(
    next,
    {filename: '02.pdf', sha256: 'c'.repeat(64)},
    await readReturnedSaarCopy(await makeCopy(signatureNames), templates, request),
    '2026-12-05T00:00:00.000Z',
    context.actor
  );
  assert.equal(complete.stage, 'complete');
  assert.throws(
    () =>
      withReturnedSaarCopy(
        {...next, status: 'cancelled', ended: context.now, endedBy: context.actor},
        {filename: '02.pdf', sha256: 'c'.repeat(64)},
        read,
        context.now,
        context.actor
      ),
    /Only an open SAAR request/
  );
});

test('a returned copy of another form or another person is refused', async () => {
  await assert.rejects(
    readReturnedSaarCopy(await makeCopy([], {names: ['Signature1', 'Signature2']}), templates, request),
    /does not match any of this system's DD 2875 templates \(DD 2875 \(first template\): missing "12 User Signature", "20 ORGANIZATION PM\/GOV SPONSOR DIGITAL SIGNATURE"[^)]*\)\. Add its blank form in System Tools > DD 2875 Form\.$/
  );
  await assert.rejects(
    readReturnedSaarCopy(await makeCopy([], {email: 'someone.else@example.test'}), templates, request),
    /This SAAR is for someone\.else@example\.test, not ana\.rivera@example\.test/
  );
  await assert.rejects(readReturnedSaarCopy(new Uint8Array(), templates, request), /up to 25 MB/);
});

test("storing a copy sends its SHA-256 and accepts only the launcher's matching confirmation", async () => {
  const bytes = await makeCopy([]),
    hash = await sha256Bytes(bytes),
    actions: string[] = [];
  const reply = (value: unknown) => async (action: string) => {
    actions.push(action);
    return new Response(JSON.stringify(value), {headers: {'Content-Type': 'application/json'}});
  };
  assert.deepEqual(
    await storeSaarCopy(reply({filename: '01.pdf', sha256: hash, size: bytes.length}), request, bytes),
    {filename: '01.pdf', sha256: hash, size: bytes.length},
    'the size stored is kept for the draft size limit'
  );
  assert.equal(actions[0], `saar-copy?request=req-1&sha256=${hash}&after=0`);
  await assert.rejects(
    storeSaarCopy(reply({filename: '01.pdf', sha256: '0'.repeat(64)}), request, bytes),
    /did not confirm/
  );
  await assert.rejects(storeSaarCopy(reply({filename: '../x.pdf', sha256: hash}), request, bytes), /did not confirm/);
});

test('routing is for Full Access with the launcher; the launcher attaches only a hash-checked blank form or stored copy', () => {
  const component = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8'),
    program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8'),
    storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
  assert.match(component, /const panes=canWrite&&!!send,/);
  assert.match(
    component,
    /\{panes&&send&&<div className="saar-panel" ref=\{panelArea\}>\{selected\?<SaarRequestPanel /
  );
  assert.match(program, /!String\.Equals\(value, "saar-form", StringComparison\.Ordinal\)/);
  assert.match(
    program,
    /String\.Equals\(value,\s*"saar-form",\s*StringComparison\.Ordinal\)\s*\?\s*storage\.SaarFormAttachmentName\(systemId\)/,
    "a saar-form attachment is reported under the default form's file name, not the User Agreement's"
  );
  const kinds = readSource(new URL('../portable-launcher/OutlookReportAttachment.cs', import.meta.url), 'utf8');
  assert.match(program, /PortableStorage\.ValidateOutlookAttachmentKinds\(/);
  assert.match(kinds, /\(saarCopy \? 1 : 0\) > 1\)/, 'a SAAR copy is never combined with another attachment');
  assert.match(kinds, /if \(!snapshot \|\| !spreadsheet \|\| saarCopy\)/, 'nor added to an Organization Notice');
  assert.match(
    storage,
    /if \(String\.Equals\(templateType, "saar-form", StringComparison\.Ordinal\)\) return StageSaarFormAttachment\(systemId\);/
  );
  const forms = readSource(new URL('../portable-launcher/PortableSaarTemplates.cs', import.meta.url), 'utf8');
  assert.match(
    forms,
    /ReadSaarTemplateBytes\(systemId, null, out filename\);\s*return StageOutlookAttachmentBytes\(bytes, filename\);/,
    'the default form is attached only after its hash check, under its own file name'
  );
});

test('a stored copy is read back only when it still matches the recorded SHA-256', async () => {
  const bytes = await makeCopy([]),
    hash = await sha256Bytes(bytes),
    withCopy: SaarRequest = {
      ...request,
      copies: [{filename: '01.pdf', sha256: hash, received: context.now, receivedBy: context.actor, signedStages: []}]
    },
    actions: string[] = [];
  const send =
    (body: Uint8Array, ok = true) =>
    async (action: string) => {
      actions.push(action);
      return new Response(body as BodyInit, {status: ok ? 200 : 404});
    };
  assert.deepEqual(await readSaarCopy(send(bytes), withCopy, '01.pdf'), bytes);
  assert.equal(actions[0], `saar-file?request=req-1&file=01.pdf&sha256=${hash}`);
  await assert.rejects(
    readSaarCopy(send(await makeCopy([elementAt(signatureNames, 0)])), withCopy, '01.pdf'),
    /no longer matches the SHA-256/
  );
  await assert.rejects(readSaarCopy(send(bytes), withCopy, '02.pdf'), /not recorded on this SAAR request/);
  await assert.rejects(
    readSaarCopy(
      send(new TextEncoder().encode('That SAAR copy is no longer in SAAR In Progress.'), false),
      withCopy,
      '01.pdf'
    ),
    /no longer in SAAR In Progress/
  );
});
