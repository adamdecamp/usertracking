import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';
import {daysUntilDueFor, directoryStatusFor, evidenceDateFor, statusFor} from '../app/user-status-utils.ts';
import {sha256Digest} from '../app/pdf-check-handler.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';

// Synthetic data only.
const user = (overrides: Partial<UserRecord> = {}): UserRecord => ({
  id: 'u1',
  systemId: 's1',
  organization: 'GOV',
  affiliatedOrganizations: [],
  last: 'Shaw',
  first: 'Vivian',
  middle: '',
  email: 'vivian.shaw@example.test',
  disabled: false,
  roles: ['General'],
  privilegedTypes: [],
  privilegedUsernames: [],
  artifacts: [{kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_01JAN2026.pdf'}],
  changes: [],
  ...overrides
});

test('cached evidence dates follow every input that decides them', () => {
  const asOf = new Date('2026-12-10T12:00:00Z'),
    first = user(),
    date = evidenceDateFor(first, 'User Agreement', asOf);
  assert.equal(date?.toISOString().slice(0, 10), '2026-01-01');
  assert.equal(evidenceDateFor(first, 'User Agreement', asOf)?.getTime(), date?.getTime(), 'the same answer twice');
  evidenceDateFor(first, 'User Agreement', asOf)!.setFullYear(1999);
  assert.equal(evidenceDateFor(first, 'User Agreement', asOf)?.getTime(), date?.getTime(), 'callers get a copy');
  assert.equal(statusFor(first, 'DoD Cyber Cert', asOf), 'Missing');

  const updated = {
    ...first,
    artifacts: [
      ...first.artifacts,
      {kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_01DEC2026.pdf'}
    ]
  };
  assert.equal(evidenceDateFor(updated, 'User Agreement', asOf)?.toISOString().slice(0, 10), '2026-12-01');

  // A future-dated file counts once its day arrives, so the cache is per day.
  const future = user({
    artifacts: [{kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_20DEC2026.pdf'}]
  });
  assert.equal(evidenceDateFor(future, 'User Agreement', asOf), undefined);
  assert.equal(
    evidenceDateFor(future, 'User Agreement', new Date('2026-12-20T12:00:00Z'))?.toISOString().slice(0, 10),
    '2026-12-20'
  );

  // Disabling a user changes which SAARs count.
  const saar = user({
      artifacts: [{kind: 'SAAR', filename: 'Shaw_Vivian_(GOV)_DISABLED_GEN_SAAR_01MAR2026.pdf'}]
    }),
    disabledSaar = evidenceDateFor(saar, 'SAAR', asOf);
  assert.notEqual(
    evidenceDateFor({...saar, disabled: true}, 'SAAR', asOf)?.getTime(),
    disabledSaar?.getTime() ?? 'none',
    'a disabled user is judged again'
  );
});

test('status, due days and directory status agree with the cached date', () => {
  const asOf = new Date('2026-12-10T12:00:00Z'),
    soon = user({
      artifacts: [{kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_20DEC2025.pdf'}]
    });
  assert.equal(statusFor(soon, 'User Agreement', asOf), 'Current');
  assert.equal(typeof daysUntilDueFor(soon, 'User Agreement', asOf), 'number');
  assert.equal(directoryStatusFor(soon, 'User Agreement', asOf), 'Due Within 30 Days');
});

test('the PDF digest is unchanged by skipping the copy', async () => {
  const bytes = new TextEncoder().encode('%PDF-1.7 synthetic'),
    shared = new Uint8Array(new SharedArrayBuffer(bytes.length));
  shared.set(bytes);
  const expected = 'sha256 of the same bytes';
  assert.equal(await sha256Digest(bytes), await sha256Digest(shared), expected);
  assert.equal(await sha256Digest(bytes.subarray(1)), await sha256Digest(shared.subarray(1)), 'views keep their range');
});

test('Sync reuses what its content check learned and the directory filters cheaply first', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    storage = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8'),
    handler = readSource(new URL('../app/pdf-check-handler.ts', import.meta.url), 'utf8');
  assert.match(page, /item=>syncDigests\.current\.find\(item\)\?\.saarFields\?\.fillable\)/);
  assert.match(
    storage,
    /const fillable=knownFillable\?\.\(item\);if\(fillable!==undefined\)return\{item,flattened:!fillable\};/
  );
  assert.match(handler, /pdfSha256=inspected\.pdfBytes===request\.bytes\?containerSha256:/);
  assert.match(page, /const directoryQuery=useDeferredValue\(query\)/);
  assert.ok(
    page.indexOf('userMatchesDirectoryQuery(u,directoryQuery)') < page.indexOf("saarFilter==='All SAAR statuses'"),
    'the search filter runs before the status filters'
  );
});

test('a record changed in place is judged again', () => {
  const asOf = new Date('2026-12-10T12:00:00Z'),
    record = user();
  assert.equal(evidenceDateFor(record, 'User Agreement', asOf)?.toISOString().slice(0, 10), '2026-01-01');
  record.artifacts.push({kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_02FEB2026.pdf'});
  assert.equal(evidenceDateFor(record, 'User Agreement', asOf)?.toISOString().slice(0, 10), '2026-02-02');
  record.artifacts[1] = {kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_03MAR2026.pdf'};
  assert.equal(evidenceDateFor(record, 'User Agreement', asOf)?.toISOString().slice(0, 10), '2026-03-03');
  record.disabled = true;
  record.artifacts.length = 0;
  assert.equal(evidenceDateFor(record, 'User Agreement', asOf), undefined);
});
