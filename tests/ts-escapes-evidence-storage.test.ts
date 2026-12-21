import test from 'node:test';
import assert from 'node:assert/strict';
import {readSource} from './support/read-source.ts';
import {
  archiveBatchPath,
  decodeUnarchiveBatchResult,
  directoryEntries,
  evidenceBatchPath
} from '../app/evidence-storage-helpers.ts';
import {evidenceMoveOutcomes} from '../app/application/evidence-move-batch.ts';
import {RuntimeDecodeError} from '../app/infrastructure/runtime-decoders.ts';
import {parseDate} from '../app/filename-utils.ts';
import {elementAt} from './support/defined.ts';

const source = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8');
// Comments and import lines (where 'as' renames a binding) are not code that can hold an assertion.
const sourceWithoutComments = source
  .replace(/\/\/[^\n]*\n/g, '\n')
  .replace(/\/\*[\s\S]*?\*\//g, '')
  .replace(/import \{[^}]*\} from '[^']*';?/g, '');

test('evidence-storage.ts has no type assertions or non-null assertions left', () => {
  assert.doesNotMatch(sourceWithoutComments, /as unknown as/);
  const assertions = [...sourceWithoutComments.matchAll(/\bas (?!const\b)[A-Za-z{([]/g)];
  assert.deepEqual(
    assertions.map(match => sourceWithoutComments.slice(match.index - 30, match.index + 30)),
    []
  );
  // The one kept, commented exception: the disabled SAAR comparator pinned by tests/manual-evidence-storage.test.ts.
  const keptComparator = 'parseDate(right.filename)!.getTime()-parseDate(left.filename)!.getTime()';
  assert.equal(sourceWithoutComments.split(keptComparator).length - 1, 1);
  assert.doesNotMatch(sourceWithoutComments.replace(keptComparator, ''), /[\w)\]]!(?:[.;,)\]]|$)/m);
});

test('directoryEntries hands back the folder iterator itself, so iteration is unchanged', async () => {
  const file = {kind: 'file', name: 'a.pdf'},
    folder = {kind: 'directory', name: 'Sub'};
  async function* listing(): AsyncGenerator<[string, {kind: string; name: string}]> {
    yield ['a.pdf', file];
    yield ['Sub', folder];
  }
  const iterator = listing(),
    directory = {kind: 'directory', name: 'Root', entries: () => iterator};
  // Reflect.apply lets a plain test double stand in for a FileSystemDirectoryHandle without a type assertion.
  const returned: unknown = Reflect.apply(directoryEntries, undefined, [directory]);
  assert.equal(returned, iterator);
  const seen: string[] = [];
  for await (const [name, entry] of iterator) seen.push(`${name}:${entry.kind}`);
  assert.deepEqual(seen, ['a.pdf:file', 'Sub:directory']);
  assert.match(source, /directoryEntries\(scope\.directory\)/);
  assert.equal(source.split('directoryEntries(current.directory)').length - 1, 3);
});

test('batch path converters return exactly what the old casts returned for launcher replies', () => {
  const launcher = JSON.stringify([
    {ok: true, result: {archived: 'Organizations/ORG/ORG Archive/a.pdf'}},
    {ok: true, result: {archived: 'Organizations/ORG/ORG Archive/b.pdf', alreadyCompleted: true}},
    {ok: false, error: 'Missing.'}
  ]);
  const oldOutcomes = evidenceMoveOutcomes(JSON.parse(launcher), 3, (value: Record<string, unknown>) => value.archived),
    newOutcomes = evidenceMoveOutcomes(JSON.parse(launcher), 3, evidenceBatchPath('archived', 'Evidence archive'));
  assert.deepEqual(newOutcomes, oldOutcomes);
  // The archive batch reads the path the same way and also notes the archives left for Commit (local-first PR 8c).
  assert.deepEqual(evidenceMoveOutcomes(JSON.parse(launcher), 3, archiveBatchPath()), oldOutcomes);
  assert.throws(() => archiveBatchPath()({}), RuntimeDecodeError);
  for (const field of ['reworked', 'compressed'] as const)
    assert.equal(
      evidenceBatchPath(field, 'Evidence')({[field]: 'Organizations/ORG/x.pdf.zip'}),
      'Organizations/ORG/x.pdf.zip'
    );
  assert.throws(() => evidenceBatchPath('archived', 'Evidence archive')({}), RuntimeDecodeError);
  assert.match(source, /archiveBatchPath\(queued\)/);
  assert.match(source, /evidenceBatchPath\('reworked','Evidence rework'\)/);
  assert.match(source, /evidenceBatchPath\('compressed','Evidence compression'\)/);
});

