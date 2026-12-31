import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {test} from 'node:test';
import {auditEntryLimit, auditEntryParts} from '../app/application/audit-entry.ts';
import {publishWarnings} from '../app/application/commit-preparation.ts';
import {withCommitTimes} from '../app/application/commit-times.ts';
import {commitWarningsAuditSuffix} from '../app/application/system-commit-service.ts';
import {decodePublishResponse} from '../app/infrastructure/portable-contracts.ts';
import {lastLogonFromAudit} from '../app/last-logon-utils.ts';

// The step times at the end of a foreground Commit's audit line. The launcher words them (PortableCommitTimesTests.cs);
// the page only takes the longest text that fits. Synthetic lines only.
const steps =
    'start 1.1, preparation 0.4, start-up checks 0.0, lock 0.0, records check 2.2, marker 0.0, moves 0.0, documents 22.5, receipts 54.6, sections 18.2, records 72.8, catalog 54.6, backup 54.6, audit 14.2, finish 0.5',
  full = `; COMMIT TIMES: total 295.7 s (${steps}); 13 small files 236.6 (write 48.1, 6 new 81.0, 7 replaced 94.5, read back 13.0, rest 0.0)`,
  short = '; COMMIT TIMES: total 295.7 s (records 72.8, rest 222.9)',
  total = '; COMMIT TIMES: total 295.7 s',
  texts = [full, short, total],
  line =
    'COMMIT LOCAL WORKSPACE: published 1 verified evidence files; moved 1 local copies to the organization Complete folder; published 0 reports and 0 error-report files; 0 publication warnings';

test('a Commit line takes the longest text that adds no entry and cuts nothing', () => {
  const room = auditEntryLimit - line.length;
  assert.equal(withCommitTimes(line, texts), line + (full.length <= room ? full : short));
  assert.equal(withCommitTimes('x'.repeat(auditEntryLimit - short.length), texts).slice(-short.length), short);
  assert.equal(withCommitTimes('x'.repeat(auditEntryLimit - short.length + 1), texts).slice(-total.length), total);
  const tight = 'x'.repeat(auditEntryLimit - total.length + 1);
  assert.equal(withCommitTimes(tight, texts), tight);
  assert.equal(withCommitTimes(line), line, 'an earlier launcher sends none');
  assert.equal(withCommitTimes(line, []), line);
});

test('a line that already needs more entries keeps its words and their number', () => {
  const words = `${line}; ${'a file kept for later | '.repeat(20)}end`,
    before = auditEntryParts(words),
    after = auditEntryParts(withCommitTimes(words, texts));
  assert.ok(before.length > 1);
  assert.equal(after.length, before.length);
  assert.deepEqual(after.slice(0, -1), before.slice(0, -1));
  assert.ok(after.at(-1)?.startsWith(before.at(-1) ?? 'none') && after.at(-1)?.includes('; COMMIT TIMES: total'));
  // The longest line the log keeps is shortened at its end, where the times would be lost.
  const cut = 'word '.repeat(4_000);
  assert.equal(withCommitTimes(cut, texts), cut);
});

test('the lines of a Commit at Log Off, idle and shutdown carry the times after their warnings', () => {
  assert.equal(commitWarningsAuditSuffix([], [], texts), full.length <= auditEntryLimit - 200 ? full : short);
  assert.equal(
    commitWarningsAuditSuffix([], ['a file'], [short]),
    `; 1 publication warnings; a file${short}`,
    'the words before the times stay'
  );
  assert.equal(commitWarningsAuditSuffix([], ['w'.repeat(300)], texts), `; 1 publication warnings; ${'w'.repeat(300)}`);
});

