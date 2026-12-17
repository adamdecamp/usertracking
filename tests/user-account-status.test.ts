import assert from 'node:assert/strict';
// registerHooks first shipped in Node 22.15.0 (CI and .node-version pin 22.23.3), so this file needs Node 22.15 or later.
import {registerHooks} from 'node:module';
import {readFileSync, readdirSync} from 'node:fs';
import {dirname, extname, join, relative, resolve, sep} from 'node:path';
import {fileURLToPath} from 'node:url';
import test from 'node:test';
import {readSource} from './support/read-source.ts';
import {elementAt} from './support/defined.ts';
import {
  decodeAccountStatus,
  disableUserPatch,
  inProgressAccountStatus,
  isInProgressUser
} from '../app/domain/user-account-status.ts';
import {saarDisplayStatus, requirementStatusLabel} from '../app/user-requirements.ts';
import {
  compareApplicationVersions,
  currentManifestVersion,
  migrateManifestPayload,
  rollbackManifestV13ToV12,
  rollbackManifestV14ToV13
} from '../app/data-migrations.ts';
import {buildBackupSnapshot, verifyStoredBackupSnapshot} from '../app/backup-utils.ts';
import {applicationVersion, minimumApplicationVersionForAccountStatus} from '../app/version.ts';
import {createOrganizationStatusPackage, parseOrganizationStatusPackage} from '../app/organization-status-package.ts';
import {organizationStatusPayload} from '../app/application/organization-share-email.ts';
import {offlineSnapshotRecords} from '../app/application/offline-snapshot.ts';
import {
  buildSystemCommitPayload,
  commitMinimumApplicationVersion,
  SystemCommitPayloadCache
} from '../app/application/system-commit-service.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';

// manifest-service.ts uses extensionless relative imports (resolved by Next), which Node's ESM loader refuses.
// Retry such imports with .ts so the real decoder can be exercised here. Hooks apply to this test process only.
registerHooks({
  resolve(specifier, context, nextResolve) {
    try {
      return nextResolve(specifier, context);
    } catch (error) {
      if (
        specifier.startsWith('.') &&
        error instanceof Error &&
        'code' in error &&
        error.code === 'ERR_MODULE_NOT_FOUND'
      )
        return nextResolve(`${specifier}.ts`, context);
      throw error;
    }
  }
});
const {decodeTrackerManifest} = await import('../app/application/manifest-service.ts');

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const system: SystemRecord = {id: 's1', name: 'Synthetic System', type: 'Test', organization: 'ABC', archived: false};
const user = (overrides: Partial<UserRecord> = {}): UserRecord => ({
  id: 'u1',
  systemId: 's1',
  organization: 'ABC',
  affiliatedOrganizations: [],
  last: 'Doe',
  first: 'Jane',
  middle: '',
  email: 'jane.doe@example.test',
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: [],
  changes: [],
  exceptions: [],
  ...overrides
});
const manifest = (version: number, users: Record<string, unknown>[]) => ({
  version,
  updated: '2026-12-16T10:00:00.000Z',
  minimumApplicationVersion: '1.0.0',
  lastWriterVersion: '1.0.0',
  systems: [system],
  users,
  recognitionAliases: []
});

test('isInProgressUser is true only for an enabled record marked inProgress', () => {
  assert.equal(isInProgressUser(user({accountStatus: 'inProgress'})), true);
  assert.equal(isInProgressUser(user()), false);
  assert.equal(isInProgressUser(user({accountStatus: 'inProgress', disabled: true})), false);
  assert.equal(decodeAccountStatus('inProgress', false), inProgressAccountStatus);
  for (const [value, disabled] of [
    ['inProgress', true],
    ['inProgress', undefined],
    ['InProgress', false],
    ['active', false],
    ['', false],
    [1, false],
    [undefined, false]
  ] as const)
    assert.equal(decodeAccountStatus(value, disabled), undefined, `${String(value)} / ${String(disabled)}`);
});

test('disableUserPatch disables and drops accountStatus without changing the input', () => {
  const before = user({accountStatus: 'inProgress'}),
    after = disableUserPatch(before);
  assert.equal(after.disabled, true);
  assert.equal('accountStatus' in after, false);
  assert.equal(before.accountStatus, 'inProgress');
  assert.equal(before.disabled, false);
  assert.deepEqual(disableUserPatch(user()), user({disabled: true}));
});

