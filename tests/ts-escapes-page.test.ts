import test from 'node:test';
import assert from 'node:assert/strict';
import {
  isDirectoryHandle,
  isFileHandle,
  isObjectRecord,
  requiredMapValue,
  shutdownRequestReason,
  storedDirectoryPreferences
} from '../app/page-type-guards.ts';
import {readSource} from './support/read-source.ts';

// page.tsx replaced its type assertions with these guards. Each test pins that the guard gives the result the old
// assertion gave for every value the page can receive.

const page = readSource('app/page.tsx', 'utf8');

/** What the old code read: `(JSON.parse(raw) as Record<string, unknown>)[key]`, or a throw for JSON null. */
function oldPreference(raw: string, key: string): unknown {
  const value: unknown = JSON.parse(raw);
  return Reflect.get(Object(value), key, value);
}

test('saved directory preferences read the same values as the old cast', () => {
  for (const raw of [
    '{"accountFilter":"Disabled users","rowsPerPage":50,"visibleColumnKinds":["name"]}',
    '{}',
    '[]',
    '["accountFilter"]',
    '5',
    '"text"',
    'true',
    '{"__proto__":{"accountFilter":"x"}}'
  ]) {
    const value = storedDirectoryPreferences(JSON.parse(raw));
    assert.ok(value, raw);
    for (const key of ['accountFilter', 'rowsPerPage', 'visibleColumnKinds', 'statusFilter'])
      assert.deepEqual(value[key], oldPreference(raw, key), `${raw} ${key}`);
  }
  // JSON null threw reading the first preference, so the catch applied none: the guard returns null for it.
  assert.throws(() => (JSON.parse('null') as Record<string, unknown>).accountFilter, TypeError);
  assert.equal(storedDirectoryPreferences(null), null);
  assert.match(page, /const value=raw\?storedDirectoryPreferences\(JSON\.parse\(raw\)\):null;if\(value\)\{const text=/);
});

test('isObjectRecord accepts only non-null, non-array objects', () => {
  assert.equal(isObjectRecord({}), true);
  assert.equal(isObjectRecord(Object.create(null)), true);
  for (const value of [null, undefined, [], 'x', 1, true]) assert.equal(isObjectRecord(value), false);
});

test('the shutdown reason matches the old detail?.reason || idle for every event the host sends', () => {
  const old = (event: Event) => (event as CustomEvent<{reason?: string} | null>).detail?.reason || 'idle';
  const events = [
    new CustomEvent('tracker-shutdown-request', {cancelable: true, detail: {reason: 'idle'}}),
    new CustomEvent('tracker-shutdown-request', {cancelable: true, detail: {reason: 'launcher closed'}}),
    new CustomEvent('tracker-shutdown-request', {detail: {reason: ''}}),
    new CustomEvent('tracker-shutdown-request', {detail: {}}),
    new CustomEvent('tracker-shutdown-request', {detail: null}),
    new CustomEvent('tracker-shutdown-request'),
    new Event('tracker-shutdown-request')
  ];
  for (const event of events) assert.equal(shutdownRequestReason(event), old(event));
  assert.match(page, /void prepareShutdown\(shutdownRequestReason\(event\)\)/);
  assert.doesNotMatch(page, /as CustomEvent/);
});

test('directory entries narrow by kind', () => {
  const entry = (kind: FileSystemHandleKind): FileSystemHandle => ({kind, name: 'x', isSameEntry: async () => false});
  assert.equal(isFileHandle(entry('file')), true);
  assert.equal(isFileHandle(entry('directory')), false);
  assert.equal(isDirectoryHandle(entry('directory')), true);
  assert.equal(isDirectoryHandle(entry('file')), false);
  assert.match(page, /if\(isFileHandle\(entry\)\)\{/);
  assert.match(page, /\}else if\(isDirectoryHandle\(entry\)\)await scan\(entry,/);
});

test('requiredMapValue returns the stored value and throws only for a missing key', () => {
  const map = new Map([
    ['a', 'one'],
    ['b', '']
  ]);
  assert.equal(requiredMapValue(map, 'a', 'The value'), 'one');
  assert.equal(requiredMapValue(map, 'b', 'The value'), '');
  assert.throws(() => requiredMapValue(map, 'c', 'The value'), /^Error: The value is missing\.$/);
  assert.match(page, /target:requiredMapValue\(plan\.targets,item\.id,'The rename target'\)/);
  assert.match(page, /requiredMapValue\(saarAccountGroups,key,'The SAAR account group'\)/);
  assert.match(page, /const keep=requiredMapValue\(collisionChoices,candidate\.id,'The collision choice'\)/);
});

test('the cached system choice picks the same target as the old some() and lastSystemId!', () => {
  type System = {id: string; archived?: boolean};
  const oldTarget = (systems: System[], last: string | undefined) =>
    systems.some(system => system.id === last && !system.archived)
      ? (last ?? '')
      : (systems.find(system => !system.archived)?.id ?? '');
  const newTarget = (systems: System[], last: string | undefined) =>
    systems.find(system => system.id === last && !system.archived)?.id ??
    systems.find(system => !system.archived)?.id ??
    '';
  const systems: System[][] = [[], [{id: 'a'}], [{id: 'a', archived: true}, {id: 'b'}], [{id: 'a', archived: true}]];
  for (const list of systems)
    for (const last of [undefined, '', 'a', 'b', 'z']) assert.equal(newTarget(list, last), oldTarget(list, last));
  assert.match(
    page,
    /const target=nextSystems\.find\(system=>system\.id===cached\.lastSystemId&&!system\.archived\)\?\.id\?\?nextSystems\.find\(system=>!system\.archived\)\?\.id\?\?'';/
  );
});

test('page.tsx has no non-null assertions or double casts, and each kept cast says why', () => {
  assert.doesNotMatch(page, /as unknown as/);
  for (const pinned of [
    /\/\/ The cast below stays: lib\.dom types requestIdleCallback as always present/,
    /\/\/ The cast stays: entries\(\) is declared in lib dom\.asynciterable[\s\S]{0,120}dir as DirectoryWithEntries/
  ])
    assert.match(page, pinned);
  // The queued file moves, with their two casts, moved from page.tsx to commit-preparation.ts (local-first PR 8h).
  const preparation = readSource('app/application/commit-preparation.ts', 'utf8');
  for (const pinned of [
    /\/\/ The cast stays: artifactEvidenceReference types its user as UserRecord[\s\S]{0,200}owner as UserRecord/,
    /\/\/ The cast stays: archiveAllUserEvidence types its user as UserRecord[\s\S]{0,250}user as UserRecord/
  ])
    assert.match(preparation, pinned);
  assert.doesNotMatch(preparation, /as unknown as/);
  assert.equal(
    (preparation.match(/\w as [A-Z]\w*(?=[,)])/g) ?? []).length,
    2,
    'no other cast in commit-preparation.ts'
  );
  assert.equal((page.match(/eslint-disable-next-line react-hooks\/exhaustive-deps -- \S/g) ?? []).length, 5);
  assert.equal((page.match(/eslint-disable/g) ?? []).length, 5);
  assert.match(page, /\[mappedSystemId\]:mappedFolderName/);
  assert.match(page, /<OperatorIdentityGate windowsUser=\{windowsUser\}/);
  // The two root-taking modals reuse the render's recoveryRoot instead of a second rootFor(...) lookup.
  assert.equal((page.match(/root=\{recoveryRoot\}/g) ?? []).length, 2);
  assert.equal((page.match(/const recoveryRoot=rootFor\(effectiveSelected\)/g) ?? []).length, 1);
  assert.match(page, /const windowsUser=trackerWindow\(\)\.__windowsUser;return <main /);
  assert.doesNotMatch(page, /effectiveRoot/);
  // No postfix non-null assertion (`x!.`, `f()!`, `a[i]!;`); `!=`, `!==` and prefix `!x` are allowed.
  assert.doesNotMatch(page, /[\w)\]]!(?=[.,;)\]}])/);
  for (const old of [/\.get\([^)]*\)!(?!=)/, /h!\.name/, /sha256!(?!=)/]) assert.doesNotMatch(page, old);
});
