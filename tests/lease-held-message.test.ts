import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {readPageSource} from './page-source.ts';

// A second operator choosing Full Access and mapping a folder that another operator has open is refused by the launcher.
// The message used to say only that "another operator holds the exclusive mapped-folder lease", with no next step.
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
// BG-5: the text comes from FullAccessRefusalText, which names a pending background Commit when its marker refused
// the lease, and otherwise returns this message.
const markerLease = readSource(
  new URL('../portable-launcher/PortableCommitJobMarkerLease.cs', import.meta.url),
  'utf8'
);
const markerNotice = readSource(
  new URL('../portable-launcher/PortableCommitJobMarkerNotice.cs', import.meta.url),
  'utf8'
);

test('a folder open in Full Access elsewhere is refused with a next step', () => {
  assert.match(
    program,
    /else if \(!storage\.MapForFullSession\(systemId, pending\.Path, leaseSession\)\) \{ await Respond\(stream, 409, "text\/plain; charset=utf-8", Encoding\.UTF8\.GetBytes\(storage\.FullAccessRefusalText\(systemId\)\)/
  );
  assert.match(
    markerLease,
    /internal const string FullAccessInUseMessage = "Another operator has this system open in Full Access\. To view it now, log off and sign in again with Read-Only Access; to make changes, wait until they log off\.";/
  );
  assert.match(markerNotice, /return FullAccessInUseMessage;/);
  assert.doesNotMatch(program, /holds the exclusive mapped-folder lease/);
});

test('Switch to Full Access while another operator has it stays in Read-Only with healthy storage and no error report', () => {
  const page = readPageSource(),
    start = page.indexOf('if(error instanceof SessionLeaseLostError){await downgradeLauncherSession()'),
    branch = page.slice(
      start,
      page.indexOf("const reported=await reportOperationalError('Switch to Full Access failed.'", start)
    );
  assert.ok(start >= 0);
  assert.match(
    branch,
    /setAccessMode\('read-only'\);lastActivity\.current=Date\.now\(\);setSessionState\('active'\);setSessionMessage\(''\);/,
    'the switch set the session to starting, so it must be made active again or the header buttons stay disabled'
  );
  assert.match(branch, /updateHealth\(systemId,\{status:'healthy'/);
  assert.match(
    branch,
    /notify\(`\$\{error\.message\} Read-Only Access remains active; choose Switch to Full Access again after they log off\.`,'info','Full Access Is in Use'\);return\}/
  );
  assert.doesNotMatch(branch, /reportOperationalError|activateReadOnlyRecovery/);
});
