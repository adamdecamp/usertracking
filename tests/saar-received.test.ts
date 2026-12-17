import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {sha256Bytes} from '../app/backup-utils.ts';
import {readReceivedSaar, startFromReceivedSaar} from '../app/application/saar-received.ts';
import {saarDraftMessage} from '../app/application/saar-routing.ts';
import {
  createSaarRequest,
  decodeSaarRequests,
  firstSaarDraftForStage,
  lastSaarDraftForStage,
  openSaarRequestFor,
  saarFollowUpDue,
  saarQueueSummary,
  type SaarRequest
} from '../app/domain/saar-requests.ts';
import {saarStageLabels, type SaarFieldMap} from '../app/domain/saar-stages.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';
import {elementAt} from './support/defined.ts';
import {oneSaarTemplate} from './support/saar-templates.ts';

const actor = 'Synthetic Operator',
  started = '2026-12-01T15:00:00.000Z';
const signatureNames = [
  '12 User Signature',
  '14a Security Manager Digital Signature',
  '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
  '21 SIL PM DIGITAL SIGNATURE',
  '22 SIL ISSM/O DIGITAL SIGNATURE',
  'Part IV Row 1 Created By Digital Signature'
];
const map: SaarFieldMap = {
  requester: signatureNames[0],
  securityManager: signatureNames[1],
  supervisor: signatureNames[2],
  informationOwner: signatureNames[3],
  isso: signatureNames[4],
  accountCreated: signatureNames[5]
};
const templates = oneSaarTemplate(map);
const receivedSigned = signatureNames.slice(0, 3);
const user = (id: string, email: string, extra: Partial<UserRecord> = {}): UserRecord => ({
  id,
  systemId: 'sys',
  organization: 'Example Org',
  affiliatedOrganizations: [],
  last: 'Chen',
  first: 'Li',
  middle: '',
  email,
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: [],
  changes: [],
  exceptions: [],
  extractionProvenance: {},
  ...extra
});

