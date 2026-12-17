import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {PDFDocument, PDFHexString, PDFString} from 'pdf-lib';
import {
  maxReceivedSaarBatch,
  readReceivedSaarBatch,
  startReceivedSaarBatch
} from '../app/application/saar-batch-intake.ts';
import {
  accountCreationAttachments,
  accountCreationBatches,
  accountCreationDraftMessage,
  accountCreationFollowUps,
  assumedSaarCopyBytes,
  maxSaarCopiesPerDraft,
  maxSaarDraftBytes,
  openAccountCreationDraft,
  withAccountCreationDraft
} from '../app/application/saar-batch-send.ts';
import {createSaarRequest, type SaarRequest} from '../app/domain/saar-requests.ts';
import type {OrganizationContact} from '../app/domain/organization-contacts.ts';
import type {SaarFieldMap} from '../app/domain/saar-stages.ts';
import {elementAt} from './support/defined.ts';
import {oneSaarTemplate} from './support/saar-templates.ts';

const actor = 'Synthetic Operator',
  at = '2026-12-02T10:00:00.000Z';
const names = [
  '12 User Signature',
  '14a Security Manager Digital Signature',
  '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
  '21 SIL PM DIGITAL SIGNATURE',
  '22 SIL ISSM/O DIGITAL SIGNATURE',
  'Part IV Row 1 Created By Digital Signature'
];
const map: SaarFieldMap = {
  requester: names[0],
  securityManager: names[1],
  supervisor: names[2],
  informationOwner: names[3],
  isso: names[4],
  accountCreated: names[5]
};
const templates = oneSaarTemplate(map);
const approved = names.slice(0, 5);

