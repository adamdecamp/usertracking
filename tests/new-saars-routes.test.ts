import {readFileSync} from 'node:fs';
import assert from 'node:assert/strict';
import test from 'node:test';
import {
  decodeNewSaarHandleResponse,
  decodeNewSaarListResponse,
  decodeNewSaarOpenResponse,
  decodeNewSaarRestoreResponse,
  newSaarListLimit
} from '../app/infrastructure/portable-contracts.ts';
import {
  handleNewSaar,
  listNewSaars,
  openNewSaarsFolder,
  readNewSaarFile,
  restoreNewSaar,
  type NewSaarsRequest
} from '../app/infrastructure/new-saars-client.ts';

// The New SAARs routes (N-2): the reply decoders, the thin clients, and the launcher rules that keep them local, Full
// Access only and out of Read-Only. tests/PortableNewSaarRoutesTests.cs runs the routes themselves. Synthetic data only.
const read = (path: string) => readFileSync(new URL(path, import.meta.url), 'utf8').replace(/\s+/g, ' ');
const between = (text: string, start: string, end: string) => {
  const from = text.indexOf(start);
  assert.ok(from >= 0, `${start} must exist`);
  const to = text.indexOf(end, from + start.length);
  assert.ok(to > from, `${end} must follow ${start}`);
  return text.slice(from, to);
};
const sha = (character: string) => character.repeat(64);
const actions = [
  'new-saar-list',
  'new-saar-file',
  'new-saar-open',
  'new-saar-handle',
  'new-saar-restore',
  'new-saar-move'
];

const listing = {
  files: [
    {
      organization: 'GOV',
      name: 'Hale_Robin_(GOV)_SAAR_copy_02.pdf',
      size: 1200,
      modifiedUtc: '2026-12-16T12:00:00.0000000Z',
      tooLarge: false,
      sha256: sha('a')
    },
    {organization: 'GOV', name: 'L'.repeat(250), error: 'path-too-long'},
    {organization: 'GOV', name: 'Linked.pdf', error: 'link'}
  ],
  truncated: false,
  handled: [
    {
      id: `${'b'.repeat(8)}_Moss_Avery.pdf`,
      organization: 'GOV',
      name: 'Moss_Avery.pdf',
      sha256: sha('b'),
      size: 900,
      action: 'clear',
      reason: 'operator',
      handledUtc: '2026-12-16T12:05:00.0000000Z'
    },
    {
      id: `${'c'.repeat(8)}_Pike_Jordan.pdf`,
      organization: 'GOV',
      name: 'Pike_Jordan.pdf',
      sha256: '',
      size: 1,
      action: 'unknown',
      handledUtc: ''
    }
  ],
  handledTruncated: false,
  purged: 2
};

test('the New SAARs reply decoders accept what the launcher sends and refuse anything else', () => {
  const decoded = decodeNewSaarListResponse(listing);
  assert.equal(decoded.files.length, 3);
  assert.equal(decoded.files[1]?.error, 'path-too-long');
  assert.equal(decoded.handled[0]?.reason, 'operator');
  assert.equal(decoded.handled[1]?.action, 'unknown');
  assert.equal(decoded.purged, 2);
  const broken = (change: (value: typeof listing) => unknown) => () =>
    decodeNewSaarListResponse(change(structuredClone(listing)));
  assert.throws(broken(value => ({...value, files: [{...value.files[0], sha256: 'nope'}]})));
  assert.throws(broken(value => ({...value, files: [{...value.files[0], error: 'other'}]})));
  assert.throws(broken(value => ({...value, handled: [{...value.handled[0], action: 'delete'}]})));
  assert.throws(broken(value => ({...value, handled: [{...value.handled[0], reason: 'tidy'}]})));
  assert.throws(broken(value => ({...value, files: Array(newSaarListLimit + 1).fill(value.files[0])})));
  assert.throws(broken(value => ({...value, truncated: 'no'})));
  assert.deepEqual(decodeNewSaarOpenResponse({opened: true}), {opened: true});
  assert.throws(() => decodeNewSaarOpenResponse({opened: false}));
  const handled = {handled: true, id: 'x', organization: 'GOV', name: 'a.pdf', sha256: sha('d')};
  assert.equal(decodeNewSaarHandleResponse(handled).sha256, sha('d'));
  assert.throws(() => decodeNewSaarHandleResponse({...handled, sha256: ''}));
  const restored = {restored: true, organization: 'GOV', name: 'a.pdf', sha256: sha('d')};
  assert.equal(decodeNewSaarRestoreResponse(restored).name, 'a.pdf');
  assert.throws(() => decodeNewSaarRestoreResponse({...restored, restored: false}));
});