async function makeSaar(
  signed: readonly string[],
  fields: {name?: string; organization?: string; email?: string; designation?: 'Contractor' | 'Civilian'}
) {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage(),
    form = pdf.getForm();
  if (fields.name) form.createTextField('1 NAME').setText(fields.name);
  if (fields.organization) form.createTextField('2 ORGANIZATION').setText(fields.organization);
  if (fields.email) form.createTextField('4 OFFICIAL EMAIL ADDRESS').setText(fields.email);
  if (fields.designation) {
    const box = form.createCheckBox(fields.designation);
    box.addToPage(page, {x: 0, y: 0, width: 10, height: 10});
    box.check();
  }
  for (const name of signatureNames) {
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

test('a received SAAR is read for the person and the stages already signed, ready for the SIL PM', async () => {
  const bytes = await makeSaar(receivedSigned, {
    name: 'Rivera, Ana M',
    organization: 'example org',
    email: 'Ana.Rivera@example.test',
    designation: 'Civilian'
  });
  const read = await readReceivedSaar(bytes, templates, {users: [], systemId: 'sys', organizations: ['Example Org']});
  assert.deepEqual(
    read.person,
    {
      last: 'Rivera',
      first: 'Ana',
      middle: 'M',
      organization: 'Example Org',
      email: 'ana.rivera@example.test',
      designation: 'CIV'
    },
    "the form's organization matches a known one regardless of case"
  );
  assert.deepEqual(read.signedStages, ['requester', 'securityManager', 'supervisor']);
  assert.equal(read.next, 'informationOwner');
  assert.equal(read.formOrganization, undefined);
  const unknownOrg = await readReceivedSaar(
    await makeSaar(receivedSigned, {
      name: 'Rivera, Ana',
      organization: 'Partner Division',
      email: 'ana.rivera@example.test'
    }),
    templates,
    {users: [], systemId: 'sys', organizations: ['Example Org']}
  );
  assert.equal(unknownOrg.person.organization, '', 'an organization RAPTOR does not know is never guessed');
  assert.equal(unknownOrg.formOrganization, 'Partner Division');
});

test("a received SAAR for an existing user takes the user's record, and one RAPTOR cannot read is refused", async () => {
  const bytes = await makeSaar(receivedSigned, {
    name: 'Chen, L',
    email: 'li.chen@example.test',
    designation: 'Contractor'
  });
  const read = await readReceivedSaar(bytes, templates, {
    users: [user('u-2', 'LI.CHEN@example.test'), user('u-9', 'li.chen@example.test', {systemId: 'other'})],
    systemId: 'sys',
    organizations: []
  });
  assert.equal(read.userId, 'u-2');
  assert.deepEqual(read.person, {
    last: 'Chen',
    first: 'Li',
    middle: '',
    organization: 'Example Org',
    email: 'li.chen@example.test',
    designation: 'CTR'
  });
  await assert.rejects(
    readReceivedSaar(await makeSaar(receivedSigned, {name: 'Chen, Li'}), templates, {
      users: [],
      systemId: 'sys',
      organizations: []
    }),
    /could not read the official email/
  );
  await assert.rejects(
    readReceivedSaar(
      await makeSaar([], {email: 'x@example.test'}),
      oneSaarTemplate({...map, isso: 'Not On This Form'}),
      {users: [], systemId: 'sys', organizations: []}
    ),
    /does not match any of this system's DD 2875 templates \(DD 2875 \(first template\): missing "Not On This Form"\)/
  );
});

test('starting from a received SAAR keeps it as the first copy and waits on the next unsigned stage', async () => {
  const bytes = await makeSaar(receivedSigned, {
      name: 'Rivera, Ana',
      organization: 'Example Org',
      email: 'ana.rivera@example.test',
      designation: 'Civilian'
    }),
    hash = await sha256Bytes(bytes);
  const read = await readReceivedSaar(bytes, templates, {users: [], systemId: 'sys', organizations: ['Example Org']});
  const sent: string[] = [],
    send = async (action: string) => {
      sent.push(action);
      return new Response(JSON.stringify({filename: '01.pdf', sha256: hash, size: bytes.length}), {
        headers: {'Content-Type': 'application/json'}
      });
    };
  const input = {
    person: read.person,
    accountType: 'General' as const,
    privilegedTypes: [],
    justification: 'As stated in Block 13 of the received SAAR.'
  };
  const result = await startFromReceivedSaar(send, input, read, [], {
    id: 'req-r',
    now: started,
    actor,
    filename: 'Rivera SAAR.pdf',
    users: [],
    systemId: 'sys',
    userId: 'user-r'
  });
  assert.match(elementAt(sent, 0), /^saar-copy\?request=req-r&sha256=/);
  assert.equal(result.request.stage, 'informationOwner');
  assert.equal(result.request.stageSince, started);
  assert.deepEqual(result.request.copies, [
    {
      filename: '01.pdf',
      sha256: hash,
      received: started,
      receivedBy: actor,
      signedStages: ['requester', 'securityManager', 'supervisor'],
      size: elementAt(result.request.copies, 0).size,
      matchedTemplateId: 'blank',
      matchedTemplateSha256: elementAt(templates.templates, 0).sha256
    }
  ]);
  assert.ok((elementAt(result.request.copies, 0).size ?? 0) > 0, 'the copy records how large it is');
  assert.match(
    result.audit,
    /^SAAR REQUEST STARTED FROM RECEIVED SAAR: Rivera, Ana \(Example Org\); CIV; General; account created by the system owner; new person; In Progress user created; Rivera SAAR\.pdf stored as 01\.pdf; SHA-256 [0-9a-f]{64}; signed: Requester, Security Manager, Supervisor \/ Sponsor; now waiting on Information Owner \/ PM$/
  );
  assert.deepEqual(decodeSaarRequests([result.request]), [result.request]);
  assert.equal(result.request.userId, 'user-r', 'the request names the In Progress user created with it');
  assert.equal(result.patch?.create?.id, 'user-r');
  assert.equal(result.patch?.create?.accountStatus, 'inProgress');
  assert.match(result.message, / Ana Rivera was added as an In Progress user\./);
  await assert.rejects(
    startFromReceivedSaar(send, input, read, [result.request], {
      id: 'req-2',
      now: started,
      actor,
      filename: 'again.pdf',
      users: [],
      systemId: 'sys',
      userId: 'user-2'
    }),
    /already has an open SAAR request\. Add this PDF to that request with Add Signed Copy instead\./
  );
  await assert.rejects(
    startFromReceivedSaar(send, {...input, person: {...input.person, email: 'other@example.test'}}, read, [], {
      id: 'req-3',
      now: started,
      actor,
      filename: 'x.pdf',
      users: [],
      systemId: 'sys',
      userId: 'user-3'
    }),
    /This SAAR is for ana\.rivera@example\.test, not other@example\.test/
  );
  assert.equal(sent.length, 1, 'a refused start stores nothing');
});

const waiting = (stage: SaarRequest['stage'], extra: Partial<SaarRequest> = {}): SaarRequest => ({
  ...createSaarRequest(
    {
      person: {
        last: 'Rivera',
        first: 'Ana',
        middle: '',
        organization: 'Example Org',
        email: 'ana.rivera@example.test',
        designation: 'CIV'
      },
      accountType: 'General',
      privilegedTypes: [],
      justification: 'x'
    },
    {id: `req-${stage}`, now: started, actor}
  ),
  stage,
  ...extra
});

test('the hand-off for account creation and follow-ups read as such', () => {
  const ready = waiting('accountCreated');
  assert.equal(
    saarDraftMessage(ready, 'accountCreated', 'Lab System').subject,
    'SAAR for Rivera, Ana (Example Org): account creation needed'
  );
  assert.match(
    saarDraftMessage(ready, 'accountCreated', 'Lab System').body,
    /has every approval and is ready for account creation on Lab System[\s\S]*sign Part IV "Created By"/
  );
  const sentOnce = waiting('informationOwner', {
    drafts: [
      {stage: 'informationOwner', to: 'pm@example.test', at: '2026-12-02T09:00:00.000Z', by: actor},
      {stage: 'informationOwner', to: 'pm@example.test', at: '2026-12-04T09:00:00.000Z', by: actor}
    ]
  });
  assert.equal(firstSaarDraftForStage(sentOnce, 'informationOwner')?.at, '2026-12-02T09:00:00.000Z');
  assert.equal(lastSaarDraftForStage(sentOnce)?.at, '2026-12-04T09:00:00.000Z');
  const message = saarDraftMessage(sentOnce, 'informationOwner', 'Lab System');
  assert.equal(
    message.subject,
    'Follow-up: SAAR for Rivera, Ana (Example Org): Information Owner / PM signature needed'
  );
  assert.match(message.body, /^This is a follow-up to the request first sent 2026-12-02\./);
  assert.equal(
    firstSaarDraftForStage({...sentOnce, stageSince: '2026-12-05T00:00:00.000Z'}, 'informationOwner'),
    undefined,
    'drafts from before the request reached this stage do not count'
  );
  assert.equal(firstSaarDraftForStage(sentOnce, 'isso'), undefined);
});

test('the queue counts open requests by who they wait on, and flags the ones due a follow-up', () => {
  const now = new Date('2026-12-08T15:00:00.000Z'),
    label = (stage: keyof typeof saarStageLabels) => `Waiting on ${saarStageLabels[stage]}`;
  const pmOld = waiting('informationOwner'),
    pmNudged = waiting('informationOwner', {
      id: 'req-b',
      drafts: [{stage: 'informationOwner', to: 'pm@example.test', at: '2026-12-07T00:00:00.000Z', by: actor}]
    });
  const creation = waiting('accountCreated', {stageSince: '2026-12-06T15:00:00.000Z'}),
    closed = waiting('complete', {id: 'req-c', status: 'closed', ended: started, endedBy: actor});
  assert.equal(saarFollowUpDue(pmOld, now), true, 'a week with no draft');
  assert.equal(saarFollowUpDue(pmNudged, now), false, 'a draft a day ago');
  assert.equal(saarFollowUpDue(creation, now), false, 'two days at account creation');
  assert.equal(saarFollowUpDue(closed, now), false);
  assert.deepEqual(saarQueueSummary([pmOld, pmNudged, creation, closed], now, label), [
    {waitingOn: 'Waiting on Information Owner / PM', count: 2, oldestDays: 7, followUps: 1},
    {waitingOn: 'Waiting on Account Created (Part IV)', count: 1, oldestDays: 2, followUps: 0}
  ]);
  assert.equal(openSaarRequestFor([closed, pmOld], ' ANA.RIVERA@example.test ')?.id, pmOld.id);
  assert.equal(openSaarRequestFor([closed], 'ana.rivera@example.test'), undefined);
});

test('Full Access starts from a received SAAR and sends for account creation in one step', () => {
  const list = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8'),
    actions = readSource(new URL('../app/components/SaarRequestPanel.tsx', import.meta.url), 'utf8');
  assert.match(
    list,
    /\{canWrite&&send&&<><input ref=\{receivedInput\} type="file"[^>]*aria-label="Start from Signed SAARs" disabled=\{busy\|\|!templates\}[\s\S]*?\/><button ref=\{receivedButton\} type="button" disabled=\{busy\|\|!templates\}[\s\S]*?onClick=\{\(\)=>\{opener\.current='received';receivedInput\.current\?\.click\(\)\}\}>Start from Signed SAARs…<\/button><\/>\}/
  );
  for (const source of [
    list,
    actions,
    readSource(new URL('../app/components/SaarFormSetup.tsx', import.meta.url), 'utf8')
  ])
    assert.doesNotMatch(source, /button-like/, 'every SAAR file picker is a real, focusable button');
  assert.match(list, /readOnly=\{!!received\}/, 'the official email stays the one on the form');
  assert.match(
    actions,
    /draftLabel=\(stage:SaarStageKey,followUp:boolean\)=>stage==='accountCreated'\?followUp\?'Draft Account Creation Follow-up':request\.delegatedTo\?`Draft Email to \$\{request\.delegatedTo\.organization\} for Account Creation`:'Draft Account Creation Email'/
  );
  // Part IV's main step drafts the account creation email for the batch holding the request.
  assert.match(
    actions,
    /<button type="button" className="primary" disabled=\{off\|\|formMissing\|\|!address\.trim\(\)\}[^>]*onClick=\{\(\)=>void draftBatch\(batch,followUp\)\}>/
  );
});