test('decodeUnarchiveBatchResult keeps the launcher reply as it was', () => {
  const reply = {unarchived: 'Organizations/ORG/SAAR/a.pdf', sourceRemoved: false, sourcePreserved: true};
  assert.deepEqual(decodeUnarchiveBatchResult({...reply}), reply);
  assert.deepEqual(decodeUnarchiveBatchResult({unarchived: 'x.pdf', sourceRemoved: false}), {
    unarchived: 'x.pdf',
    sourceRemoved: false
  });
  assert.equal('sourcePreserved' in decodeUnarchiveBatchResult({unarchived: 'x.pdf', sourceRemoved: false}), false);
  assert.throws(() => decodeUnarchiveBatchResult({sourceRemoved: false}), RuntimeDecodeError);
  assert.deepEqual(decodeUnarchiveBatchResult({...reply, queued: true}), {...reply, queued: true});
  assert.match(
    source,
    /paths\.map\(path=>\(\{action:'unarchive',path,\.\.\.\(fullRescanRunOpen\?\{fullRescanRun:true\}:\{\}\)\}\)\),decodeUnarchiveBatchResult,/
  );
});

test('the last path segment fallback is never used: split always returns at least one element', () => {
  for (const value of ['', 'a', 'a/b', 'a/b/', '/', 'Organizations/ORG/SAAR/x.pdf.zip'])
    assert.equal(value.split('/').at(-1) ?? value, value.split('/').pop());
  assert.match(source, /compressedName=compressed\.split\('\/'\)\.at\(-1\)\?\?compressed;/);
});

test('the disabled SAAR pick keeps its pinned comparator; the filter guarantees the kept non-null assertions', () => {
  const kinds = ['SAAR', 'SAAR', 'SAAR', 'User Agreement', 'SAAR'];
  const filenames = [
    'Doe_John_ORG_SAAR_DISABLED_2024-01-05.pdf',
    'Doe_John_ORG_SAAR_DISABLED_2025-03-01.pdf',
    'Doe_John_ORG_SAAR_DISABLED.pdf',
    'Doe_John_ORG_UA_2026-01-01.pdf',
    'Doe_John_ORG_SAAR_2026-02-01.pdf'
  ];
  const artifacts = filenames.map((filename, index) => ({kind: elementAt(kinds, index), filename})),
    // Stand-ins for canonicalArtifactKind/disabledSaarFilename; the selection logic is what is compared.
    isSaar = (kind: string) => kind === 'SAAR',
    disabled = (filename: string) => /DISABLED/.test(filename);
  for (const list of [artifacts, [...artifacts].reverse(), artifacts.slice(2), []]) {
    const kept = list.filter(
      artifact => isSaar(artifact.kind) && disabled(artifact.filename) && !!parseDate(artifact.filename)
    );
    // Every entry the comparator sees has a date, so `parseDate(...)!` never meets null.
    for (const artifact of kept) assert.ok(parseDate(artifact.filename) instanceof Date);
    const newest = [...kept].sort(
      (left, right) => (parseDate(right.filename)?.getTime() ?? NaN) - (parseDate(left.filename)?.getTime() ?? NaN)
    )[0];
    assert.equal(newest?.filename, kept.length ? 'Doe_John_ORG_SAAR_DISABLED_2025-03-01.pdf' : undefined);
  }
  // Same exact form tests/manual-evidence-storage.test.ts pins, plus the reason comment.
  assert.match(
    source,
    /sort\(\(left,right\)=>parseDate\(right\.filename\)!\.getTime\(\)-parseDate\(left\.filename\)!\.getTime\(\)\)\[0\]/
  );
  assert.match(source, /\/\/ Kept `!`: the filter only passes filenames parseDate accepts;/);
});

test('narrowing sites keep the old error paths', () => {
  assert.match(source, /name=segments\.at\(-1\);if\(!validManifestArtifactPath\(path\)\|\|name===undefined\|\|/);
  assert.equal(source.split('for(let current=pending.pop();current;current=pending.pop())').length - 1, 3);
  assert.match(source, /if\(!owner\)throw new Error\('The active evidence owner was not found\.'\);/);
  assert.match(
    source,
    /if\(isPortableFile\(ref\)\)throw new Error\('The selected correction file does not belong to this browser folder\.'\);return moveEvidenceToReworkInBrowser\(root,\{\.\.\.candidate,ref\},signal\)\}/
  );
  assert.match(source, /if\(candidate\.stage==='Document-Type Organization'\)requireTargetFolder\(\);/);
  assert.match(source, /await organizeEvidence\(root,candidate\.incoming,requireTargetFolder\(\)\)/);
});