test('saarDisplayStatus changes only the SAAR label of an In Progress user', () => {
  const pending = user({accountStatus: 'inProgress'});
  assert.equal(saarDisplayStatus(pending, 'SAAR', 'Missing'), 'In Progress');
  assert.equal(saarDisplayStatus(pending, 'SAAR', 'Overdue'), 'In Progress');
  assert.equal(saarDisplayStatus(pending, 'SAAR', 'Current'), 'Present (awaiting Close Out)');
  for (const status of ['Current', 'Missing', 'Overdue']) {
    assert.equal(saarDisplayStatus(pending, 'DoD Cyber Cert', status), status);
    assert.equal(saarDisplayStatus(user(), 'SAAR', status), requirementStatusLabel('SAAR', status));
    assert.equal(
      saarDisplayStatus(user({accountStatus: 'inProgress', disabled: true}), 'SAAR', status),
      requirementStatusLabel('SAAR', status)
    );
  }
});

test('manifest v14 keeps accountStatus from v13 and v14 records and drops invalid ones', () => {
  assert.equal(currentManifestVersion, 14);
  const v13 = migrateManifestPayload(manifest(13, [{...user(), accountStatus: 'inProgress'}]));
  assert.equal(v13?.version, 14);
  const kept = decodeTrackerManifest(manifest(14, [{...user(), accountStatus: 'inProgress'}]));
  assert.ok(kept);
  assert.equal(elementAt(kept.users, 0).accountStatus, 'inProgress');
  assert.equal(isInProgressUser(elementAt(kept.users, 0)), true);
  const plain = decodeTrackerManifest(manifest(14, [user()]));
  assert.ok(plain);
  assert.equal('accountStatus' in elementAt(plain.users, 0), false);
  for (const bad of [
    {...user({disabled: true}), accountStatus: 'inProgress'},
    {...user(), accountStatus: 'active'},
    {...user(), accountStatus: 7}
  ]) {
    const decoded = decodeTrackerManifest(manifest(14, [bad]));
    assert.ok(decoded, 'an invalid account status does not refuse the file');
    assert.equal('accountStatus' in elementAt(decoded.users, 0), false);
  }
  assert.equal(decodeTrackerManifest(manifest(15, [user()])), undefined);
});

test('rolling back to v13 is refused while any user has accountStatus', () => {
  assert.deepEqual(rollbackManifestV14ToV13({version: 14, users: [{id: 'u1', disabled: false}]}), {
    version: 13,
    users: [{id: 'u1', disabled: false}]
  });
  assert.equal(
    rollbackManifestV14ToV13({version: 14, users: [{id: 'u1', disabled: false, accountStatus: 'inProgress'}]}),
    undefined
  );
  assert.equal(rollbackManifestV14ToV13({version: 13, users: []}), undefined);
  assert.deepEqual(rollbackManifestV13ToV12({version: 13, users: []}), {version: 12, users: []});
});

test('a backup of a v13 or v14 database verifies; a v15 one is refused', async () => {
  for (const version of [13, 14]) {
    const snapshot = await buildBackupSnapshot(
      manifest(version, [{...user(), accountStatus: 'inProgress'}]),
      '2026-12-16T10:00:00.000Z'
    );
    const verified = await verifyStoredBackupSnapshot(
      new TextEncoder().encode(snapshot.text),
      snapshot.filename,
      snapshot.integrityHash
    );
    assert.equal(verified.database.version, version);
  }
  const newer = await buildBackupSnapshot(manifest(15, [user()]), '2026-12-16T10:00:00.000Z');
  await assert.rejects(
    verifyStoredBackupSnapshot(new TextEncoder().encode(newer.text), newer.filename, newer.integrityHash)
  );
});

test('a status file keeps a valid accountStatus into the offline snapshot and drops an invalid one', async () => {
  const payload = organizationStatusPayload(system, [user()], 'ABC', new Date('2026-12-16T10:00:00.000Z'));
  assert.equal('accountStatus' in elementAt(payload.users, 0), false, 'the status file writer does not add it yet');
  const withStatus = {...payload, users: [{...elementAt(payload.users, 0), accountStatus: inProgressAccountStatus}]};
  const parsed = await parseOrganizationStatusPackage(
    JSON.stringify(await createOrganizationStatusPackage(withStatus))
  );
  assert.equal(elementAt(parsed.payload.users, 0).accountStatus, 'inProgress');
  assert.equal(elementAt(offlineSnapshotRecords(parsed.payload).users, 0).accountStatus, 'inProgress');
  const disabledRecord = {
    ...payload,
    users: [{...elementAt(payload.users, 0), disabled: true, accountStatus: inProgressAccountStatus}]
  };
  const sealed = await createOrganizationStatusPackage(disabledRecord);
  await assert.rejects(
    parseOrganizationStatusPackage(JSON.stringify(sealed)),
    /integrity check/,
    'the reader drops the invalid field, so the sealed hash no longer matches'
  );
  assert.equal('accountStatus' in elementAt(offlineSnapshotRecords(payload).users, 0), false);
});

