import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {
  cancelSaarRequest,
  createSaarRequest,
  daysAtSaarStage,
  decodeSaarRequests,
  newSaarRequestProblems,
  saarRequestLabel,
  saarRequestLimit,
  saarRequestWaitingOn,
  withinSaarRequestLimit,
  type NewSaarRequest
} from '../app/domain/saar-requests.ts';
import {elementAt} from './support/defined.ts';

const input: NewSaarRequest = {
  person: {
    last: ' Rivera ',
    first: 'Ana',
    middle: 'M',
    organization: 'Example Org',
    email: 'Ana.Rivera@Example.test',
    designation: 'CIV'
  },
  accountType: 'Privileged',
  privilegedTypes: ['Admin', 'Admin', ' CM '],
  justification: 'Needs admin access\r\nfor the lab.'
};
const context = {id: 'saar-1', now: '2026-12-01T15:00:00.000Z', actor: 'Synthetic Operator'};

test('starting a SAAR request cleans its fields and waits on the requester', () => {
  const request = createSaarRequest(input, context);
  assert.deepEqual(request, {
    id: 'saar-1',
    created: context.now,
    createdBy: context.actor,
    person: {
      last: 'Rivera',
      first: 'Ana',
      middle: 'M',
      organization: 'Example Org',
      email: 'ana.rivera@example.test',
      designation: 'CIV'
    },
    accountType: 'Privileged',
    privilegedTypes: ['ADMIN', 'CM'], // spelled as the user record spells them
    justification: 'Needs admin access\nfor the lab.',
    stage: 'requester',
    stageSince: context.now,
    copies: [],
    drafts: [],
    status: 'open'
  });
  assert.equal(saarRequestLabel(request), 'Rivera, Ana M (Example Org)');
  assert.deepEqual(
    createSaarRequest({...input, accountType: 'General', userId: 'user-7'}, context).privilegedTypes,
    [],
    'a General request carries no privileged types'
  );
  assert.equal(createSaarRequest({...input, userId: 'user-7'}, context).userId, 'user-7');
});

test('a request is refused with every problem the Start form must fix', () => {
  const problems = newSaarRequestProblems({
    person: {
      last: '',
      first: '',
      middle: 'TOO-LONG-MIDDLE',
      organization: '',
      email: 'not-an-email',
      designation: 'XYZ' as never
    },
    accountType: 'Privileged',
    privilegedTypes: [],
    justification: ' '
  });
  assert.equal(problems.length, 8);
  assert.throws(
    () => createSaarRequest({...input, justification: 'x'.repeat(2001)}, context),
    /justification for access \(up to 2,000 characters\)/
  );
});

test('cancelling needs an open request and a reason', () => {
  const request = createSaarRequest(input, context),
    cancelled = cancelSaarRequest(request, {
      now: '2026-12-02T00:00:00.000Z',
      actor: 'Synthetic Operator',
      reason: ' Duplicate  request '
    });
  assert.equal(cancelled.status, 'cancelled');
  assert.equal(cancelled.endReason, 'Duplicate request');
  assert.throws(() => cancelSaarRequest(cancelled, {...context, reason: 'Again'}), /Only an open SAAR request/);
  assert.throws(() => cancelSaarRequest(request, {...context, reason: ' '}), /Enter why/);
});

test('days at the current stage count whole days', () => {
  const request = createSaarRequest(input, context);
  assert.equal(daysAtSaarStage(request, new Date('2026-12-01T20:00:00.000Z')), 0);
  assert.equal(daysAtSaarStage(request, new Date('2026-12-04T15:00:00.000Z')), 3);
});

test("account creation delegated to another organization waits for that organization's completed SAAR", () => {
  const delegated = createSaarRequest(
      {...input, delegatedTo: {organization: ' Partner Org ', email: 'Accounts@Partner.example.test'}},
      context
    ),
    label = (stage: string) => `Waiting on ${stage}`;
  assert.deepEqual(delegated.delegatedTo, {organization: 'Partner Org', email: 'accounts@partner.example.test'});
  assert.equal(
    saarRequestWaitingOn({...delegated, stage: 'accountCreated'}, label),
    'Waiting on Partner Org to return the completed SAAR'
  );
  assert.equal(saarRequestWaitingOn({...delegated, stage: 'supervisor'}, label), 'Waiting on supervisor');
  assert.equal(
    saarRequestWaitingOn({...createSaarRequest(input, context), stage: 'accountCreated'}, label),
    'Waiting on accountCreated',
    'the system owner creates the account when nothing is delegated'
  );
  assert.equal(saarRequestWaitingOn({...delegated, stage: 'complete'}, label), 'Ready to close out');
  assert.match(
    newSaarRequestProblems({...input, delegatedTo: {organization: '', email: 'nobody'}}).join(' '),
    /organization that creates the account.*returns the completed SAAR/
  );
  assert.deepEqual(decodeSaarRequests([delegated]), [delegated]);
  assert.equal(
    decodeSaarRequests([{...delegated, delegatedTo: {organization: 'Partner Org', email: 'nobody'}}]),
    undefined
  );
  assert.equal(
    decodeSaarRequests([{...delegated, delegatedTo: {organization: 'Partner Org', email: 'a@b.test', extra: 1}}]),
    undefined
  );
});

