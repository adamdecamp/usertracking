import assert from 'node:assert/strict';
import test from 'node:test';
import {waitingAuditWords} from '../app/application/waiting-audit.ts';
import {decodeAuditViewResponse, type WaitingAuditLine} from '../app/infrastructure/launcher-response-decoders.ts';
import {readSource} from './support/read-source.ts';

// The Audit Log window's block for lines that wait on this computer (AddWaitingAudit, PortableWaitingAuditShown.cs).
// Synthetic data only.
const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  line = (action: string, actor = ''): WaitingAuditLine => ({
    timestampUtc: '2026-12-30T14:05:09.0000000Z',
    actor,
    action
  }),
  move = line('COMMIT FILE MOVES APPLIED: 3 (0 restored from the local copy)'),
  work = line('EDIT SYSTEM: Example System; owner changed (done 2026-12-30T14:05:09Z)', 'Doe, Jane (EXAMPLE\\jdoe)'),
  view = {
    healthy: true,
    entries: 0,
    files: 0,
    legacyFiles: 0,
    firstTimestamp: null,
    lastTimestamp: null,
    headHash: 'a'.repeat(64),
    recent: []
  };

test('the audit view keeps the waiting lines and their number', () => {
  const decoded = decodeAuditViewResponse({...view, waitingCount: 2, waiting: [work, move]});
  assert.equal(decoded.waitingCount, 2);
  assert.deepEqual(decoded.waiting, [work, move]);
  assert.equal(decodeAuditViewResponse({...view, waitingCount: -1, waiting: []}).waitingCount, -1);
  const older = decodeAuditViewResponse(view);
  assert.equal('waitingCount' in older || 'waiting' in older, false, 'an older launcher');
  for (const bad of [
    {waitingCount: -2, waiting: []},
    {waitingCount: '1', waiting: []},
    {waitingCount: 1},
    {waitingCount: 1, waiting: [{...move, action: 5}]},
    {waitingCount: 201, waiting: Array.from({length: 201}, () => move)}
  ])
    assert.throws(() => decodeAuditViewResponse({...view, ...bad}));
  assert.match(read('../portable-launcher/PortableWaitingAuditShown.cs'), /const int WaitingAuditShown = 200;/);
});

test('nothing is shown when no line waits, in browser mode, and with an older launcher', () => {
  assert.equal(waitingAuditWords({waitingCount: 0, waiting: []}), undefined);
  assert.equal(waitingAuditWords({}), undefined);
});

test('the words fit one line, several, and more than the launcher sends', () => {
  const one = waitingAuditWords({waitingCount: 1, waiting: [move]});
  assert.equal(one?.title, 'Waiting for Commit (1)');
  assert.equal(
    one?.note,
    'This line is kept protected on this computer and may not be in the audit log yet. The next Commit from this computer writes it there.'
  );
  assert.equal(one?.receipt, 'The receipt does not cover lines that are waiting for Commit.');
  assert.equal(one?.more, undefined);
  const three = waitingAuditWords({waitingCount: 3, waiting: [move, move, move]});
  assert.equal(
    three?.note,
    'These lines are kept protected on this computer and may not be in the audit log yet. The next Commit from this computer writes them there.'
  );
  const many = waitingAuditWords({waitingCount: 1250, waiting: Array.from({length: 200}, () => move)});
  assert.equal(many?.title, `Waiting for Commit (${(1250).toLocaleString()})`);
  assert.equal(many?.more, `Showing the newest 200 of ${(1250).toLocaleString()} waiting lines.`);
});

test('the time of the work is explained only when a line has one', () => {
  // AppendLeftWorkAudit after a start, AppendStartedWithWaitingAudit before a restore or reset.
  const told =
    / The time after “done” is when the work was done, in UTC\. Lines with that time can be written sooner: after the next start with Full Access, when nothing else waits for Commit, or just before a restore or reset replaces uncommitted changes\.$/;
  assert.match(waitingAuditWords({waitingCount: 2, waiting: [move, work]})?.note ?? '', told);
  assert.doesNotMatch(waitingAuditWords({waitingCount: 1, waiting: [move]})?.note ?? '', /done/);
  // The form the launcher gives it.
  const launcher = read('../portable-launcher/PortableWaitingAudit.cs');
  assert.match(launcher, /" \(done "/);
  assert.match(launcher, /"yyyy-MM-dd'T'HH:mm:ss'Z'"/);
});

test('a number the launcher could not read is not shown as none, nor as a failed log', () => {
  const unknown = waitingAuditWords({waitingCount: -1, waiting: []});
  assert.equal(unknown?.title, 'Waiting for Commit');
  assert.match(unknown?.note ?? '', /could not read whether audit lines are waiting/);
  assert.ok(unknown?.receipt);
  assert.equal(unknown?.more, undefined);
});

test('the window shows the block above the verified entries and names lines without an operator', () => {
  const panel = read('../app/components/OperationalPanels.tsx'),
    modal = panel.slice(panel.indexOf('export function AuditLogModal')),
    block = read('../app/components/WaitingAuditLines.tsx');
  const at = modal.indexOf('<WaitingAuditLines words={waiting} lines={view.waiting??[]}/>');
  assert.ok(at > 0 && at < modal.indexOf('view.recent.map('));
  assert.match(modal, /waiting&&` \$\{waiting\.receipt\}`/);
  assert.match(block, /line\.actor\|\|'Operator Added at Commit'/);
  // Every part of the block is drawn, and the list also for one line.
  assert.match(block, /<h3>\{words\.title\}<\/h3>/);
  assert.match(block, /<p className="hint">\{words\.note\}<\/p>/);
  assert.match(block, /\{lines\.length>0&&\(?<div className="audit-list">\{lines\.map\(/);
  assert.match(block, /Kept \{new Date\(line\.timestampUtc\)\.toLocaleString\(\)\}/);
  assert.match(block, /<p>\{line\.action\}<\/p>/);
  assert.match(block, /\{words\.more&&<p className="hint">\{words\.more\}<\/p>\}/);
});

test('the user guide says where the lines wait', () => {
  const guide = read('../app/user-guide/page.tsx').replace(/\s+/g, ' '),
    readme = read('../README.md');
  // The lines of a Commit's file moves are in the log when that Commit ends (PublishWorkspace, AuditCommitJob).
  for (const text of [guide, readme]) {
    assert.match(text, /written to the audit log at the end of that Commit/);
    assert.match(text, /If they cannot be written then, they wait (?:there )?for the next Commit from this computer/i);
  }
  assert.match(guide, /<b>Waiting for Commit<\/b>/);
  assert.match(guide, /The receipt does not cover lines that are waiting for Commit\./);
});