test('a folder change of a system with a long name stays one entry', () => {
  const page = readFileSync(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    [, before = '', after = ''] =
      /`(SYSTEM FOLDER CHANGE: pending changes to )\$\{leaving\.name\}([^`$]+)\$\{published\.auditSuffix\}`/.exec(
        page
      ) ?? [],
    counted = Number(/(\d+)\s*\+\s*leaving\.name\.length/.exec(page)?.[1]);
  assert.equal(counted, before.length + after.length, 'the page counts the words of its line');
  // The name field takes 200 characters.
  for (const length of [1, 60, 112, 113, 140, 200])
    for (const warnings of [[], ['a file']]) {
      const entry = before + 'n'.repeat(length) + after,
        words = entry + publishWarnings({saved: '', completionErrors: warnings}).auditSuffix,
        timed =
          entry +
          publishWarnings({saved: '', completionErrors: warnings, commitTimes: texts}, counted + length).auditSuffix;
      assert.equal(auditEntryParts(words).length, 1);
      assert.deepEqual(auditEntryParts(timed), [timed], `${length} characters`);
      assert.ok(timed.startsWith(words) && timed.includes('; COMMIT TIMES: total'));
    }
});

test('the times never refuse the answer of a Commit that is done', () => {
  const answer = {saved: '2026-12-30T00:00:00Z'};
  assert.deepEqual(decodePublishResponse({...answer, commitTimes: texts}).commitTimes, texts);
  for (const commitTimes of [undefined, null, 'text', [1], [], ['x'.repeat(501)], Array.from({length: 101}, () => 'x')])
    assert.ok(!('commitTimes' in decodePublishResponse({...answer, commitTimes})));
});

test('the words for files written side by side fit into the line in the same way', () => {
  const beside = `; COMMIT TIMES: total 233.0 s (documents 22.5, receipts 40.1, records 72.8, catalog 54.6, rest 43.0); side by side: receipts 54.6, sections 18.2; 13 small files 236.6 added up`,
    timed = withCommitTimes(line, [beside + 'x'.repeat(auditEntryLimit), beside]);
  assert.equal(timed, line + beside);
  assert.equal(auditEntryParts(timed).length, 1);
});

test('the times change nothing in what the logon notice counts', () => {
  const hash = 'a'.repeat(64),
    counted = (last: string) =>
      lastLogonFromAudit(
        ['FULL ACCESS SESSION START: synthetic', last].map((action, index) => ({
          version: 1 as const,
          sequence: index + 1,
          timestampUtc: `2026-12-30T00:00:0${index}.0000000Z`,
          actor: 'EXAMPLE\\operator',
          action,
          previousHash: hash,
          entryHash: hash
        }))
      );
  assert.deepEqual(counted(withCommitTimes(line, texts)), counted(line));
  assert.equal(counted(line).actionCount, 1);
});

test('the timing file touches no file and its two callers always switch it off', () => {
  const times = readFileSync(new URL('../portable-launcher/PortableCommitTimes.cs', import.meta.url), 'utf8'),
    job = readFileSync(new URL('../portable-launcher/PortableCommitJobAudit.cs', import.meta.url), 'utf8');
  assert.doesNotMatch(times, /\b(?:File|Directory|FileInfo|DirectoryInfo)\.|FileStream|Thread\.Sleep|AppendAudit\w*\(/);
  assert.match(times, /\[ThreadStatic\]\s*private static CommitTimes commitTimes;/);
  for (const source of [times, job]) {
    assert.equal(source.match(/commitTimes = times;\s*try/g)?.length, 1);
    assert.equal(source.match(/finally\s*\{\s*commitTimes = null;\s*\}/g)?.length, 1);
  }
});

// The runner's part, from its Start to the line, is run in RunCommitTimesRunner.
test('the routes give the start of the request to the Commit they start', () => {
  const program = readFileSync(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8'),
    tray = readFileSync(new URL('../portable-launcher/PortableCommitJobTray.cs', import.meta.url), 'utf8'),
    started = program.indexOf('long requestStart = System.Diagnostics.Stopwatch.GetTimestamp();');
  assert.ok(started >= 0 && started < program.indexOf('storage.OwnsLease(systemId, leaseSession)'));
  assert.match(program, /storage\.PublishForSession\(systemId, requestBody, leaseSession, requestStart\)/);
  assert.match(program, /StartCommitJob\(systemId, requestBody, leaseSession, target, requestStart\)/);
  assert.match(tray, /CommitJobs\.Start\([^;]*commitRequestStart: requestStart\s*\);/);
});