test('persisted requests decode strictly', () => {
  const open = createSaarRequest(input, context),
    copy = {
      filename: 'saar-1-1.pdf',
      sha256: 'a'.repeat(64),
      received: context.now,
      receivedBy: context.actor,
      signedStages: ['requester']
    },
    draft = {stage: 'supervisor', to: 'sponsor@example.test', at: context.now, by: context.actor};
  const closed = {
    ...open,
    id: 'saar-2',
    status: 'closed',
    stage: 'complete',
    ended: context.now,
    endedBy: context.actor,
    closedArtifact: 'Rivera_Ana_(Example Org)_PRIV_SAAR_01DEC2026.pdf',
    copies: [copy],
    drafts: [draft]
  };
  assert.deepEqual(decodeSaarRequests([open, closed]), [open, closed]);
  const bad: [string, unknown][] = [
    ['repeated id', [open, open]],
    ['General with privileged types', [{...open, accountType: 'General'}]],
    ['unknown stage', [{...open, stage: 'approver'}]],
    ['open with an end', [{...open, ended: context.now, endedBy: context.actor}]],
    ['closed without its filed SAAR', [{...closed, closedArtifact: undefined}]],
    ['reason on a closed request', [{...closed, endReason: 'x'}]],
    ['bad copy hash', [{...closed, copies: [{...copy, sha256: 'xyz'}]}]],
    ['repeated signed stage', [{...closed, copies: [{...copy, signedStages: ['requester', 'requester']}]}]],
    ['bad draft address', [{...closed, drafts: [{...draft, to: 'nobody'}]}]],
    ['control characters', [{...open, person: {...open.person, last: 'Ri\u0000vera'}}]],
    ['not a list', {}]
  ];
  for (const [label, value] of bad)
    assert.equal(decodeSaarRequests(JSON.parse(JSON.stringify(value))), undefined, label);
  assert.equal(
    decodeSaarRequests(Array.from({length: 2001}, (_, index) => ({...open, id: `r${index}`}))),
    undefined,
    'at most 2,000 requests per system'
  );
});

test('a delegated organization returns SAARs from its System Administrator, else its first contact email', async () => {
  const {delegationEmailFor} = await import('../app/domain/saar-requests.ts');
  const contacts = [
    {
      id: '1',
      organization: 'Partner Org',
      position: 'ISSO',
      name: 'A',
      methods: [
        {type: 'Phone' as const, value: '555-555-0100'},
        {type: 'Email' as const, value: 'isso@partner.example.test'}
      ]
    },
    {
      id: '2',
      organization: 'Partner Org',
      position: 'System Administrator',
      name: 'B',
      methods: [{type: 'Email' as const, value: 'admin@partner.example.test'}]
    },
    {
      id: '3',
      organization: 'Other Org',
      position: 'ISSM',
      name: 'C',
      methods: [{type: 'Email' as const, value: 'issm@other.example.test'}]
    }
  ];
  assert.equal(delegationEmailFor(contacts, 'partner org'), 'admin@partner.example.test');
  assert.equal(delegationEmailFor(contacts, 'Other Org'), 'issm@other.example.test');
  assert.equal(delegationEmailFor(contacts, 'Nobody'), '');
});