test('the thin clients shape each request and check what comes back', async () => {
  const calls: {action: string; init?: RequestInit | undefined}[] = [];
  let next: Response = new Response('{}');
  const send: NewSaarsRequest = async (action, init) => {
    calls.push({action, init});
    return next;
  };
  next = new Response(JSON.stringify(listing));
  assert.equal((await listNewSaars(send, 'GOV & Co')).files.length, 3);
  assert.equal(calls.at(-1)?.action, 'new-saar-list?organization=GOV%20%26%20Co');
  next = new Response(JSON.stringify(listing));
  await listNewSaars(send);
  assert.equal(calls.at(-1)?.action, 'new-saar-list');

  const bytes = new TextEncoder().encode('%PDF-1.4 synthetic');
  const digest = Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256', bytes)), byte =>
    byte.toString(16).padStart(2, '0')
  ).join('');
  next = new Response(bytes);
  assert.deepEqual(await readNewSaarFile(send, 'GOV', 'a b.pdf', digest), bytes);
  assert.equal(calls.at(-1)?.action, `new-saar-file?organization=GOV&file=a%20b.pdf&sha256=${digest}`);
  next = new Response(bytes);
  await assert.rejects(readNewSaarFile(send, 'GOV', 'a.pdf', sha('0')), /changed after it was listed/);
  next = new Response('Read-Only Access cannot modify the mapped information system.', {status: 403});
  await assert.rejects(readNewSaarFile(send, 'GOV', 'a.pdf', digest), /Read-Only Access/);

  next = new Response(JSON.stringify({opened: true}));
  await openNewSaarsFolder(send, 'GOV');
  assert.equal(calls.at(-1)?.action, 'new-saar-open');
  assert.equal(calls.at(-1)?.init?.method, 'POST');
  assert.deepEqual(JSON.parse(String(calls.at(-1)?.init?.body)), {organization: 'GOV'});

  next = new Response(JSON.stringify({handled: true, id: 'x', organization: 'GOV', name: 'a.pdf', sha256: sha('e')}));
  await handleNewSaar(send, {
    organization: 'GOV',
    file: 'a.pdf',
    sha256: sha('e'),
    action: 'add-to-request',
    requestId: 'req-1'
  });
  assert.deepEqual(JSON.parse(String(calls.at(-1)?.init?.body)), {
    organization: 'GOV',
    file: 'a.pdf',
    sha256: sha('e'),
    action: 'add-to-request',
    requestId: 'req-1'
  });
  next = new Response(JSON.stringify({handled: true, id: 'x', organization: 'GOV', name: 'a.pdf', sha256: sha('f')}));
  await assert.rejects(
    handleNewSaar(send, {organization: 'GOV', file: 'a.pdf', sha256: sha('e'), action: 'clear', reason: 'duplicate'}),
    /did not confirm/
  );
  next = new Response('The file changed after it was listed. Check again.', {status: 500});
  await assert.rejects(
    handleNewSaar(send, {organization: 'GOV', file: 'a.pdf', sha256: sha('e'), action: 'clear', reason: 'duplicate'}),
    /changed after it was listed/
  );

  next = new Response(JSON.stringify({restored: true, organization: 'GOV', name: 'a.pdf', sha256: sha('e')}));
  assert.equal((await restoreNewSaar(send, {organization: 'GOV', id: 'x', sha256: sha('e')})).name, 'a.pdf');
  assert.equal(calls.at(-1)?.action, 'new-saar-restore');
});

test('every New SAARs route is Full Access only, refused in Read-Only, local only, with a small body', () => {
  const policy = read('../portable-launcher/LauncherPolicy.cs'),
    launcher = read('../portable-launcher/Program.cs');
  const readOnly = between(
    policy,
    'internal static bool ReadOnlyStorageActionAllowed',
    'internal static long RequestBodyLimit'
  );
  for (const action of actions) assert.doesNotMatch(readOnly, new RegExp(action), `${action} has no Read-Only entry`);
  assert.doesNotMatch(policy, /StartsWith\("new-saar/, 'no prefix carve-out in the policy');
  const localOnly = between(
    policy,
    'internal static bool StorageActionWritesOnlyLocalCopy',
    'internal static bool StorageActionUsesOperationReceipt'
  );
  for (const action of actions) assert.match(localOnly, new RegExp(`"${action}"`), `${action} reads no fence`);
  assert.match(
    policy,
    /if \( ?action == "new-saar-open" \|\| action == "new-saar-handle" \|\| action == "new-saar-restore" \|\| action == "new-saar-move" ?\) return 4L \* KiB;/
  );
  assert.match(
    launcher,
    /else if \(action\.StartsWith\("new-saar-", StringComparison\.Ordinal\)\) \{ response = await NewSaarRoute\(stream, systemId, action, parts\[0\], target, requestBody\); if \(response == null\) return; \}/
  );
});

test('the New SAARs routes write no shared audit line and name no system-folder path', () => {
  for (const file of ['PortableNewSaarFiles.cs', 'PortableNewSaarHandled.cs']) {
    const source = read(`../portable-launcher/${file}`);
    assert.doesNotMatch(
      source,
      /AppendAudit|(?<![A-Za-z])Root\(|SupportDirectory|ReadManifest\(|EnsureDirectory\(/,
      file
    );
  }
  const handled = read('../portable-launcher/PortableNewSaarHandled.cs');
  // Purged only against the committed record: never by File.Delete during the move, and the move is SHA-256 checked.
  assert.doesNotMatch(between(handled, 'public string HandleNewSaar', 'public string RestoreNewSaar'), /File\.Delete/);
  assert.match(handled, /TryReadLocalWorkspaceBaseDatabase\(workspace, out committed, out ignored\)/);
  const progress = read('../portable-launcher/PortableWorkspacePublicationProgress.cs');
  assert.match(
    progress,
    /if \(String\.Equals\(phase, "manifest-committed", StringComparison\.Ordinal\)\) MarkNewSaarsCommitted\(workspaceRoot\);/
  );
});