function sourceFiles(directory: string): string[] {
  return readdirSync(directory, {withFileTypes: true}).flatMap(entry => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return sourceFiles(path);
    return ['.ts', '.tsx'].includes(extname(entry.name)) ? [path] : [];
  });
}

const appSources = () =>
  sourceFiles(join(root, 'app')).map(path => ({
    path: relative(root, path).split(sep).join('/'),
    code: readFileSync(path, 'utf8')
      .replace(/\/\*[\s\S]*?\*\//g, '')
      .replace(/\/\/.*$/gm, '')
  }));

/**
 * Every place in app/ that could give a record an account status, with the files allowed to do it today: the helper
 * module, the offline status-file view (copies it from a checked record), and the two decoders (manifest and
 * status file), which take it only through decodeAccountStatus. A new creator in any form shows up here.
 */
const statusHelper = 'app/domain/user-account-status.ts',
  statusDecoders = ['app/application/manifest-service.ts', 'app/organization-status-package.ts'],
  creatorPatterns = {
    names: /['"`]inProgress['"`]|inProgressAccountStatus|accountStatus\s*:/,
    assigns: /\.accountStatus\s*=(?!=)|\[\s*['"`]accountStatus['"`]\s*\]\s*=(?!=)/,
    decodes: /decodeAccountStatus\s*\(/,
    shorthand: /[{,]\s*accountStatus\s*[,}]/
  },
  creatorChecks: {kind: string; pattern: RegExp; allowed: string[]}[] = [
    {kind: 'names', pattern: creatorPatterns.names, allowed: [statusHelper, 'app/application/offline-snapshot.ts']},
    {kind: 'assigns', pattern: creatorPatterns.assigns, allowed: []},
    {kind: 'decodes', pattern: creatorPatterns.decodes, allowed: [statusHelper, ...statusDecoders]},
    {kind: 'shorthand', pattern: creatorPatterns.shorthand, allowed: statusDecoders}
  ];

function accountStatusCreators(): string[] {
  return appSources().flatMap(({path, code}) =>
    creatorChecks
      .filter(check => check.pattern.test(code) && !check.allowed.includes(path))
      .map(check => `${path} ${check.kind}`)
  );
}

test('the creator scan catches assignments, decoder calls and shorthand copies', () => {
  assert.match('user.accountStatus = status;', creatorPatterns.assigns);
  assert.match("user['accountStatus'] = status;", creatorPatterns.assigns);
  assert.doesNotMatch('user.accountStatus === status', creatorPatterns.assigns);
  assert.doesNotMatch('user.accountStatus !== undefined', creatorPatterns.assigns);
  assert.match('decodeAccountStatus(value, false)', creatorPatterns.decodes);
  assert.match('return {...user, accountStatus};', creatorPatterns.shorthand);
  assert.match('return {accountStatus, id};', creatorPatterns.shorthand);
  assert.doesNotMatch("import {decodeAccountStatus} from './x';", creatorPatterns.shorthand);
});

test('nothing creates an In Progress account status until applicationVersion reaches the manifest v14 minimum', () => {
  // The shared catalog is always stored as catalog v7, so only the minimum application version keeps a release that
  // predates manifest v14 from opening the share and dropping the status. The SAAR request lifecycle (a later change)
  // will be the first place that creates one, and it may land only with the version bump.
  assert.ok((compareApplicationVersions(minimumApplicationVersionForAccountStatus, '1.9.7') ?? 0) > 0);
  if ((compareApplicationVersions(applicationVersion, minimumApplicationVersionForAccountStatus) ?? -1) >= 0) return;
  assert.deepEqual(
    accountStatusCreators(),
    [],
    `Bump applicationVersion to ${minimumApplicationVersionForAccountStatus} or later before any code sets accountStatus.`
  );
});

test('a commit with an In Progress user requires a release that 1.9.7 is not', async () => {
  assert.equal(commitMinimumApplicationVersion([user()]), applicationVersion);
  const minimum = commitMinimumApplicationVersion([user(), user({id: 'u2', accountStatus: 'inProgress'})]);
  assert.ok((compareApplicationVersions(minimum, minimumApplicationVersionForAccountStatus) ?? -1) >= 0);
  assert.ok((compareApplicationVersions(minimum, applicationVersion) ?? -1) >= 0);
  const payload = await buildSystemCommitPayload([system], [user({accountStatus: 'inProgress'})], 's1', {
    hashState: async () => 'hash',
    buildCsv: () => 'csv'
  });
  assert.equal(payload.database.minimumApplicationVersion, minimum);
  assert.ok((compareApplicationVersions(payload.database.minimumApplicationVersion, '1.9.7') ?? 0) > 0);
  const cached = await new SystemCommitPayloadCache().get([system], [user({accountStatus: 'inProgress'})], 's1', {
    hashState: async () => 'hash',
    buildCsv: () => 'csv'
  });
  assert.equal(cached.database.minimumApplicationVersion, minimum);
  // The launcher holds the same floor.
  const launcher = readFileSync(join(root, 'portable-launcher', 'PortableClientCompatibility.cs'), 'utf8');
  assert.ok(
    launcher.includes(`MinimumApplicationVersionForAccountStatus = "${minimumApplicationVersionForAccountStatus}"`),
    'the launcher holds the same minimum application version'
  );
});

/**
 * Every `disabled:` value written in app/ that is not `false`, a type, or a copy of an existing record's `.disabled`.
 * Each must be listed here with its reason; a new disable path fails until it goes through disableUserPatch.
 */
const allowedDisabledWrites = new Set([
  'app/domain/user-account-status.ts disabled: true', // disableUserPatch itself
  'app/components/UserModal.tsx disabled: statusChange ? !user.disabled : user.disabled', // wrapped by disableUserPatch below
  'app/workflow-utils.ts disabled: disabledSaarFilename(filename)', // a SAAR file's state, not a user record
  'app/workflow-utils.ts disabled: true', // reactivation check: the recorded disable date, not a user record
  "app/application/user-compliance.ts disabled: 'Disabled'", // a label
  'app/components/OrganizationStatusModal.tsx disabled: disabledCount', // a count
  'app/application/new-saar-folder.ts disabled: UserRecord[]', // a match result's type: the disabled records found
  'app/application/new-saar-folder.ts disabled: same' // a match result, not a user record
]);

function disabledWrites(code: string): string[] {
  return [...code.matchAll(/(?<![.\w$])disabled\s*:\s*([^,}\n]+)/g)]
    .map(match => (match[1] ?? '').trim())
    .filter(
      value =>
        !/^(false|boolean|number|unknown)\b/.test(value) && !/^[A-Za-z_$][\w$]*(?:\.[\w$]+)*\.disabled\b/.test(value)
    );
}

test('the disabled-write scan catches new disable paths in any form', () => {
  assert.deepEqual(disabledWrites('const next = {...record, disabled: true};'), ['true']);
  assert.deepEqual(disabledWrites('return {...item, disabled: !wasActive, roles};'), ['!wasActive']);
  assert.deepEqual(disabledWrites('return {...item, disabled: shouldDisable};'), ['shouldDisable']);
  assert.deepEqual(disabledWrites('return {...u, disabled: false, email: user.disabled ? a : b};'), []);
  assert.deepEqual(disabledWrites('copy = {disabled: user.disabled, x: u.disabled ? 1 : 2};'), []);
});

test('every disabled write in app/ goes through disableUserPatch or is listed with its reason', () => {
  const writes = appSources().flatMap(({path, code}) =>
    disabledWrites(code).map(value => `${path} disabled: ${value}`)
  );
  assert.deepEqual(
    writes.filter(write => !allowedDisabledWrites.has(write)),
    []
  );
  const assignments = appSources()
    .filter(({code}) => /\.disabled\s*=(?!=)|\[\s*['"`]disabled['"`]\s*\]\s*=(?!=)/.test(code))
    .map(({path}) => path);
  assert.deepEqual(assignments, []);
  const page = readSource(join(root, 'app', 'page.tsx'), 'utf8'),
    modal = readSource(join(root, 'app', 'components', 'UserModal.tsx'), 'utf8');
  assert.match(page, /return\{\.\.\.disableUserPatch\(user\),changes:\[\.\.\.\(user\.changes\?\?\[\]\),change\]\}/);
  assert.match(page, /const record=disableUserPatch<UserRecord>\(\{id:uid\(\),/);
  assert.match(
    modal,
    /updated=clearComplianceNotificationHistory\(edited\.disabled\?disableUserPatch\(edited\):edited\)/
  );
});
