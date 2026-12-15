import {readFileSync} from 'node:fs';
import test from 'node:test';
import assert from 'node:assert/strict';

import {assertNever} from '../app/assert-never.ts';
import {
  accountFilters,
  artifactFilters,
  defaultFixedDirectoryFilters,
  emailFilters,
  isOneOf,
  restoredFilter,
  restoredFixedDirectoryFilters,
  roleFilters,
  saarFilters,
  statusFilters
} from '../app/application/directory-filters.ts';
import {
  artifactKinds,
  artifactStorageFolder,
  canonicalArtifactKind,
  isArtifactKind,
  knownArtifactKind
} from '../app/filename-utils.ts';
import {readSource} from './support/read-source.ts';
import {readPageSource} from './page-source.ts';

const raw = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8');

test('the tracked artifact kinds are unchanged at run time: same values, same order', () => {
  assert.deepEqual(
    [...artifactKinds],
    ['SAAR', 'DoD Cyber Cert', 'User Agreement', '8140 Cert Memo', 'Privileged User Training Cert', 'DTA Training']
  );
});

test('isArtifactKind accepts every tracked kind exactly and nothing else', () => {
  for (const kind of artifactKinds) assert.equal(isArtifactKind(kind), true, kind);
  for (const value of ['', 'saar', ' SAAR', 'SAAR ', 'Gen User Agreement', 'DTA Training Cert', 'Associated Evidence'])
    assert.equal(isArtifactKind(value), false, value);
});

test('knownArtifactKind maps legacy and differently cased names, and rejects unknown ones', () => {
  for (const kind of artifactKinds) {
    assert.equal(knownArtifactKind(kind), kind);
    assert.equal(knownArtifactKind(kind.toLowerCase()), kind);
  }
  assert.equal(knownArtifactKind('GEN USER AGREEMENT'), 'User Agreement');
  assert.equal(knownArtifactKind('Gen and Priv Agreement'), 'User Agreement');
  assert.equal(knownArtifactKind('DTA Training Cert'), 'DTA Training');
  assert.equal(knownArtifactKind('8140 Certification Memo'), '8140 Cert Memo');
  assert.equal(knownArtifactKind('Privileged User Training'), 'Privileged User Training Cert');
  assert.equal(knownArtifactKind('Associated Evidence'), undefined);
  assert.equal(knownArtifactKind(''), undefined);
  // canonicalArtifactKind itself still passes unknown names through unchanged.
  assert.equal(canonicalArtifactKind('Associated Evidence'), 'Associated Evidence');
});

test('artifactStorageFolder gives the same folders as before, and undefined for an unknown kind', () => {
  const expected: Record<string, string | undefined> = {
    SAAR: 'SAAR',
    'DoD Cyber Cert': 'DoD Cyber Cert',
    'User Agreement': 'User Agreement',
    '8140 Cert Memo': '8140 Certification Memo',
    'Privileged User Training Cert': 'Privileged User Training',
    'DTA Training': 'DTA Training',
    'gen user agreement': 'User Agreement',
    'DTA TRAINING CERT': 'DTA Training',
    ' saar ': 'SAAR',
    'Associated Evidence': undefined,
    '': undefined
  };
  for (const [kind, folder] of Object.entries(expected)) assert.equal(artifactStorageFolder(kind), folder, kind);
});

test('assertNever throws when a value bypasses the types', () => {
  // Reflect.apply stands in for data that slipped past the compiler (for example a value from an older record).
  assert.throws(() => {
    Reflect.apply(assertNever, undefined, ['Mystery Kind']);
  }, /Unexpected value: Mystery Kind/);
});

const fixedFilterLists = [accountFilters, statusFilters, roleFilters, saarFilters, emailFilters, artifactFilters];

test('the filter guard accepts every listed choice and rejects anything else', () => {
  for (const options of fixedFilterLists) {
    for (const option of options) assert.equal(isOneOf(options, option), true, option);
    for (const value of ['', 'all users', ' Active users', 'Overdue ', 'Something else', 42, null, undefined, {}])
      assert.equal(isOneOf(options, value), false, String(value));
  }
  assert.deepEqual([...artifactFilters], ['All artifacts', ...artifactKinds]);
});

test('a saved filter is restored only when it is still a listed choice', () => {
  assert.equal(restoredFilter(accountFilters, 'Disabled users', 'Active users'), 'Disabled users');
  assert.equal(restoredFilter(accountFilters, 'Retired users', 'Active users'), 'Active users');
  assert.equal(restoredFilter(accountFilters, 7, 'Active users'), 'Active users');
  assert.deepEqual(restoredFixedDirectoryFilters({}), defaultFixedDirectoryFilters);
  const saved = {
    accountFilter: 'All users',
    emailFilter: 'Official Email missing',
    saarFilter: 'SAAR present',
    roleFilter: 'Privileged',
    statusFilter: 'Overdue',
    artifactFilter: 'DTA Training',
    orgFilter: 'Ignored here'
  };
  assert.deepEqual(restoredFixedDirectoryFilters(saved), {
    accountFilter: 'All users',
    emailFilter: 'Official Email missing',
    saarFilter: 'SAAR present',
    roleFilter: 'Privileged',
    statusFilter: 'Overdue',
    artifactFilter: 'DTA Training'
  });
  assert.deepEqual(
    restoredFixedDirectoryFilters({
      accountFilter: 'Retired users',
      emailFilter: 'x'.repeat(500),
      saarFilter: null,
      roleFilter: 'general',
      statusFilter: 'Expired',
      artifactFilter: 'DTA Training Cert'
    }),
    defaultFixedDirectoryFilters
  );
});

test('each fixed filter list matches the options its select renders', () => {
  const header = raw('app/components/DirectoryHeader.tsx');
  const optionsOf = (label: string) => {
    const block = header.match(new RegExp(`aria-label="${label}"[\\s\\S]*?</select>`));
    assert.ok(block, label);
    return [...block[0].matchAll(/<option(?: value="([^"]+)")?>([^<{]*)<\/option>/g)].map(
      match => match[1] ?? match[2]
    );
  };
  assert.deepEqual(optionsOf('User Status Filter'), [...accountFilters]);
  assert.deepEqual(optionsOf('Compliance Status Filter'), [...statusFilters]);
  assert.deepEqual(optionsOf('Role Filter'), [...roleFilters]);
  assert.deepEqual(optionsOf('SAAR Status Filter'), [...saarFilters]);
  assert.deepEqual(optionsOf('Official Email Filter'), [...emailFilters]);
  assert.deepEqual(optionsOf('Document Filter'), ['All artifacts']);
  assert.match(header, /aria-label="Document Filter"[\s\S]*?props\.artifactKinds\.map\(/);
  assert.match(readPageSource(), /artifactKinds=\{artifactKinds\}/);
});

test('page.tsx restores the fixed filters through the checked restore and types the Sync label', () => {
  const page = readPageSource();
  assert.match(page, /const fixed=restoredFixedDirectoryFilters\(value\);/);
  for (const name of ['Account', 'Email', 'Saar', 'Role', 'Status', 'Artifact'])
    assert.match(page, new RegExp(`set${name}Filter\\(fixed\\.${name.toLowerCase()}Filter\\);`));
  assert.match(page, /useState<SyncButtonLabel>\('Sync'\)/);
  const header = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8');
  assert.match(header, /export type SyncButtonLabel='Sync'\|'Scanning…'\|'Stopping…';/);
  assert.match(header, /syncText:SyncButtonLabel;/);
});
