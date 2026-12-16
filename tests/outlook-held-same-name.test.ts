import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {
  decodeOutlookHeldList,
  outlookHeldReasons,
  type OutlookHeldItem
} from '../app/infrastructure/outlook-intake-contract.ts';
import {
  outlookHeldActions,
  outlookHeldBuildsFilename,
  outlookHeldCopyForReview,
  outlookHeldCorrection,
  outlookHeldDraft,
  outlookHeldFixStatus,
  outlookHeldReasonLabel
} from '../app/application/outlook-intake.ts';

const hold = readSource(new URL('../portable-launcher/OutlookIntakeHold.cs', import.meta.url), 'utf8'),
  intake = readSource(new URL('../portable-launcher/OutlookIntake.cs', import.meta.url), 'utf8'),
  view = readSource(new URL('../app/components/OutlookNeedsAttention.tsx', import.meta.url), 'utf8'),
  guide = readSource(new URL('../app/user-guide/page.tsx', import.meta.url), 'utf8');

const item = (reason: OutlookHeldItem['reason'], extra: Partial<OutlookHeldItem> = {}): OutlookHeldItem => ({
  id: '0123456789abcdef0123456789abcdef',
  reason,
  detail: 'Needs attention.',
  filename: 'Shaw_Vivian_(GOV)_DTA_Training_01JAN2026.pdf',
  code: 'GOV',
  organization: 'GOV',
  sender: 'vivian.shaw@example.mil',
  receivedUtc: '2026-11-20T15:00:00.0000000Z',
  ...extra
});

test('the contract lists every reason the launcher holds an attachment for, each with a label', () => {
  const launcher = [...hold.matchAll(/OutlookHold[A-Za-z]+ = "([a-z-]+)"/g)].map(match => match[1]);
  assert.deepEqual([...launcher].sort(), [...outlookHeldReasons].sort());
  for (const reason of outlookHeldReasons) assert.ok(outlookHeldReasonLabel[reason], `${reason} has a label`);
  assert.equal(outlookHeldReasonLabel['same-name'], 'Same Name as Recorded Document');
  const list = decodeOutlookHeldList({held: [item('same-name')], organizations: ['GOV']});
  assert.equal(list.held[0]?.reason, 'same-name', 'a saved same-name hold decodes');
});

test('a same-name hold offers Correct, Copy for Review, and Dismiss', () => {
  assert.deepEqual(outlookHeldActions('same-name'), ['correct', 'copy-for-review', 'dismiss']);
  assert.deepEqual(outlookHeldActions('conflict'), ['retry', 'dismiss']);
  assert.deepEqual(outlookHeldActions('invalid'), ['dismiss']);
  assert.deepEqual(outlookHeldActions('filename'), ['correct', 'dismiss']);
  assert.equal(outlookHeldBuildsFilename('same-name'), true, 'Correct builds a new standard filename');
});

test('Copy for Review keeps the name and asks the launcher to override only a same-name hold', () => {
  const sameName = item('same-name');
  assert.deepEqual(JSON.parse(outlookHeldCopyForReview(sameName)), {
    id: sameName.id,
    organization: 'GOV',
    override: true
  });
  assert.throws(() => outlookHeldCopyForReview(item('filename')), /only for an attachment with the same name/);
  const people = [
    {
      id: 'u1',
      systemId: 's1',
      email: 'vivian.shaw@example.mil',
      last: 'Shaw',
      first: 'Vivian',
      organization: 'GOV',
      privilegedTypes: []
    }
  ];
  const draft = {...outlookHeldDraft(sameName, people, 's1', ['GOV']), date: '2026-01-02'};
  assert.deepEqual(JSON.parse(outlookHeldCorrection(sameName, draft, people)), {
    id: sameName.id,
    organization: 'GOV',
    filename: 'Shaw_Vivian_(GOV)_DTA_Training_02JAN2026.pdf',
    forUser: 'Shaw, Vivian'
  });
});

