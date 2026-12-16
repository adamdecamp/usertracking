import assert from 'node:assert/strict';
import {test} from 'node:test';
import {fullAccessLostWarning, type FullAccessWatch} from '../app/application/full-access-watch.ts';
import {decodeLeaseRenewResponse} from '../app/infrastructure/portable-contracts.ts';
import {readSource} from './support/read-source.ts';

// Owner decision: local saves make no Full Access check on the system folder. The launcher checks in the background
// every two minutes and reports the result with each lease renewal; the page warns as soon as a renewal reports a
// loss. tests/PortableStorageTests.cs proves the launcher side.
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const header = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8');
const session = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');

const lost: FullAccessWatch = {
  state: 'lost',
  checkedAtUtc: '2026-12-16T17:44:00.000Z',
  lostAtUtc: '2026-12-16T17:42:00.000Z',
  reason: 'taken-over'
};
const at = (when: Date) => (when.toISOString() === '2026-12-16T17:42:00.000Z' ? '10:42' : when.toISOString());

test('a lost Full Access check produces the pinned warning, with the time of the loss', () => {
  assert.equal(
    fullAccessLostWarning(lost, at),
    'Full Access was lost at 10:42: another Full Access session took over this information system. Your saves still ' +
      'go to the local copy on this computer and are kept there. Commit Session and other changes to the system ' +
      'folder will be refused until this computer has Full Access again.'
  );
  assert.match(
    fullAccessLostWarning({...lost, reason: 'fence-missing'}, at) ?? '',
    /lost at 10:42: the Full Access record in the system folder is missing\./
  );
  assert.match(
    fullAccessLostWarning({...lost, reason: 'lock-lost'}, at) ?? '',
    /lost at 10:42: this computer's lock on the system folder was closed\./
  );
  assert.match(fullAccessLostWarning({...lost, reason: 'other'}, at) ?? '', /: the Full Access check failed\./);
});

test('only a loss warns: current, unknown (a failed read) and no report show nothing', () => {
  assert.equal(fullAccessLostWarning({...lost, state: 'current', lostAtUtc: null, reason: null}, at), null);
  assert.equal(fullAccessLostWarning({...lost, state: 'unknown', lostAtUtc: null, reason: 'unreachable'}, at), null);
  assert.equal(fullAccessLostWarning(undefined, at), null);
  assert.equal(fullAccessLostWarning(null, at), null);
});

test('the lease renewal decodes the launcher Full Access check and rejects a malformed one', () => {
  assert.deepEqual(decodeLeaseRenewResponse({renewed: true, fullAccess: lost}), {renewed: true, fullAccess: lost});
  assert.deepEqual(decodeLeaseRenewResponse({renewed: false, fullAccess: null}), {renewed: false});
  assert.deepEqual(decodeLeaseRenewResponse({renewed: true}), {renewed: true});
  assert.throws(() => decodeLeaseRenewResponse({renewed: true, fullAccess: {...lost, state: 'gone'}}));
  assert.throws(() => decodeLeaseRenewResponse({renewed: true, fullAccess: {...lost, checkedAtUtc: null}}));
  assert.throws(() => decodeLeaseRenewResponse({renewed: true, fullAccess: {...lost, lostAtUtc: 'later'}}));
});

test('each answered renewal sets the warning from its Full Access field, shown only while Full Access is active', () => {
  assert.match(
    session,
    /fullAccessWatches\.set\(`\$\{root\.systemId\}\\u0000\$\{sessionId\}`,result\.fullAccess\);return result\.renewed\}/
  );
  assert.match(
    page,
    /setLeaseRenewFailure\(null\);setFullAccessLost\(fullAccessLostWarning\(lastFullAccessWatch\(root,sessionId\)\)\)\}/
  );
  assert.match(page, /fullAccessWarning=\{fullAccessActive\?fullAccessLost:null\}/);
  assert.match(page, /if\(!fullAccessActive\)setFullAccessLost\(null\)\}/, 'leaving Full Access clears the warning');
  assert.match(
    header,
    /<section className="read-only-banner full-access-lost-banner" role="alert"><div><strong>Full Access Lost<\/strong><span>\{props\.fullAccessWarning\}<\/span>/
  );
});
