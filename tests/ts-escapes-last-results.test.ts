import assert from 'node:assert/strict';
import test from 'node:test';
import {
  decodeSavedReconciliation,
  decodeSavedSyncReview,
  restoredSyncReview,
  savedSyncReview
} from '../app/application/last-results.ts';
import {readFileSync} from 'node:fs';

// The raw Prettier output, not readSource: compacting turns `return !!value` into `return!!value`, which would look
// like a non-null `n!`. Prettier always puts a space or bracket before a prefix `!`, so in raw source a `!` right
// after a word, `)` or `]` can only be a non-null assertion.
const source = readFileSync(new URL('../app/application/last-results.ts', import.meta.url), 'utf8');
const portable = (path: string) => ({kind: 'portable', systemId: 'storage-1', path, name: 'a.pdf'});
const savedAtUtc = '2026-12-15T10:00:00.000Z';

function wireReview(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    systemId: 'sys-1',
    mode: 'daily',
    fullRescan: false,
    syncRunIds: ['run-1'],
    scanned: 3,
    unchanged: 1,
    validated: 1,
    ignored: 0,
    scanDurationMs: 10,
    systems: [{id: 'sys-1'}],
    users: [{id: 'u1', systemId: 'sys-1'}],
    evidence: [{id: 'e1', ref: portable('Organizations/a.pdf')}],
    externalSharedAdditions: [],
    candidates: [],
    archiveCandidates: [],
    zipCandidates: [],
    reworkCandidates: [],
    collisionCandidates: [{incoming: {ref: portable('x.pdf')}, existing: {}}],
    newUsers: [],
    disabledStatusUpdates: [],
    reactivationCandidates: [],
    unmatched: [],
    rejected: [{filename: 'bad.pdf'}],
    contentDuplicates: [],
    identityConflicts: [],
    ...overrides
  };
}
function wireSync(overrides: Record<string, unknown> = {}, review = wireReview()): Record<string, unknown> {
  return {
    version: 1,
    kind: 'sync',
    systemId: 'sys-1',
    savedAtUtc,
    savedBy: 'Operator',
    baseStateHash: 'a'.repeat(64),
    review,
    ...overrides
  };
}
function wireReconciliation(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    version: 1,
    kind: 'reconciliation',
    systemId: 'sys-1',
    savedAtUtc,
    savedBy: 'Operator',
    scanned: 4,
    issues: [{id: 'i1', category: 'File Collision', severity: 'High', summary: 's', detail: 'd'}],
    ...overrides
  };
}

/** Comments are prose ("the same as the ..."), so the pins look at code only. Every comment in the file is on its own line. */
const withoutComments = (text: string) => text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^[ \t]*\/\/.*$/gm, '');
const code = withoutComments(source);
/** Any `as` except `as const`, including lowercase primitives such as `as number`. */
const castPattern = /\bas\s+(?!const\b)\S/;
/** A non-null `!` after an identifier, call or index, whatever follows it (but not `!=` / `!==`). */
const nonNullPattern = /[\w)\]]!(?!=)/;

test('last-results has no type assertions or non-null assertions left', () => {
  assert.doesNotMatch(code, /\bas unknown\b/);
  assert.doesNotMatch(code, castPattern);
  assert.doesNotMatch(code, nonNullPattern);
});

test('the pins catch the casts and non-null assertions they are meant to block', () => {
  for (const cast of [
    'return Number.isSafeInteger(value) && (value as number) >= 0;',
    'const s = x as string;',
    'const b = x as boolean;',
    'const r = x as Record<string, unknown>;',
    'const t = x as {a: 1};',
    'const u = x as unknown as T;'
  ])
    assert.match(cast, castPattern, cast);
  for (const kept of ['const v = 1 as const;', '] as const;', '/** fingerprint the same as the originals */'])
    assert.doesNotMatch(withoutComments(kept), castPattern, kept);
  for (const nonNull of ['foo!.bar', 'foo! ?? bar', 'foo!??bar', 'x!?.y', 'f()!;', 'a[0]!)', 'return x!'])
    assert.match(nonNull, nonNullPattern, nonNull);
  for (const fine of ['a !== b', 'a!==b', 'a!=b', 'return !!value', '!isRecord(saved)', 'if (!review)', 'x && !y'])
    assert.doesNotMatch(fine, nonNullPattern, fine);
});

test('the guards return the very object they were given, unchanged, as the casts did', () => {
  const sync = wireSync(),
    before = JSON.stringify(sync);
  assert.equal(decodeSavedSyncReview(sync, 'sys-1', 'storage-1'), sync);
  assert.equal(JSON.stringify(sync), before);
  const reconciliation = wireReconciliation();
  assert.equal(decodeSavedReconciliation(reconciliation, 'sys-1'), reconciliation);
});

test('sync review rejections still return null', () => {
  const reject = (value: unknown) => assert.equal(decodeSavedSyncReview(value, 'sys-1', 'storage-1'), null);
  for (const value of [null, undefined, 'x', 7, [], [wireSync()]]) reject(value);
  reject(wireSync({version: 2}));
  reject(wireSync({baseStateHash: 'z'.repeat(64)}));
  reject(wireSync({}, wireReview({systemId: 'other'})));
  reject(wireSync({}, wireReview({users: 'not an array'})));
  reject(wireSync({}, wireReview({scanned: '3'})));
  reject(wireSync({}, wireReview({scanned: -1})));
  reject(wireSync({}, wireReview({scanned: 1.5})));
  reject(wireSync({}, wireReview({syncRunIds: [5]})));
  reject(wireSync({}, wireReview({systems: [{id: 'other'}]})));
  reject(wireSync({}, wireReview({users: [{systemId: 'other'}]})));
  reject(wireSync({}, wireReview({evidence: [{ref: {...portable('a'), systemId: 'storage-2'}}]})));
  reject(wireSync({}, wireReview({collisionCandidates: [{existing: {ref: 'string ref'}}]})));
});

test('reconciliation rejections still return null', () => {
  const reject = (value: unknown) => assert.equal(decodeSavedReconciliation(value, 'sys-1'), null);
  for (const value of [null, undefined, 'x', [], [wireReconciliation()]]) reject(value);
  reject(wireReconciliation({scanned: '4'}));
  reject(wireReconciliation({scanned: Number.MAX_SAFE_INTEGER + 1}));
  reject(wireReconciliation({issues: {}}));
  reject(wireReconciliation({issues: [null]}));
  reject(wireReconciliation({issues: [{id: 'i1', category: 'Unknown', severity: 'High', summary: 's', detail: 'd'}]}));
});

test('a saved review body keeps every field except the live handle and save generation, in the same order', () => {
  const decoded = decodeSavedSyncReview(wireSync(), 'sys-1', 'storage-1');
  assert.ok(decoded);
  const live = restoredSyncReview(decoded, {kind: 'portable', systemId: 'storage-1', name: 'Mapped'}, 3);
  const saved = savedSyncReview(live, 'b'.repeat(64), 'Operator', savedAtUtc);
  const expected: Record<string, unknown> = {...live};
  delete expected.handle;
  delete expected.baseSaveGeneration;
  assert.deepEqual(Object.keys(saved.review), Object.keys(expected));
  assert.deepEqual(saved.review, expected);
  assert.notEqual(saved.review, live);
  assert.equal(saved.review.users, live.users, 'the body is a shallow copy, as the spread was');
});
