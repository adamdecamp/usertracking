import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';

import {requestRestore, RestoreCancelledError, restoredAnyway} from '../app/application/guided-restore.ts';
import {readOnlyRecoveryFor} from '../app/application/read-only-recovery.ts';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const panel = readSource(new URL('../app/components/ReadOnlyRecoveryPanel.tsx', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');

test('read-only recovery classifies failures into safe operator actions', () => {
  assert.equal(
    readOnlyRecoveryFor('s', 'Startup verification', new Error('VPN shared folder is offline')).category,
    'availability'
  );
  assert.equal(
    readOnlyRecoveryFor('s', 'Full Access', new Error('Another operator holds the exclusive editor lease')).category,
    'exclusive-access'
  );
  assert.equal(
    readOnlyRecoveryFor('s', 'Startup verification', new Error('The database manifest checksum is invalid'))
      .backupRestoreAvailable,
    true
  );
  assert.equal(
    readOnlyRecoveryFor('s', 'Startup verification', new Error('The audit hash chain is invalid'))
      .backupRestoreAvailable,
    false
  );
  assert.equal(
    readOnlyRecoveryFor('s', 'Startup verification', new Error('The database requires a newer client version'))
      .category,
    'compatibility'
  );
  assert.equal(
    readOnlyRecoveryFor(
      's',
      'Startup verification',
      new Error('The protected local workspace cannot be decrypted by this Windows account')
    ).category,
    'local-workspace'
  );
});

test('a shared database in a newer format is refused as needing an update, never opened and overwritten', () => {
  const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
  assert.match(
    storage,
    /if \(catalogVersion < 2 \|\| catalogVersion > 7\) throw new InvalidDataException\("The records catalog uses an unsupported version\."\);/
  );
  const recovery = readOnlyRecoveryFor(
    's',
    'Startup verification',
    new Error('The records catalog uses an unsupported version.')
  );
  assert.equal(recovery.category, 'compatibility');
  assert.equal(recovery.backupRestoreAvailable, false);
});

test('R.A.P.T.O.R. has no knowledge of other applications', () => {
  for (const path of [
    '../portable-launcher/PortableStorage.cs',
    '../app/application/read-only-recovery.ts',
    '../app/infrastructure/portable-contracts.ts',
    '../app/user-guide/page.tsx',
    '../README.md'
  ])
    assert.doesNotMatch(
      readSource(new URL(path, import.meta.url), 'utf8'),
      /A\.U\.D\.I\.T|AuditEdition|convertedToAudit/,
      path
    );
  assert.doesNotMatch(page, /A\.U\.D\.I\.T|convertedToAudit/);
});
test('forced read-only mode presents retry, verified-backup, and continue options', () => {
  assert.match(panel, /<p className="eyebrow">Start-Up<\/p>/);
  assert.match(panel, /Restore Verified Backup/);
  assert.match(panel, /Continue in Read-Only Access/);
  assert.match(
    panel,
    /Recovery still runs the records, audit log, and app version checks, and still requires Full Access/
  );
  assert.match(page, /activateReadOnlyRecovery\(target,'Startup storage verification failed\.'/);
  assert.match(page, /activateReadOnlyRecovery\(mappedSystemId,'Mapped-folder startup storage verification failed\.'/);
  assert.doesNotMatch(
    page,
    /System-switch startup storage verification failed/,
    'R.A.P.T.O.R. has one system, so there is no system switch'
  );
  assert.match(page, /activateReadOnlyRecovery\(systemId,'Reconnection storage verification failed\.'/);
  assert.match(page, /activateReadOnlyRecovery\(systemId,'Switch to Full Access failed\.'/);
  assert.match(page, /readOnlyRecovery&&sessionState==='active'&&modal!=='restore'/);
});

test('backup inspection is read-only but restoration still requires Full Access and the exclusive lease', () => {
  assert.match(policy, /action, "restore-drill"[\s\S]*?method, "POST"[\s\S]*?return true/);
  assert.match(policy, /action, "backups"[\s\S]*?StringComparison\.Ordinal/);
  assert.doesNotMatch(policy, /action, "restore"[\s\S]{0,100}return true/);
  assert.match(page, /if\(recovering\)[\s\S]*?upgradeLauncherSession\(\)[\s\S]*?acquireLease\(root,sessionId\)/);
  assert.match(page, /Checking the Restored Records and Audit Log/);
  assert.match(page, /if\(recoveryLease\)await releaseLease/);
});

test('records-file wording from the launcher still opens the records integrity recovery', () => {
  for (const message of [
    'Storage operation verify failed. InvalidDataException: The records file failed its SHA-256 integrity check.',
    'Storage operation verify failed. InvalidDataException: The records catalog is invalid.',
    'Storage operation verify failed. InvalidDataException: A records section is missing.'
  ])
    assert.equal(
      readOnlyRecoveryFor('s', 'Startup verification', new Error(message)).category,
      'database-integrity',
      message
    );
});

test('a missing records checksum is an integrity problem, not a stale Sync reference or an offline folder', () => {
  const launcher = readFileSync(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
  // FileNotFoundException would get the launcher's "stale Sync reference ... not a network failure" hint,
  // which sent this to the System Folder Is Unavailable panel.
  assert.match(launcher, /throw new InvalidDataException\("The records file integrity checksum is missing\."\)/);
  assert.match(launcher, /throw new InvalidDataException\(\s*"The selected folder does not contain/);
  assert.doesNotMatch(launcher, /throw new FileNotFoundException\("The records file integrity checksum is missing/);
});

test('guided recovery keeps the uncommitted changes and shows the records the check returns', () => {
  const restore = page.slice(
    page.indexOf('async function restoreBackup('),
    page.indexOf('async function verifyStorage(')
  );
  assert.match(restore, /recovering\?requestConfirmation:undefined/);
  // The restore is in the audit log before the check after it can fail.
  assert.ok(restore.indexOf('restoreAudit(') < restore.indexOf('verifyMappedStorageHealth('));
  // The local copy is written from the backup only outside guided recovery; there the complete check makes it.
  assert.match(restore, /if\(!recovering\)await writeSystemManifest\(/);
  assert.match(restore, /applyVerifiedSystemManifest\(systemId,verification\.manifest\)/);
  assert.match(restore, /if\(!recovering\)\{setSystems\(restoredSystems\)/);
});

test('guided recovery restores without the uncommitted changes only when the operator agrees', async () => {
  const refusal = new Error(
      'This backup cannot be combined with the changes on this computer that were not committed. Nothing was restored. The local copy failed its SHA-256 integrity check.'
    ),
    run = async (error: Error | null, answer: boolean) => {
      const sent: string[] = [];
      await requestRestore(
        async action => {
          sent.push(action);
          if (action.endsWith('&keep=local') && error) throw error;
          return new Response('{}');
        },
        'system-1',
        'a b.json.gz',
        async () => answer
      );
      return sent;
    },
    plain = 'restore?logical=system-1&file=a%20b.json.gz';
  assert.deepEqual(await run(null, false), [`${plain}&keep=local`]);
  assert.deepEqual(await run(refusal, true), [`${plain}&keep=local`, plain]);
  await assert.rejects(run(refusal, false), RestoreCancelledError);
  await assert.rejects(run(new Error('The system folder is unavailable.'), true), /unavailable/);
  assert.ok(
    readFileSync(new URL('../portable-launcher/PortableRecordsRepair.cs', import.meta.url), 'utf8').includes(
      refusal.message.split(' Nothing')[0]!
    ),
    'The launcher sends the sentence the page looks for.'
  );
  const behind =
    'The records in the system folder were restored, but the local copy on this computer could not be updated.';
  assert.equal(restoredAnyway(new Error(behind)), true);
  assert.equal(restoredAnyway(refusal), false);
  assert.ok(
    readFileSync(new URL('../portable-launcher/PortableRecordsRepair.cs', import.meta.url), 'utf8').includes(behind)
  );
});
