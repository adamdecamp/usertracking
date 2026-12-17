import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {closeSaarRequest, saarCloseOutEvidence} from '../app/application/saar-closeout.ts';
import {saarRequestUser} from '../app/application/saar-ingest-link.ts';
import {
  applySaarUserPatch,
  cancelSaarRequestUser,
  endInProgress,
  inProgressDeleteRefusal,
  inProgressIdentityLocked,
  isAdoptedInProgressUser,
  linkStartedSaarRequest,
  saarCancelUser,
  saarRequestAdoption,
  saarStartIdentity,
  saarUserPatchProblem,
  withSaarUserPatch
} from '../app/application/saar-in-progress-lifecycle.ts';
import {initiallyApprovedCandidateIds} from '../app/application/sync-changed-evidence.ts';
import {
  cancelSaarRequest,
  createSaarRequest,
  decodeSaarRequests,
  type NewSaarRequest,
  type SaarRequest
} from '../app/domain/saar-requests.ts';
import type {Artifact, SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {isInProgressUser} from '../app/domain/user-account-status.ts';
import {newestSaarAccountState, shouldDisableUserFromSaarState} from '../app/workflow-utils.ts';

const actor = 'Synthetic Operator',
  started = '2026-12-01T15:00:00.000Z',
  completedAt = '2026-12-05T10:00:00.000Z',
  closedAt = '2026-12-06T00:00:00.000Z';
const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

const person = {
  last: 'Rivera',
  first: 'Ana',
  middle: '',
  organization: 'example org',
  email: 'ana.rivera@example.test',
  designation: 'CIV' as const
};
const input = (extra: Partial<NewSaarRequest> = {}): NewSaarRequest => ({
  person,
  accountType: 'Privileged',
  privilegedTypes: ['sdta', 'Admin'],
  justification: 'Lab access.',
  ...extra
});
const user = (id: string, extra: Partial<UserRecord> = {}): UserRecord => ({
  id,
  systemId: 'sys',
  organization: 'Example Org',
  affiliatedOrganizations: [],
  last: 'Okafor',
  first: 'Dan',
  middle: '',
  email: `${id}@example.test`,
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: [],
  changes: [],
  ...extra
});
const saar = (filename: string, storedAt: string): Artifact => ({
  kind: 'SAAR',
  filename,
  sha256: 'b'.repeat(64),
  path: `Organizations/Example Org/SAAR/${filename}`,
  storedAt,
  source: 'Manual Add'
});
const system = {id: 'sys', name: 'Lab System'} as SystemRecord;

/** A new person's request started the way every Start path starts it. */
function startNew(users: readonly UserRecord[] = [user('other')]) {
  const request = createSaarRequest(input(), {id: 'req-1', now: started, actor}),
    identity = saarStartIdentity(input(), users, 'sys');
  return {users, ...linkStartedSaarRequest(request, identity, users, 'sys', {userId: 'u-new', now: started, actor})};
}

test('Start creates the In Progress user and links it to the request in the same save', () => {
  const {request, patch, audit, message, users} = startNew();
  assert.equal(request.userId, 'u-new');
  assert.equal(request.person.organization, 'Example Org', 'the organization is spelled as its folder is');
  const created = patch?.create;
  assert.ok(created && isInProgressUser(created));
  assert.deepEqual(
    {
      organization: created.organization,
      email: created.email,
      roles: created.roles,
      privilegedTypes: created.privilegedTypes,
      artifacts: created.artifacts,
      disabled: created.disabled
    },
    {
      organization: 'Example Org',
      email: 'ana.rivera@example.test',
      roles: ['Privileged'],
      privilegedTypes: ['S-DTA', 'ADMIN'],
      artifacts: [],
      disabled: false
    }
  );
  assert.equal(audit, '; new person; In Progress user created');
  assert.equal(message, ' Ana Rivera was added as an In Progress user.');
  // One save carries the request and the record: both or neither.
  const saved = withSaarUserPatch({...system, saarRequests: [request]}, users, patch);
  assert.deepEqual(
    saved.users.map(item => item.id),
    ['other', 'u-new']
  );
  assert.deepEqual(decodeSaarRequests(saved.system.saarRequests), [request]);
  assert.equal(saarRequestUser(request, saved.users, 'sys')?.id, 'u-new', 'File Completed SAAR resolves the record');
});

test('every Start path saves the record with the request, and the page applies it to the latest records', () => {
  const list = read('../app/components/SaarRequests.tsx'),
    received = read('../app/application/saar-received.ts'),
    batch = read('../app/application/saar-batch-intake.ts'),
    page = read('../app/page.tsx');
  assert.match(list, /linked\.message\}`,\s*linked\.patch\)/, 'manual Start');
  assert.match(
    list,
    /await onSave\(\[\.\.\.requests,result\.request\],result\.audit,undefined,result\.patch\)/,
    'received'
  );
  assert.match(list, /users,systemId:system\.id,saves:batchSaves\}\)/, 'batch');
  assert.match(batch, /await apply\(updated,`[^`]*`,result\.patch\)/);
  assert.match(
    read('../app/application/saar-batch-audit.ts'),
    /return await run\(async\(requests,audit,patch\)=>\{await saves\.save\(requests,audit,lines,patch\);/,
    'a batch row saves its user change with it'
  );
  assert.match(
    received,
    /const identity:SaarStartIdentity=saarStartIdentity\(input,context\.users,context\.systemId\);[\s\S]*?const linked=linkStartedSaarRequest\([^)]*\),stored=await storeSaarCopy\(/,
    'the identity check runs before the copy is stored'
  );
  assert.match(
    page,
    /const patched=withSaarUserPatch\(updated,latestUsers\.current,patch\)[\s\S]*?await writeSystemManifest\(root,systemId,nextSystems,patched\.users\);(?:\/\/[^\n]*\n)?latestUsers\.current=patched\.users;setSystems\(nextSystems\);if\(patch\)setUsers\(current=>applySaarUserPatch\(current,patch\)\)/,
    'one local write; the next save in a batch builds on it before React renders; state follows'
  );
  assert.match(page, /useLayoutEffect\(\(\)=>\{latestUsers\.current=users\},\[users\]\)/);
});

test('a user change is applied to the latest records, so a SAAR filed meanwhile is kept', () => {
  const stale = user('u-1', {accountStatus: 'inProgress'}),
    latest = {...stale, artifacts: [saar('Okafor_Dan_(Example Org)_GEN_SAAR_05DEC2026.pdf', completedAt)]},
    next = applySaarUserPatch([latest], {update: {userId: 'u-1', apply: item => ({...item, middle: 'Q'})}});
  assert.equal(next[0]?.artifacts.length, 1);
  assert.equal(next[0]?.middle, 'Q');
  assert.match(saarUserPatchProblem([], {remove: 'u-1'}) ?? '', /no longer in this system/);
  assert.match(saarUserPatchProblem([stale], {create: stale}) ?? '', /already exists/);
  assert.deepEqual(applySaarUserPatch([stale], {create: stale}), [stale], 'applying twice does not add it twice');
});

test('the identity check at Start uses an Active user, offers a blank-email record, and refuses the rest', () => {
  const active = user('u-a', {last: 'Rivera', first: 'Ana', email: 'ana.rivera@example.test'});
  assert.deepEqual(saarStartIdentity(input(), [active], 'sys'), {kind: 'existing', user: active});
  assert.deepEqual(saarStartIdentity(input({userId: 'u-a'}), [active], 'sys'), {kind: 'existing', user: active});
  const blank = user('u-b', {last: 'Rivera', first: 'Ana', email: ''});
  assert.deepEqual(saarStartIdentity(input(), [blank], 'sys'), {kind: 'adopt', user: blank});
  assert.throws(
    () => saarStartIdentity(input(), [user('u-d', {last: 'Rivera', first: 'Ana', email: '', disabled: true})], 'sys'),
    /has a Disabled user record in this system\. A SAAR request cannot start for a Disabled user yet/
  );
  assert.throws(
    () => saarStartIdentity(input(), [{...active, disabled: true}], 'sys'),
    /has a Disabled user record/,
    'a Disabled record with the same email is refused too'
  );
  assert.throws(
    () => saarStartIdentity(input(), [{...active, accountStatus: 'inProgress'}], 'sys'),
    /already has an In Progress user record from an open SAAR request/
  );
  assert.throws(
    () => saarStartIdentity(input(), [{...active, email: 'ana.r@example.test'}], 'sys'),
    /already has an Active user record with the Official Email ana\.r@example\.test\. Choose that user under User Record/
  );
  assert.deepEqual(saarStartIdentity(input(), [{...active, systemId: 'other'}], 'sys'), {kind: 'new'});
  // The request and the record spell privileged types the same way.
  assert.deepEqual(createSaarRequest(input(), {id: 'req-n', now: started, actor}).privilegedTypes, ['S-DTA', 'ADMIN']);
  assert.throws(
    () => createSaarRequest(input({privilegedTypes: ['_']}), {id: 'req-n', now: started, actor}),
    /Choose at least one privileged account type/
  );
  // "Use this record" gives the record the request's email and makes it In Progress.
  const request = createSaarRequest(input(), {id: 'req-2', now: started, actor}),
    linked = linkStartedSaarRequest(request, {kind: 'adopt', user: blank}, [blank], 'sys', {
      userId: 'unused',
      now: started,
      actor
    }),
    [adopted] = applySaarUserPatch([blank], linked.patch!);
  assert.equal(linked.request.userId, 'u-b');
  assert.equal(adopted?.email, 'ana.rivera@example.test');
  assert.ok(adopted && isInProgressUser(adopted));
  assert.equal(adopted?.changes?.at(-1)?.action, 'In Progress user linked');
});

test('open new-person requests from before get a one-time Create In Progress User or Use This Record', () => {
  const legacy = createSaarRequest(input(), {id: 'req-old', now: started, actor}),
    label = (users: UserRecord[]) => {
      const adoption = saarRequestAdoption(legacy, users, 'sys');
      return adoption && 'label' in adoption ? adoption.label : undefined;
    };
  assert.equal(label([]), 'Create In Progress User');
  assert.equal(label([user('u-b', {last: 'Rivera', first: 'Ana', email: ''})]), 'Use This Record');
  assert.equal(
    saarRequestAdoption(legacy, [user('u-a', {email: 'ana.rivera@example.test'})], 'sys'),
    undefined,
    'an Active user with the email already takes the request'
  );
  assert.match(
    (
      saarRequestAdoption(legacy, [user('u-d', {last: 'Rivera', first: 'Ana', disabled: true})], 'sys') as {
        problem: string;
      }
    ).problem,
    /Disabled user record/
  );
  assert.equal(saarRequestAdoption({...legacy, userId: 'u-x'}, [], 'sys'), undefined);
  const list = read('../app/components/SaarRequests.tsx');
  // The request panel offers it while the request has no user record.
  assert.match(
    read('../app/components/SaarRequestPanel.tsx'),
    /onClick=\{\(\)=>onAdopt\(adoption\.identity\)\}>\{adoption\.label\}<\/button>/
  );
  assert.match(
    list,
    /adoption=\{saarRequestUser\(selected,users,system\.id\)\?undefined:saarRequestAdoption\(selected,users,system\.id\)\} ?onAdopt=\{identity=>void adopt\(selected,identity\)\}/
  );
  assert.match(list, /`SAAR REQUEST IN PROGRESS USER: \$\{saarRequestLabel\(request\)\}/);
});

test('Close Out flips the In Progress record to Active in the same save and starts its history', () => {
  const {request, patch} = startNew([]),
    users = applySaarUserPatch([], patch!).map(item =>
      item.id === 'u-new'
        ? {...item, artifacts: [saar('Rivera_Ana_(Example Org)_PRIV_SAAR_05DEC2026.pdf', '2026-12-05T12:00:00.000Z')]}
        : item
    ),
    complete: SaarRequest = {
      ...request,
      stage: 'complete',
      stageSince: completedAt,
      copies: [
        {
          filename: '02.pdf',
          sha256: 'a'.repeat(64),
          received: completedAt,
          receivedBy: actor,
          signedStages: ['requester', 'supervisor', 'informationOwner', 'isso', 'accountCreated']
        }
      ]
    };
  const evidence = saarCloseOutEvidence(complete, users, 'sys')!,
    result = closeSaarRequest(complete, evidence, {now: closedAt, actor});
  assert.ok(result.patch, 'the record change rides with the closed request');
  const [active] = applySaarUserPatch(users, result.patch);
  assert.equal(active?.accountStatus, undefined);
  assert.equal(active?.disabled, false);
  assert.ok(active && !isInProgressUser(active));
  assert.equal(active?.changes?.at(-1)?.action, 'Account created (SAAR request closed)');
  assert.equal(active?.complianceLog?.length, 1, 'compliance history starts at Close Out');
  assert.match(result.audit, /; user Rivera, Ana; In Progress user now Active; /);
  assert.match(result.message, / Ana Rivera is now Active\.$/);
  // An Active user's request closes as before, with no user change.
  const existing = closeSaarRequest(
    complete,
    {...evidence, user: {...evidence.user, accountStatus: undefined}},
    {now: closedAt, actor}
  );
  assert.equal(existing.patch, undefined);
  assert.match(read('../app/components/SaarRequests.tsx'), /result\.message,\s*result\.patch\)/);
});

test('cancel removes an empty record, or keeps it as Disabled, deletes it, or starts a new request', () => {
  const {request, patch} = startNew([]),
    users = applySaarUserPatch([], patch!),
    cancelled = cancelSaarRequest(request, {now: closedAt, actor, reason: 'Left the program'}),
    context = {now: closedAt, actor, newRequestId: 'req-new'};
  const empty = cancelSaarRequestUser([request], cancelled, saarCancelUser(request, users, 'sys')!, 'disable', context);
  assert.deepEqual(empty.patch, {remove: 'u-new'});
  assert.equal(empty.message, ' The In Progress user record held no documents and was removed.');

  const withFiles = users.map(item => ({...item, artifacts: [saar('Rivera_Ana_(Example Org)_Cyber.pdf', started)]})),
    target = saarCancelUser(request, withFiles, 'sys')!;
  assert.equal(target.documents, 1);

  const disabled = cancelSaarRequestUser([request], cancelled, target, 'disable', context),
    [kept] = applySaarUserPatch(withFiles, disabled.patch!);
  assert.equal(kept?.disabled, true);
  assert.equal(kept?.accountStatus, undefined, 'the disable path clears In Progress');
  assert.equal(kept?.changes?.at(-1)?.action, 'Disable User', 'the action the normal disable path records');
  assert.deepEqual(
    disabled.patch?.moves?.map(move => [move.work, move.userId]),
    [['archive-user', 'u-new']]
  );
  assert.equal(
    disabled.message,
    " Ana Rivera's user record is kept as Disabled. Its 1 document move to the organization Archive at the next Commit."
  );

  const deleted = cancelSaarRequestUser([request], cancelled, target, 'delete', context);
  assert.equal(deleted.patch?.remove, 'u-new');
  assert.deepEqual(
    deleted.patch?.moves?.map(move => move.work),
    ['archive-deleted-user']
  );
  assert.match(
    deleted.patch?.auditBefore ?? '',
    /^DELETE USER REQUEST: Rivera, Ana; .*justification SAAR request cancelled: Left the program$/
  );
  assert.match(deleted.patch?.auditAfter ?? '', /^DELETE USER COMPLETE: Rivera, Ana; /);

  const restarted = cancelSaarRequestUser([request], cancelled, target, 'restart', context);
  assert.equal(restarted.patch, undefined, 'the record stays In Progress');
  assert.deepEqual(
    restarted.requests.map(item => [item.id, item.status, item.userId]),
    [
      ['req-1', 'cancelled', 'u-new'],
      ['req-new', 'open', 'u-new']
    ]
  );
  assert.deepEqual(decodeSaarRequests(restarted.requests), restarted.requests);
  assert.equal(saarCancelUser({...request, userId: 'missing'}, users, 'sys'), undefined);
});

test('cancelling the request of an adopted record returns it to Active and never removes, disables or deletes it', () => {
  const blank = user('u-b', {last: 'Rivera', first: 'Ana', email: '', roles: ['General']}),
    request = createSaarRequest(input(), {id: 'req-2', now: started, actor}),
    linked = linkStartedSaarRequest(request, {kind: 'adopt', user: blank}, [blank], 'sys', {
      userId: 'unused',
      now: started,
      actor
    }),
    users = applySaarUserPatch([blank], linked.patch!),
    cancelled = cancelSaarRequest(linked.request, {now: closedAt, actor, reason: 'Wrong person'}),
    context = {now: closedAt, actor, newRequestId: 'req-new'};
  assert.ok(isAdoptedInProgressUser(users[0]!));
  for (const documents of [0, 2]) {
    const withDocs = users.map(item => ({
        ...item,
        artifacts: Array.from({length: documents}, (_, index) =>
          saar(`Rivera_Ana_(Example Org)_Doc${index}.pdf`, started)
        )
      })),
      target = saarCancelUser(linked.request, withDocs, 'sys')!;
    assert.equal(target.adopted, true);
    assert.equal(target.documents, documents);
    for (const choice of ['disable', 'delete', 'restart'] as const) {
      const result = cancelSaarRequestUser([linked.request], cancelled, target, choice, context);
      assert.equal(result.patch?.remove, undefined, `${documents} documents, ${choice}: not removed`);
      assert.equal(result.patch?.moves, undefined, 'nothing is queued for Archive');
      assert.equal(result.patch?.auditBefore, undefined, 'no deletion');
      assert.deepEqual(
        result.requests.map(item => item.id),
        ['req-2'],
        'no new request'
      );
      const [back] = applySaarUserPatch(withDocs, result.patch!);
      assert.equal(back?.disabled, false);
      assert.equal(back?.accountStatus, undefined, 'Active again');
      assert.equal(back?.email, '', 'the blank Official Email it had before the link');
      assert.equal(back?.artifacts.length, documents, 'its documents stay');
      assert.deepEqual(back?.roles, ['General']);
      assert.equal(back?.changes?.at(-1)?.action, 'Returned to Active');
      assert.equal(
        back?.changes?.at(-1)?.description,
        'SAAR request cancelled: Wrong person; the record existed before the request, so it is Active again and its Official Email is blank again, as before the request.'
      );
      assert.equal(result.audit, '; the user record existed before the request and is Active again');
      assert.equal(result.message, " Ana Rivera's user record existed before the request and is Active again.");
    }
  }
  // Close Out does not say an adopted record was created.
  const closed = endInProgress(users[0]!, {now: closedAt, actor, filename: 'Rivera_Ana_SAAR.pdf'});
  assert.equal(closed.changes?.at(-1)?.action, 'SAAR request closed');
  assert.match(
    closed.changes?.at(-1)?.description ?? '',
    /The record, which existed before the request, is Active again\.$/
  );
  // A record the request created is not adopted.
  assert.equal(isAdoptedInProgressUser(applySaarUserPatch([], startNew([]).patch!)[0]!), false);
  const modal = read('../app/components/UserModal.tsx');
  // The request panel holds Cancel Request.
  assert.match(
    read('../app/components/SaarRequestPanel.tsx'),
    /cancelUser\.adopted\?<p className="hint">The user record existed before this request and returns to Active\.<\/p>:cancelUser\.documents\?/
  );
  assert.match(
    modal,
    /isAdoptedInProgressUser\(user\)\?'This record existed before the request, so cancelling the request returns it to Active\.'/
  );
});

test('Keep as Disabled drops a waiting restore and a notification entry, as the normal disable path does', () => {
  const {request, patch} = startNew([]),
    withFiles = applySaarUserPatch([], patch!).map(item => ({
      ...item,
      artifacts: [saar('Rivera_Ana_(Example Org)_Cyber.pdf', started)],
      changes: [
        ...(item.changes ?? []),
        {
          timestamp: started,
          actor,
          action: 'Paperwork Notification Draft Prepared',
          description: 'Prepared.',
          rolesBefore: [],
          rolesAfter: [],
          files: []
        }
      ]
    })),
    cancelled = cancelSaarRequest(request, {now: closedAt, actor, reason: 'Left the program'}),
    result = cancelSaarRequestUser([request], cancelled, saarCancelUser(request, withFiles, 'sys')!, 'disable', {
      now: closedAt,
      actor,
      newRequestId: 'req-new'
    }),
    waiting: SystemRecord = {
      ...system,
      pendingEvidenceMoves: [
        {
          id: 'm-1',
          work: 'restore-saar',
          userId: 'u-new',
          userLabel: 'Rivera, Ana',
          requestedAt: started,
          requestedBy: actor
        }
      ]
    },
    saved = withSaarUserPatch(waiting, withFiles, result.patch);
  assert.deepEqual(
    saved.system.pendingEvidenceMoves?.map(move => move.work),
    ['archive-user']
  );
  const kept = saved.users[0];
  assert.equal(kept?.changes?.at(-1)?.action, 'Disable User');
  assert.equal(
    kept?.changes?.some(item => item.action === 'Paperwork Notification Draft Prepared'),
    false
  );
});

test('cancelling with Delete the user record asks the Delete User confirmation first', () => {
  const list = read('../app/components/SaarRequests.tsx');
  assert.match(
    list,
    /if\(target&&!target\.adopted&&target\.documents&&choice==='delete'&&!\(await requestConfirmation\(\{title:`Delete \$\{target\.user\.last\}, \$\{target\.user\.first\}\?`,[\s\S]*?Reversal requires restoration from a verified backup\.[\s\S]*?confirmLabel:'Delete User',danger:true\}\)\)\)return false;const withUser=/
  );
});

test('Use This Record and Start shows only while the draft still names the offered record', () => {
  const list = read('../app/components/SaarRequests.tsx');
  assert.match(
    list,
    /const offerStands=\(\(\)=>\{if\(!adoptOffer\|\|!candidate\)return false;try\{const identity=saarStartIdentity\(candidate,users,system\.id\);return identity\.kind==='adopt'&&identity\.user\.id===adoptOffer\}/
  );
  assert.match(list, /offerStands\?'Use This Record and Start':'Start Request'/);
  assert.doesNotMatch(list, /adoptOffer\?'Use This Record and Start'/);
});

test('every disable path clears In Progress, and a DISABLED SAAR never disables an In Progress user', () => {
  const disabledState = newestSaarAccountState(['Rivera_Ana_(Example Org)_GEN_SAAR_DISABLED_05DEC2026.pdf']);
  assert.equal(disabledState?.disabled, true);
  assert.equal(shouldDisableUserFromSaarState({disabled: false}, disabledState), true);
  assert.equal(shouldDisableUserFromSaarState({disabled: false, accountStatus: 'inProgress'}, disabledState), false);
  const page = read('../app/page.tsx'),
    modal = read('../app/components/UserModal.tsx');
  assert.match(page, /!shouldDisableUserFromSaarState\(user,state\)/);
  assert.match(page, /return\{\.\.\.disableUserPatch\(user\),changes:/);
  assert.match(modal, /edited\.disabled\?disableUserPatch\(edited\):edited/);
  // No other code writes `disabled: true` on a record.
  for (const file of [
    '../app/page.tsx',
    '../app/components/UserModal.tsx',
    '../app/application/pending-evidence-commit.ts'
  ])
    assert.doesNotMatch(read(file), /disabled:true[,}]/, file);
});

test('while the request is open the name, organization and email are locked and Delete is blocked', () => {
  const inProgress = user('u-1', {accountStatus: 'inProgress'}),
    open = {...createSaarRequest(input(), {id: 'req-1', now: started, actor}), userId: 'u-1'};
  assert.match(inProgressDeleteRefusal(inProgress, [open]) ?? '', /cancel that request in SAAR Requests/);
  assert.equal(inProgressDeleteRefusal(user('u-1'), [open]), undefined);
  assert.equal(inProgressDeleteRefusal(inProgress, [{...open, status: 'closed'}]), undefined);
  const page = read('../app/page.tsx'),
    modal = read('../app/components/UserModal.tsx');
  assert.match(page, /if\(refusal\)throw new Error\(refusal\)/);
  assert.match(
    page,
    /if\(isInProgressUser\(previous\)&&\(identityChanged\|\|previous\.middle!==middle\|\|previous\.email!==emailResult\.email\)\)throw new InputError\(inProgressIdentityLocked\)/
  );
  assert.match(modal, /disabled=\{saving\|\|isInProgressUser\(user\)\} onClick=\{toggleDelete\}/);
  assert.equal(modal.match(/disabled=\{draft\.disabled\|\|inProgress\}/g)?.length, 3, 'last, first and organization');
  assert.match(modal, /\{inProgress&&<p className="hint span2">\{inProgressIdentityLocked\}<\/p>\}/);
  assert.match(inProgressIdentityLocked, /locked while the account is In Progress/);
});

test("Sync starts an In Progress user's SAAR rows unchecked; their other documents stay checked", () => {
  const rows = [
    {id: 'saar', userId: 'u-ip', kind: 'SAAR'},
    {id: 'cyber', userId: 'u-ip', kind: 'DoD Cyber Cert'},
    {id: 'other', userId: 'u-active', kind: 'SAAR'}
  ];
  assert.deepEqual(initiallyApprovedCandidateIds(rows, new Set(), new Set(['u-ip'])), ['cyber', 'other']);
  assert.deepEqual(initiallyApprovedCandidateIds(rows, new Set()), ['saar', 'cyber', 'other']);
  assert.match(read('../app/components/SyncReview.tsx'), /\{inProgressSaarCandidate\(candidate,inProgressUserIds\)&&/);
});

test('File Completed SAAR opens the In Progress user record, not Add User', () => {
  const {request, patch} = startNew([]),
    users = applySaarUserPatch([], patch!),
    list = read('../app/components/SaarRequests.tsx'),
    page = read('../app/page.tsx');
  assert.equal(saarRequestUser(request, users, 'sys')?.id, 'u-new');
  assert.match(list, /onFileCompletedSaar\(request\.id,saarRequestUser\(request,users,system\.id\)\?\.id,/);
  assert.match(page, /if\(target\)\{setActiveUser\(target\);setModal\('user'\)\}else setModal\('add'\)/);
});