test('User Administration lists SAAR Requests for everyone; only Full Access sees Start and Cancel; saves go through the system manifest and the audit log', async () => {
  const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
  const header = read('../app/components/OperatorDashboardHeader.tsx'),
    component = read('../app/components/SaarRequests.tsx'),
    page = read('../app/page.tsx');
  assert.match(
    header,
    /\{props\.portableHost&&<button disabled=\{props\.syncRunning\|\|!mapped\} onClick=\{\(\)=>runMenuAction\(props\.onSaarRequests\)\}>SAAR Requests<\/button>\}/
  );
  assert.match(component, /\{canWrite&&<button ref=\{startButton\}[\s\S]*?>Start SAAR Request…<\/button>\}/);
  // Cancel Request is in the request panel, which only Full Access (with the launcher) gets.
  assert.match(
    component,
    /const panes=canWrite&&!!send,selected=panes\?requests\.find\(item=>item\.id===selectedId\):undefined;/
  );
  assert.match(component, /\{panes&&send&&<div className="saar-panel" ref=\{panelArea\}>/);
  assert.match(
    readSource(new URL('../app/components/SaarRequestPanel.tsx', import.meta.url), 'utf8'),
    /\{open&&<div className="saar-panel-section">\{cancelling===undefined\?<button ref=\{cancelOpener\}/
  );
  assert.match(
    page,
    /async function saveSaarRequests\(systemId:string,requests:SaarRequest\[\],audit:string,deferred\?:string\[\],patch\?:SaarUserPatch\)\{[\s\S]*?await writeSystemManifest\(root,systemId,nextSystems,patched\.users\);(?:\/\/[^\n]*\n)?latestUsers\.current=patched\.users;setSystems\(nextSystems\);[\s\S]*?const lines=\[audit,\.\.\.\(patch\?\.auditAfter\?\[patch\.auditAfter\]:\[\]\)\];if\(deferred\)deferred\.push\(\.\.\.lines\);else for\(const line of lines\)warnAuditFailure\(await appendAudit\(line,systemId\)\)/
  );
});

test('a full system drops the requests that ended longest ago, never one still open', () => {
  const day = (n: number) => new Date(Date.UTC(2026, 0, 1) + n * 86_400_000).toISOString();
  const requests = Array.from({length: saarRequestLimit}, (_, index) => {
    const request = createSaarRequest(input, {...context, id: `saar-${index}`, now: day(0)});
    return index < 3
      ? cancelSaarRequest(request, {now: day(10 - index), actor: context.actor, reason: 'Duplicate'})
      : request;
  });
  assert.deepEqual(withinSaarRequestLimit(requests), {requests, removed: 0}, 'a list within the limit is kept whole');
  const added = [
    ...requests,
    createSaarRequest(input, {...context, id: 'saar-new'}),
    createSaarRequest(input, {...context, id: 'saar-new-2'})
  ];
  const kept = withinSaarRequestLimit(added);
  assert.equal(kept.removed, 2);
  assert.equal(kept.requests.length, saarRequestLimit);
  assert.deepEqual(
    added.filter(request => !kept.requests.includes(request)).map(request => request.id),
    ['saar-1', 'saar-2'],
    'the two that ended first go'
  );
  assert.ok(decodeSaarRequests(kept.requests), 'the kept list still decodes');
  const allOpen = Array.from({length: saarRequestLimit + 1}, (_, index) =>
    createSaarRequest(input, {...context, id: `open-${index}`})
  );
  assert.throws(() => withinSaarRequestLimit(allOpen), /already has 2,000 open SAAR requests/);
});

test('a stored copy keeps its size, and an invalid size is refused', () => {
  const request = {
    ...createSaarRequest(input, context),
    copies: [
      {
        filename: '01.pdf',
        sha256: 'a'.repeat(64),
        received: context.now,
        receivedBy: context.actor,
        signedStages: [],
        size: 1_234_567
      }
    ]
  };
  const decoded = decodeSaarRequests([request]);
  assert.equal(decoded && elementAt(elementAt(decoded, 0).copies, 0).size, 1_234_567);
  const withoutSize = {
    filename: '01.pdf',
    sha256: 'a'.repeat(64),
    received: context.now,
    receivedBy: context.actor,
    signedStages: []
  };
  const decodedWithoutSize = decodeSaarRequests([{...request, copies: [withoutSize]}]);
  // A decoder that refuses the old copy returns undefined, so check it loaded before checking the size.
  assert.ok(decodedWithoutSize, 'older copies without a size still load');
  const oldCopy = elementAt(elementAt(decodedWithoutSize, 0).copies, 0);
  assert.equal(oldCopy.filename, '01.pdf', 'the older copy is kept');
  assert.equal(oldCopy.size, undefined, 'the older copy has no size');
  for (const size of [0, -1, 1.5, '12', 26 * 1024 * 1024])
    assert.equal(
      decodeSaarRequests([{...request, copies: [{...request.copies[0], size}]}]),
      undefined,
      `size ${String(size)} is refused`
    );
});
