import assert from 'node:assert/strict';
import test from 'node:test';
import {accountCreationBatches, accountCreationFollowUps} from '../app/application/saar-batch-send.ts';
import {saarNextStep, type SaarNextStepContext} from '../app/application/saar-next-step.ts';
import {createSaarRequest, type SaarRequest} from '../app/domain/saar-requests.ts';
import type {SaarStageKey} from '../app/domain/saar-stages.ts';
import {readSource} from './support/read-source.ts';

// SAAR Requests in two panes: the list, and the selected request (or the overview) beside it. Each request offers one
// next step; account creation goes through the batch holding the request.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  component = (name: string) => read(`../app/components/${name}`),
  list = component('SaarRequests.tsx'),
  panel = component('SaarRequestPanel.tsx'),
  drafts = component('SaarAccountCreationDrafts.tsx'),
  hook = component('useSaarAccountCreation.ts'),
  css = read('../app/globals.css').replace(/\/\*[\s\S]*?\*\//g, '');

const day = (n: number) => new Date(Date.UTC(2026, 11, 1) + n * 86_400_000).toISOString();
let ids = 0;
function request(stage: SaarRequest['stage'], change: Partial<SaarRequest> = {}): SaarRequest {
  const base = createSaarRequest(
    {
      person: {
        last: 'Okafor',
        first: 'Ada',
        middle: '',
        organization: 'Example Org',
        email: `ada${ids}@example.test`,
        designation: 'CIV'
      },
      accountType: 'General',
      privilegedTypes: [],
      justification: 'Synthetic test.'
    },
    {id: `r${ids++}`, now: day(0), actor: 'Synthetic Operator'}
  );
  return {...base, stage, stageSince: day(0), ...change};
}
const copy = (signedStages: SaarStageKey[] = []) => ({
  filename: '1.pdf',
  sha256: 'a'.repeat(64),
  received: day(0),
  receivedBy: 'Synthetic Operator',
  signedStages,
  size: 1000
});
const draftFor = (stage: SaarStageKey, at = day(1)) => ({
  stage,
  to: 'signer@example.test',
  at,
  by: 'Synthetic Operator'
});
const context = (change: Partial<SaarNextStepContext> = {}): SaarNextStepContext => ({
  filed: false,
  completedCopy: false,
  userRecord: false,
  batches: [],
  followUps: [],
  now: new Date(day(2)),
  ...change
});

test('a request still collecting signatures: email first, then the signed copy, then a follow-up when due', () => {
  assert.deepEqual(saarNextStep(request('supervisor'), context()), {
    kind: 'draft',
    stage: 'supervisor',
    followUp: false
  });
  // A request nobody has emailed is not due a follow-up, however long it has waited.
  assert.deepEqual(saarNextStep(request('supervisor'), context({now: new Date(day(30))})), {
    kind: 'draft',
    stage: 'supervisor',
    followUp: false
  });
  const emailed = request('supervisor', {drafts: [draftFor('supervisor')]});
  assert.deepEqual(saarNextStep(emailed, context()), {kind: 'addCopy', followUpStage: 'supervisor'});
  assert.deepEqual(saarNextStep(emailed, context({now: new Date(day(4))})), {
    kind: 'draft',
    stage: 'supervisor',
    followUp: true
  });
  // An email for an earlier stage does not count for the stage the request waits on now.
  const moved = request('isso', {stageSince: day(2), drafts: [draftFor('supervisor')]});
  assert.deepEqual(saarNextStep(moved, context({now: new Date(day(3))})), {
    kind: 'draft',
    stage: 'isso',
    followUp: false
  });
});

test('Part IV drafts the batch holding the request, or the request alone when it is in no batch', () => {
  const ready = request('accountCreated', {copies: [copy(['requester', 'supervisor', 'isso', 'securityManager'])]}),
    other = request('accountCreated', {copies: [copy(['requester'])]}),
    batches = accountCreationBatches([ready, other], [], 'System Org');
  assert.equal(batches.length, 1);
  const step = saarNextStep(ready, context({batches}));
  assert.equal(step.kind, 'accountCreationBatch');
  assert.ok(step.kind === 'accountCreationBatch' && !step.followUp && step.batch.requests.length === 2);
  // No stored copy, so no batch: the request's own draft is the next step.
  assert.deepEqual(saarNextStep(request('accountCreated'), context({batches})), {
    kind: 'draft',
    stage: 'accountCreated',
    followUp: false
  });
  const sent = {...ready, drafts: [draftFor('accountCreated')]};
  assert.deepEqual(saarNextStep(sent, context({batches})), {kind: 'addCopy'}, 'emailed, not due: no draft button');
  const now = new Date(day(5)),
    followUps = accountCreationFollowUps([sent], now, 'System Org'),
    due = saarNextStep(sent, context({batches, followUps, now}));
  assert.ok(due.kind === 'accountCreationBatch' && due.followUp && due.batch.requests[0]?.id === sent.id);
  assert.deepEqual(
    saarNextStep({...sent, copies: []}, context({now})),
    {kind: 'draft', stage: 'accountCreated', followUp: true},
    'due with no copy to attach: the request is followed up alone'
  );
});

test('a complete request is closed out once filed, filed when it has its completed copy, and ended ones have no step', () => {
  const complete = request('complete', {copies: [copy(['accountCreated'])]});
  assert.deepEqual(saarNextStep(complete, context({filed: true, completedCopy: true, userRecord: true})), {
    kind: 'closeOut'
  });
  assert.deepEqual(saarNextStep(complete, context({completedCopy: true, userRecord: true})), {
    kind: 'file',
    userRecord: true
  });
  assert.deepEqual(saarNextStep(complete, context({completedCopy: true})), {kind: 'file', userRecord: false});
  assert.deepEqual(saarNextStep(complete, context()), {kind: 'noCompletedCopy'});
  for (const status of ['closed', 'cancelled'] as const)
    assert.deepEqual(saarNextStep({...complete, status}, context({filed: true})), {kind: 'ended'});
});

test('the list has three columns, selects a request by its name, and has no other buttons or routing rows', () => {
  assert.match(
    list,
    /<thead><tr><th scope="col">Person<\/th><th scope="col">\{panes\?'Waiting On':'Status'\}<\/th><th scope="col">Days at Stage<\/th><\/tr><\/thead>/
  );
  assert.match(
    list,
    /\{panes\?<button type="button" className="link-button" data-request-id=\{request\.id\} aria-current=\{request\.id===selected\?\.id\?'true':undefined\} onClick=\{\(\)=>select\(request\.id\)\}>\{saarPersonName\(request\)\}<\/button>:\(?saarPersonName\(request\)\)?\}/
  );
  // The email stays under the name for Full Access, so a request can still be found by the email on a signed PDF.
  assert.match(
    list,
    /<small>\{request\.person\.organization\}\{panes\?` · \$\{request\.person\.email\}`:''\}<\/small>/
  );
  // An ended request waits on nobody: under Waiting On it shows Closed or Cancelled with the date, as the panel does.
  assert.match(
    list,
    /<td>\{waitingOn\(request\)\}\{panes&&request\.status!=='open'&&request\.ended\?` \$\{new Date\(request\.ended\)\.toLocaleDateString\(\)\}`:''\}<\/td>/
  );
  const table = list.slice(list.indexOf('<table className="saar-request-table">'), list.indexOf('</table>'));
  assert.equal((table.match(/<button/g) ?? []).length, 1, 'the Person button is the only one in the list');
  assert.doesNotMatch(list, /saar-request-route|SaarRequestActions|aria-pressed/);
  assert.doesNotMatch(css, /saar-request-route|saar-request-actions/);
  // Read-Only Access: no selection, no email, no cancel reason, no access or start details in the list.
  assert.doesNotMatch(table, /endReason|createdBy|privilegedTypes|designation|accountType/);
});

test('selecting a request moves the keyboard to its panel; Back to Overview returns it to the name', () => {
  // Choosing the request already shown only moves the keyboard: its typed fields stay unsaved and no focus is left
  // pending for a later render, in the middle of typing.
  assert.match(
    list,
    /const select=\(id:string\)=>\{if\(id===selectedId\)\{panelHeading\.current\?\.focus\(\);return\}showRequest\(id,\(\)=>panelHeading\.current\)\};/
  );
  assert.match(
    list,
    /useEffect\(\(\)=>\{const target=focusAfterRender\.current;if\(!target\)return;focusAfterRender\.current=undefined;target\(\)\?\.focus\(\)\}\);/
  );
  assert.match(
    panel,
    /<button type="button" onClick=\{onBack\}>Back to Overview<\/button><h3 ref=\{headingRef\} tabIndex=\{-1\}>/
  );
  assert.match(list, /button=>button\.dataset\.requestId===id\)\?\?overviewHeading\.current/);
  // A request that closes or is cancelled leaves the list unless ended requests are shown; the keyboard goes with it.
  assert.match(
    list,
    /if\(showEnded\)showRequest\(id,\(\)=>panelHeading\.current\);else showRequest\(undefined,\(\)=>overviewHeading\.current\)/
  );
  assert.match(list, /if\(saved\)leaveRequest\(request\.id\);return saved/);
  assert.match(list, /result\.message,result\.patch\)\)leaveRequest\(request\.id\)\}/);
  // Escape still closes the window, as everywhere else: there is no second meaning for it here.
  for (const source of [list, panel]) assert.doesNotMatch(source, /Escape/);
});