async function saar(person: {name: string; organization: string; email: string}, signed: readonly string[] = approved) {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage(),
    form = pdf.getForm();
  form.createTextField('1 NAME').setText(person.name);
  form.createTextField('2 ORGANIZATION').setText(person.organization);
  form.createTextField('4 OFFICIAL EMAIL ADDRESS').setText(person.email);
  const box = form.createCheckBox('Contractor');
  box.addToPage(page, {x: 0, y: 0, width: 10, height: 10});
  box.check();
  for (const name of names) {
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

/** A stand-in launcher: stores copies as numbered files and records each Outlook draft it is asked for. */
function launcher() {
  const counts = new Map<string, number>(),
    drafts: Record<string, unknown>[] = [];
  const send = async (action: string, init?: RequestInit) => {
    if (action === 'outlook-draft') {
      drafts.push(JSON.parse(String(init?.body)));
      return new Response(JSON.stringify({queued: true, operationId: 'OP1'}), {
        headers: {'Content-Type': 'application/json'}
      });
    }
    const query = new URLSearchParams(action.slice(action.indexOf('?') + 1)),
      request = query.get('request')!,
      count = (counts.get(request) ?? 0) + 1;
    counts.set(request, count);
    return new Response(
      JSON.stringify({filename: `${String(count).padStart(2, '0')}.pdf`, sha256: query.get('sha256')}),
      {headers: {'Content-Type': 'application/json'}}
    );
  };
  return {send, drafts};
}

const context = {users: [], systemId: 'sys', organizations: ['Example Org', 'Partner Org']};
let ids = 0;
const newId = () => `req-${++ids}`;

test('a batch of received SAARs is read for review; repeats, open requests and unreadable files are left out with the reason', async () => {
  const open: SaarRequest = {
    ...createSaarRequest(
      {
        person: {
          last: 'Shaw',
          first: 'Ana',
          middle: '',
          organization: 'Example Org',
          email: 'ana.shaw@example.test',
          designation: 'CTR'
        },
        accountType: 'General',
        privilegedTypes: [],
        justification: 'Lab.'
      },
      {id: 'old', now: at, actor}
    )
  };
  const rivera = await saar({name: 'Rivera, Ana', organization: 'Example Org', email: 'ana.rivera@example.test'});
  const rows = await readReceivedSaarBatch(
    [
      {name: 'rivera.pdf', bytes: rivera},
      {
        name: 'okafor.pdf',
        bytes: await saar({name: 'Okafor, Dan', organization: 'Partner Division', email: 'dan.okafor@example.test'})
      },
      {name: 'rivera-again.pdf', bytes: rivera},
      {
        name: 'shaw.pdf',
        bytes: await saar({name: 'Shaw, Ana', organization: 'Example Org', email: 'ana.shaw@example.test'})
      },
      {name: 'notes.pdf', bytes: new Uint8Array([1, 2, 3])}
    ],
    templates,
    {...context, requests: [open]}
  );
  assert.deepEqual(
    rows.map(row => [row.file, row.include]),
    [
      ['rivera.pdf', true],
      ['okafor.pdf', true],
      ['rivera-again.pdf', false],
      ['shaw.pdf', false],
      ['notes.pdf', false]
    ]
  );
  assert.equal(elementAt(rows, 0).input?.person.organization, 'Example Org');
  assert.equal(
    elementAt(rows, 1).input?.person.organization,
    '',
    'an organization RAPTOR does not know is left for the operator'
  );
  assert.equal(elementAt(rows, 1).received?.formOrganization, 'Partner Division');
  assert.match(elementAt(rows, 2).problem!, /rivera\.pdf in this batch is already for ana\.rivera@example\.test/);
  assert.match(elementAt(rows, 3).problem!, /already has an open SAAR request\. Use Add Signed Copies for this file\./);
  assert.ok(elementAt(rows, 4).problem, 'an unreadable file says why');
  await assert.rejects(
    readReceivedSaarBatch(
      Array.from({length: maxReceivedSaarBatch + 1}, () => ({name: 'x.pdf', bytes: rivera})),
      templates,
      {...context, requests: []}
    ),
    /up to 50 SAARs/
  );
});

test('starting a batch saves each request before the next and skips rows the operator left incomplete', async () => {
  const rows = await readReceivedSaarBatch(
    [
      {
        name: 'rivera.pdf',
        bytes: await saar({name: 'Rivera, Ana', organization: 'Example Org', email: 'ana.rivera@example.test'})
      },
      {
        name: 'okafor.pdf',
        bytes: await saar({name: 'Okafor, Dan', organization: 'Partner Division', email: 'dan.okafor@example.test'})
      },
      {
        name: 'park.pdf',
        bytes: await saar({name: 'Park, Lena', organization: 'Partner Org', email: 'lena.park@example.test'})
      }
    ],
    templates,
    {...context, requests: []}
  );
  const third = elementAt(rows, 2);
  rows[2] = {
    ...third,
    input: {...third.input!, delegatedTo: {organization: 'Partner Org', email: 'admins@partner.example.test'}}
  };
  const {send} = launcher(),
    saves: string[] = [],
    batches: string[][] = [];
  const created: string[] = [];
  const result = await startReceivedSaarBatch(send, rows, [], {
    newId,
    now: () => at,
    actor,
    users: [],
    systemId: context.systemId,
    saves: {
      save: async (_next, audit, deferred, patch) => {
        saves.push(audit);
        deferred.push(audit);
        if (patch?.create) created.push(`${patch.create.last}:${patch.create.accountStatus}`);
      },
      auditBatch: async lines => {
        batches.push(lines);
      }
    }
  });
  assert.deepEqual(created, ['Rivera:inProgress', 'Park:inProgress'], 'each start saves its In Progress user with it');
  assert.deepEqual(
    batches,
    [saves],
    'each start is saved locally on its own; the audit lines go in one batch at the end'
  );
  assert.deepEqual(
    result.outcomes.map(item => [item.file, item.started]),
    [
      ['rivera.pdf', true],
      ['okafor.pdf', false],
      ['park.pdf', true]
    ]
  );
  assert.match(
    elementAt(result.outcomes, 1).message,
    /organization/i,
    'the row without an organization says what is missing'
  );
  assert.equal(saves.length, 2);
  assert.match(
    elementAt(saves, 0),
    /^SAAR REQUEST STARTED FROM RECEIVED SAAR: Rivera, Ana \(Example Org\);.*now waiting on Account Created.*; started in a batch of 3$/
  );
  assert.equal(result.requests.length, 2);
  assert.ok(
    result.requests.every(request => request.stage === 'accountCreated' && request.copies.length === 1),
    'each request starts at account creation with the received SAAR as its first copy'
  );
});

const ready = (id: string, last: string, organization: string, extra: Partial<SaarRequest> = {}): SaarRequest => ({
  ...createSaarRequest(
    {
      person: {
        last,
        first: 'Ana',
        middle: '',
        organization,
        email: `${last.toLowerCase()}@example.test`,
        designation: 'CTR'
      },
      accountType: 'General',
      privilegedTypes: [],
      justification: 'Lab.'
    },
    {id, now: at, actor}
  ),
  stage: 'accountCreated',
  stageSince: at,
  copies: [{filename: '01.pdf', sha256: 'a'.repeat(64), received: at, receivedBy: actor, signedStages: ['requester']}],
  ...extra
});
const contacts: OrganizationContact[] = [
  {
    organization: 'Owner Org',
    position: 'System Administrator',
    name: 'Admins',
    methods: [{type: 'Email', value: 'sysadmin@owner.example.test'}]
  } as OrganizationContact
];

test('requests ready for account creation are grouped into one draft per account creator', () => {
  const partner = {organization: 'Partner Org', email: 'admins@partner.example.test'};
  const requests = [
    ready('a', 'Rivera', 'Example Org'),
    ready('b', 'Okafor', 'Partner Org', {delegatedTo: partner}),
    ready('c', 'Park', 'Partner Org', {delegatedTo: partner}),
    ready('d', 'Shaw', 'Example Org', {
      drafts: [{stage: 'accountCreated', to: 'sysadmin@owner.example.test', at, by: actor}]
    }),
    ready('e', 'Lee', 'Example Org', {stage: 'isso'}),
    ready('f', 'Kim', 'Example Org', {status: 'closed'})
  ];
  const batches = accountCreationBatches(requests, contacts, 'Owner Org');
  assert.deepEqual(
    batches.map(batch => [batch.organization, batch.to, batch.requests.map(request => request.id)]),
    [
      ['Owner Org', 'sysadmin@owner.example.test', ['a']],
      ['Partner Org', 'admins@partner.example.test', ['b', 'c']]
    ],
    'already sent, earlier stages and closed requests are not batched'
  );
  const unknown = accountCreationBatches([ready('a', 'Rivera', 'Example Org')], [], 'Owner Org');
  assert.deepEqual(
    unknown.map(batch => [batch.organization, batch.to]),
    [['Owner Org', '']],
    'with no System Administrator contact, the operator fills in To'
  );
  const sized = (id: string, size?: number) => {
    const request = ready(id, `Person${id}`, 'Partner Org', {delegatedTo: partner});
    return {...request, copies: request.copies.map(copy => ({...copy, ...(size !== undefined ? {size} : {})}))};
  };
  const many = accountCreationBatches(
    Array.from({length: maxSaarCopiesPerDraft + 3}, (_, index) => sized(`r${index}`, 300_000)),
    [],
    'Owner Org'
  );
  assert.deepEqual(
    many.map(batch => batch.requests.length),
    [25, 3],
    'a group over 25 SAARs is split into more drafts'
  );
  assert.equal(elementAt(many, 1).bytes, 900_000, 'each draft knows how large its attachments are');
  assert.ok(many.every(batch => batch.sizeKnown));
  const large = accountCreationBatches(
    Array.from({length: 6}, (_, index) => sized(`m${index}`, 6 * 1024 * 1024)),
    [],
    'Owner Org'
  );
  assert.deepEqual(
    large.map(batch => batch.requests.length),
    [3, 3],
    'a draft stops before its SAARs pass about 20 MB'
  );
  assert.ok(large.every(batch => batch.bytes <= maxSaarDraftBytes));
  assert.deepEqual(
    accountCreationBatches([sized('huge', 24 * 1024 * 1024), sized('small', 100_000)], [], 'Owner Org').map(batch =>
      batch.requests.map(request => request.id)
    ),
    [['huge'], ['small']],
    'a SAAR larger than the limit still goes, on its own'
  );
  assert.deepEqual(
    accountCreationBatches(
      Array.from({length: 12}, (_, index) => sized(`o${index}`)),
      [],
      'Owner Org'
    ).map(batch => [batch.requests.length, batch.sizeKnown]),
    [
      [Math.floor(maxSaarDraftBytes / assumedSaarCopyBytes), false],
      [12 - Math.floor(maxSaarDraftBytes / assumedSaarCopyBytes), false]
    ],
    'a copy stored before sizes were kept counts as 2 MB, and the draft size is not shown as known'
  );
  assert.notEqual(elementAt(many, 0).key, elementAt(many, 1).key);
  assert.deepEqual(
    [elementAt(batches, 0).delegated, elementAt(batches, 1).delegated],
    [false, true],
    "the system owner's group is told apart from a delegated organization"
  );
});

test('one draft attaches every SAAR in the batch under distinct names and is recorded on each request', async () => {
  const twin = ready('b', 'Rivera', 'Example Org', {
    person: {
      last: 'Rivera',
      first: 'Ana',
      middle: '',
      organization: 'Example Org',
      email: 'ana.rivera2@example.test',
      designation: 'CTR'
    }
  });
  const requests = [
    ready('a', 'Rivera', 'Example Org'),
    twin,
    ready('c', 'Okafor', 'Example Org', {privilegedTypes: ['Admin'], accountType: 'Privileged'})
  ];
  assert.deepEqual(
    accountCreationAttachments(requests).map(item => item.name),
    [
      'Rivera_Ana_(Example_Org)_SAAR_copy_01.pdf',
      'Rivera_Ana_(Example_Org)_SAAR_copy_01_2.pdf',
      'Okafor_Ana_(Example_Org)_SAAR_copy_01.pdf'
    ]
  );
  const message = accountCreationDraftMessage(requests, 'Lab System', map.accountCreated);
  assert.equal(message.subject, 'SAARs for account creation on Lab System: 3 people');
  assert.match(message.body, /- Okafor, Ana \(Example Org\): okafor@example\.test, Privileged \(Admin\)/);
  assert.match(
    message.body,
    /sign Part IV "Created By" \(the "Part IV Row 1 Created By Digital Signature" field\) on each SAAR/
  );
  const {send, drafts} = launcher();
  const {receipt, attachments} = await openAccountCreationDraft(
    send,
    requests,
    ' sysadmin@owner.example.test ',
    'Lab System',
    map.accountCreated
  );
  assert.equal(drafts.length, 1);
  assert.deepEqual(elementAt(drafts, 0).saarCopies, attachments);
  assert.equal(elementAt(drafts, 0).to, 'sysadmin@owner.example.test');
  assert.equal(elementAt(drafts, 0).saarRequest, undefined, 'the list replaces the single-copy fields');
  await assert.rejects(openAccountCreationDraft(send, requests, 'not an email', 'Lab System'), /email address/);
  const result = withAccountCreationDraft(
    [...requests, ready('z', 'Other', 'Example Org')],
    requests,
    'SysAdmin@Owner.example.test',
    {at, actor, organization: 'Owner Org', operationId: receipt.operationId, attachments}
  );
  assert.ok(
    result.requests
      .slice(0, 3)
      .every(
        request =>
          request.drafts.at(-1)?.to === 'sysadmin@owner.example.test' &&
          request.drafts.at(-1)?.stage === 'accountCreated'
      )
  );
  assert.equal(elementAt(result.requests, 3).drafts.length, 0, 'requests not in the draft are unchanged');
  assert.match(
    result.audit,
    /^SAAR DRAFT PREPARED: Account Created; 3 SAARs for Owner Org; to sysadmin@owner\.example\.test; operation OP1; attached Rivera, Ana \(Example Org\) copy 01\.pdf/
  );
  assert.equal(
    accountCreationBatches(result.requests, contacts, 'Owner Org').length,
    1,
    'once sent, only the untouched request is left to send'
  );
});

test('SAAR Requests takes several received SAARs at once and offers one account-creation draft per organization', () => {
  const list = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8');
  assert.match(
    list,
    /aria-label="Start from Signed SAARs" disabled=\{busy\|\|!templates\} multiple hidden onChange=\{event=>pickReceivedFiles\(event\.target\.files\)\}/
  );
  assert.match(
    list,
    /if\(files\.length<2\)\{pickReceived\(files\[0\]\);return\}/,
    'one file still opens the single form'
  );
  assert.match(list, /\{canWrite&&receivedBatch&&<SaarBatchIntake /);
  // The account creation drafts are in the overview, which the batch review replaces while it is open.
  assert.match(list, /\{canWrite&&!formOpen&&<div className=\{panes\?'saar-panes':undefined\}>/);
  assert.match(list, /\{templates&&<SaarAccountCreationDrafts accountCreation=\{accountCreation\} /);
  const drafts = readSource(new URL('../app/components/useSaarAccountCreation.ts', import.meta.url), 'utf8');
  assert.match(
    drafts,
    /maps\.push\(\(await requestSaarTemplate\(send,request,templates\)\)\?\.map\);const fieldName=sharedAccountCreatedField\(maps\);const\{receipt,attachments\}=await openAccountCreationDraft\(send,batch\.requests,address,systemName,fieldName,followUp\)/
  );
  assert.match(
    drafts,
    /accountCreationFollowUps\(requests,now\(\),systemOrganization\)/,
    'follow-ups are listed beside first sends'
  );
  assert.match(drafts, /withAccountCreationDraft\(requests,batch\.requests,address,/);
});

test('requests sent for account creation with no reply are grouped into one follow-up per address they went to', async () => {
  const sent = (to: string, day: string) => ({
    drafts: [{stage: 'accountCreated' as const, to, at: `2026-11-${day}T10:00:00.000Z`, by: actor}],
    stageSince: '2026-11-20T10:00:00.000Z'
  });
  const partner = {organization: 'Partner Org', email: 'admins@partner.example.test'};
  const requests = [
    ready('a', 'Rivera', 'Example Org', sent('sysadmin@owner.example.test', '21')),
    ready('b', 'Okafor', 'Partner Org', {delegatedTo: partner, ...sent('admins@partner.example.test', '22')}),
    ready('c', 'Park', 'Partner Org', {delegatedTo: partner, ...sent('admins@partner.example.test', '21')}),
    ready('d', 'Shaw', 'Example Org', sent('sysadmin@owner.example.test', '30')),
    ready('e', 'Lee', 'Example Org', {stageSince: '2026-11-20T10:00:00.000Z'})
  ];
  const now = new Date('2026-12-02T10:00:00.000Z');
  const followUps = accountCreationFollowUps(requests, now, 'Owner Org');
  assert.deepEqual(
    followUps.map(batch => [batch.organization, batch.to, batch.requests.map(request => request.id)]),
    [
      ['Owner Org', 'sysadmin@owner.example.test', ['a']],
      ['Partner Org', 'admins@partner.example.test', ['b', 'c']]
    ],
    'a recent draft and a request never sent are not followed up'
  );
  const message = accountCreationDraftMessage(elementAt(followUps, 1).requests, 'Lab System', undefined, true);
  assert.equal(message.subject, 'Follow-up: SAARs for account creation on Lab System: 2 people');
  assert.match(message.body, /^This is a follow-up\. RAPTOR has no completed SAAR back yet for the requests below\./);
  assert.match(message.body, /- Okafor, Ana \(Partner Org\): okafor@example\.test, General; first sent 2026-11-22/);
  const {send, drafts} = launcher();
  const {receipt, attachments} = await openAccountCreationDraft(
    send,
    elementAt(followUps, 1).requests,
    elementAt(followUps, 1).to,
    'Lab System',
    undefined,
    true
  );
  assert.match(String(elementAt(drafts, 0).subject), /^Follow-up: /);
  const result = withAccountCreationDraft(requests, elementAt(followUps, 1).requests, elementAt(followUps, 1).to, {
    at: now.toISOString(),
    actor,
    organization: 'Partner Org',
    operationId: receipt.operationId,
    followUp: true,
    attachments
  });
  assert.match(
    result.audit,
    /^SAAR DRAFT PREPARED: Account Created; follow-up; 2 SAARs for Partner Org; to admins@partner\.example\.test/
  );
  assert.deepEqual(
    accountCreationFollowUps(result.requests, now, 'Owner Org').map(batch => batch.to),
    ['sysadmin@owner.example.test'],
    'a follow-up resets the clock for the requests it carried'
  );
});