test('Needs Attention renders the actions it is given', () => {
  assert.match(view, /actions=outlookHeldActions\(item\.reason\)/);
  assert.match(view, /\{actions\.includes\('correct'\)&&!editing&&<button/);
  assert.match(
    view,
    /\{actions\.includes\('copy-for-review'\)&&!editing&&<button type="button" disabled=\{!!busy\} onClick=\{\(\)=>copyForReview\(item\)\}>Copy for Review<\/button>\}/
  );
  assert.match(
    view,
    /\{actions\.includes\('dismiss'\)&&<button type="button" disabled=\{!!busy\} onClick=\{\(\)=>dismiss\(item\)\}>/
  );
});

test('the launcher checks recorded names after the exact-hash match and before the intake write', () => {
  const recordedCheck = intake.indexOf('OutlookRecordedMatch(recorded.Value'),
    groupHold = intake.indexOf('A group email is accepted only'),
    sameName = intake.indexOf('OutlookRecordedSameName(recorded.Value'),
    write = intake.indexOf('AtomicWrite(destination, bytes)');
  assert.ok(recordedCheck > 0 && recordedCheck < groupHold, 'the exact-hash check still comes first');
  assert.ok(groupHold < sameName && sameName < write, 'existing holds keep priority, and nothing is written first');
  assert.match(hold, /OutlookRecordedSameName\(recordedIndex, check\.Sha256, check\.Corrected\)/);
  const handler = hold.slice(hold.indexOf('public string OutlookIntakeHeld('));
  assert.ok(
    handler.indexOf('OutlookHeldCheckRecordedName(') < handler.indexOf('lock (RootLock(systemId))'),
    'the recorded index is built before RootLock is taken'
  );
  assert.doesNotMatch(hold, /nameCheck\.Unreadable/, 'unreadable records mean no recorded name, as in Check Outlook');
  assert.match(hold, /string label = CleanLine\(match\.Label, 100\);/, 'a long label cannot cut off the instructions');
  assert.match(hold, /"OUTLOOK INTAKE COPIED DESPITE RECORDED NAME: "/);
  assert.match(hold, /"OUTLOOK INTAKE CORRECTED BY OPERATOR: "/, 'the existing correction audit line is kept');
});

test('a correction that lands on a recorded name reports the new same-name hold instead of nothing', () => {
  const moved = item('same-name', {filename: 'Shaw_Vivian_(GOV)_DTA_Training_01JAN2026.pdf'});
  assert.match(
    outlookHeldFixStatus(moved.id, {held: [moved], organizations: ['GOV']}),
    /^A recorded document is already named Shaw_Vivian_\(GOV\)_DTA_Training_01JAN2026\.pdf, so it was not copied\. It is now listed as Same Name as Recorded Document: choose Copy for Review/
  );
  assert.equal(
    outlookHeldFixStatus(moved.id, {
      held: [],
      organizations: ['GOV'],
      assigned: {filename: moved.filename, organization: 'GOV', sender: moved.sender, receivedUtc: moved.receivedUtc}
    }),
    'Copied Shaw_Vivian_(GOV)_DTA_Training_01JAN2026.pdf to the GOV folder. Run Daily Sync to review it.'
  );
  assert.equal(outlookHeldFixStatus(moved.id, {held: [], organizations: ['GOV']}), '');
  assert.match(hold, /held\["reason"\] = OutlookHoldSameName;/, 'the launcher turns the hold into a same-name hold');
});

test('the user guide explains the same-name hold and its fixes', () => {
  const text = guide.replace(/\s+/g, ' ');
  assert.match(text, /<b>Same Name as Recorded Document:<\/b>/);
  assert.match(text, /<b>Copy for Review<\/b> copies it under its own name/);
  assert.match(text, /and writes an audit line/);
  assert.match(text, /the recorded copy could not be read to compare them/);
  assert.match(text, /A different PDF with the same name as a recorded document is not treated as a duplicate/);
});