test('the overview: who requests wait on, the account creation drafts, and Check Filed SAARs', () => {
  assert.match(list, /<div className="saar-overview"><h3 ref=\{overviewHeading\} tabIndex=\{-1\}>Waiting On<\/h3>/);
  assert.match(list, /\{templates&&<SaarAccountCreationDrafts accountCreation=\{accountCreation\} /);
  assert.match(
    list,
    /<dt>Start from Signed SAARs<\/dt><dd>A signed SAAR that arrived with no request in RAPTOR\.<\/dd>/
  );
  assert.match(list, /<dt>Add Signed Copies<\/dt><dd>A copy a signer returned for an open request\.<\/dd>/);
  // The To typed for each draft lives above the overview and the panel, so both edit the same address.
  assert.match(list, /const accountCreation=useSaarAccountCreation\(\{requests,send,templates,/);
  assert.match(hook, /const\[to,setTo\]=useState<Record<string,string>>\(\{\}\);/);
  assert.doesNotMatch(drafts, /useState<Record/);
  assert.match(drafts, /value=\{toFor\(batch,followUp\)\}/);
  // Every button on the overview is secondary; the main button belongs to a selected request.
  assert.doesNotMatch(drafts, /className=\{followUp\?undefined:'primary'\}/);
});

test('the request panel: one next step, its To with the Organization contacts, and a different signature tucked away', () => {
  assert.match(
    panel,
    /`Goes in one email with: \$\{others\.join\('; '\)\}\. The To below is used for every SAAR in it\.`/
  );
  assert.match(
    panel,
    /value=\{address\}[^>]*onChange=\{event=>accountCreation\.setToFor\(batch,followUp,event\.target\.value\)\}/
  );
  // The To lives in the hook, so neither the overview's nor the panel's To counts as unsaved when its step goes.
  assert.match(
    panel,
    /<label data-ignore-unsaved><span>To<\/span><input type="email" aria-label=\{`\$\{followUp\?'Follow-up':'Account creator'\} email for \$\{label\}`\}/
  );
  assert.match(
    drafts,
    /<label data-ignore-unsaved><span>To<\/span><input type="email" aria-label=\{`\$\{followUp\?'Follow-up':'Account creator'\} email for \$\{target\}`\}/
  );
  // A Privileged request whose types were not read says Privileged, not "Privileged ()".
  assert.match(
    panel,
    /\{request\.accountType\}\{request\.privilegedTypes\.length\?` \(\$\{request\.privilegedTypes\.join\(', '\)\}\)`:''\} · Account created by /
  );
  assert.doesNotMatch(panel, /`Privileged \(\$\{/);
  assert.match(panel, /run\('batch',\(\)=>accountCreation\.prepare\(batch,followUp\)\)/);
  assert.match(
    panel,
    /`Draft Email to \$\{batch\.organization\} for Account Creation \(\$\{saars\(batch\.requests\.length\)\}\)`:`Draft Account Creation Email \(\$\{saars\(batch\.requests\.length\)\}\)`/
  );
  assert.match(panel, /<summary>Email a different signature…<\/summary>/);
  assert.match(
    panel,
    /case 'addCopy':return <>[\s\S]*?\{addCopyButton\(true\)\}\{next\.followUpStage&&draftButton\(next\.followUpStage,true,false\)\}/
  );
  assert.match(
    panel,
    /case 'draft':return <>[\s\S]*?\{draftButton\(next\.stage,next\.followUp,true\)\}\{addCopyButton\(false\)\}/
  );
  // History is one list in time order, with the time of day; each copy's button names its file.
  assert.match(panel, /\]\.sort\(\(left,right\)=>Date\.parse\(left\.at\)-Date\.parse\(right\.at\)\);/);
  assert.match(panel, /\{new Date\(item\.at\)\.toLocaleString\(\)\}: \{item\.text\}/);
  assert.match(panel, /\{item\.copy&&open&&<>/, 'a closed request’s copies may be gone, so they are not offered');
  // The Follow Up badge needs an email first, like the list's.
  assert.match(list, /followUpShown=\{followUpShown\(selected\)\}/);
  assert.doesNotMatch(panel, /saarFollowUpDue/);
});

test('Cancel Request asks inline with the effect, takes the keyboard to the reason, and hands it back', () => {
  assert.match(panel, /<p><b>Cancel this request\?<\/b><\/p><p className="hint" id="saar-cancel-effect">/);
  assert.match(
    panel,
    /useEffect\(\(\)=>\{if\(confirming\)cancelReason\.current\?\.focus\(\);else if\(wasConfirming\.current\)cancelOpener\.current\?\.focus\(\);/
  );
  assert.match(list, /const cancel=async\(request:SaarRequest,reason:string,choice:SaarCancelChoice\)=>\{/);
});

test('the start form and the batch review take the window’s place, and the keyboard follows them in and out', () => {
  assert.match(list, /formOpen=!!draft\|\|!!receivedBatch/);
  assert.match(list, /\{!formOpen&&<div className="directory-actions">/);
  assert.match(list, /\{canWrite&&!formOpen&&<div className=\{panes\?'saar-panes':undefined\}>/);
  assert.match(
    list,
    /if\(formOpen\)\{const form=startForm\.current\?\?batchForm\.current;form\?\.querySelector<HTMLElement>\('select, input, textarea'\)\?\.focus\(\);/
  );
  // A started request opens beside the list.
  assert.match(list, /closeDraft\(\);setSelectedId\(result\.request\.id\)\}/);
  assert.match(list, /\)\)\{closeDraft\(\);setSelectedId\(request\.id\)\}/);
});

test('the panes are drawn with the colour tokens, so dark mode follows', () => {
  assert.match(css, /\.saar-panes\{display:grid;grid-template-columns:minmax\(0,3fr\) minmax\(0,2fr\);/);
  const rules = css.match(/\.saar-(?:panes|panel|overview|history|other-signature|request-table)[^{]*\{[^}]*\}/g) ?? [];
  assert.ok(rules.length >= 6);
  for (const rule of rules) assert.doesNotMatch(rule, /#[0-9a-f]{3,8}\b/i, rule);
});

test('the User Guide says how the panes work', () => {
  const guide = read('../app/user-guide/page.tsx');
  assert.match(guide, /choose a person&apos;s name to open that request beside the list/);
  assert.match(guide, /<b>Back to Overview<\/b>/);
  assert.match(guide, /<b>Email a different signature<\/b>/);
  assert.match(guide, /Changing its <b>To<\/b> changes it for every SAAR in that\s+draft\./);
});

test('a follow-up starts with the last recipient for the stage, and the Person cell is not styled as a column header', () => {
  assert.ok(
    panel.includes(
      '(stage===request.stage?lastSaarDraftForStage(request)?.to:undefined)||suggestedSaarRecipient(request,stage,'
    )
  );
  const flat = css.replace(/\s+/g, '');
  assert.ok(
    flat.includes(
      '.saar-request-tabletbodyth{text-transform:none;letter-spacing:0;font-size:inherit;font-weight:normal;color:inherit;vertical-align:top}'
    )
  );
  assert.ok(flat.includes('.saar-request-tabletbodythsmall{color:var(--ink-muted)}'));
  assert.ok(flat.includes(".saar-panel.directory-actions>label>input[type='email']{flex:1;min-width:0}"));
});
