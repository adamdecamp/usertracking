import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {convertedToAuditNotice,readOnlyRecoveryFor} from '../app/application/read-only-recovery.ts';
import {decodeCachedMappingResponse} from '../app/infrastructure/portable-contracts.ts';

const page=readFileSync(new URL('../app/page.tsx',import.meta.url),'utf8');
const panel=readFileSync(new URL('../app/components/ReadOnlyRecoveryPanel.tsx',import.meta.url),'utf8');
const policy=readFileSync(new URL('../portable-launcher/LauncherPolicy.cs',import.meta.url),'utf8');

test('read-only recovery classifies failures into safe operator actions',()=>{
 assert.equal(readOnlyRecoveryFor('s','Startup verification',new Error('VPN shared folder is offline')).category,'availability');
 assert.equal(readOnlyRecoveryFor('s','Full Access',new Error('Another operator holds the exclusive editor lease')).category,'exclusive-access');
 assert.equal(readOnlyRecoveryFor('s','Startup verification',new Error('The database manifest checksum is invalid')).backupRestoreAvailable,true);
 assert.equal(readOnlyRecoveryFor('s','Startup verification',new Error('The audit hash chain is invalid')).backupRestoreAvailable,false);
 assert.equal(readOnlyRecoveryFor('s','Startup verification',new Error('The database requires a newer client version')).category,'compatibility');
 assert.equal(readOnlyRecoveryFor('s','Startup verification',new Error('The protected local workspace cannot be decrypted by this Windows account')).category,'local-workspace');
});

test('a system A.U.D.I.T. has saved is sent to A.U.D.I.T., never to a R.A.P.T.O.R. update that cannot open it',()=>{
 const storage=readFileSync(new URL('../portable-launcher/PortableStorage.cs',import.meta.url),'utf8');
 const message=/ConvertedToAuditEditionMessage = "([^"]+)";/.exec(storage)?.[1];
 assert.ok(message,'the launcher names the other edition');
 assert.match(storage,/if \(catalogVersion == AuditEditionCatalogVersion\) throw new InvalidDataException\(ConvertedToAuditEditionMessage\);\r?\n\s+if \(catalogVersion < 2 \|\| catalogVersion > 7\)/,'checked before the generic unsupported-version refusal');
 assert.match(storage,/internal const int AuditEditionCatalogVersion = 8;/);
 const recovery=readOnlyRecoveryFor('s','Startup verification',new Error(message));
 assert.equal(recovery.category,'other-edition');
 assert.equal(recovery.title,'Open This System in A.U.D.I.T.');
 assert.match(recovery.guidance,/Open the system in A\.U\.D\.I\.T\. instead/);
 assert.doesNotMatch(recovery.guidance,/update/i,'no R.A.P.T.O.R. release can open it, so updating is never suggested');
 assert.equal(recovery.backupRestoreAvailable,false,'restoring an older backup over it would throw away the A.U.D.I.T. rules');
 assert.equal(readOnlyRecoveryFor('s','Startup verification',new Error('The sharded database catalog uses an unsupported version.')).category,'compatibility','any other newer catalog still asks for an update');
});

test('startup names mapped folders A.U.D.I.T. has converted instead of letting them vanish',()=>{
 assert.equal(convertedToAuditNotice(['ALPHA']),'ALPHA was converted to A.U.D.I.T., the Multi-System Edition, which keeps per-system rules R.A.P.T.O.R. cannot read. R.A.P.T.O.R. does not open it, so those rules are never lost. Open it in A.U.D.I.T.');
 assert.match(convertedToAuditNotice(['ALPHA','BRAVO','CHARLIE']),/^ALPHA, BRAVO and CHARLIE were converted .* does not open them, .* Open them in A\.U\.D\.I\.T\.$/);
 assert.deepEqual(decodeCachedMappingResponse({lastSystemId:'',mappings:[],convertedToAudit:['ALPHA']}).convertedToAudit,['ALPHA']);
 assert.equal(decodeCachedMappingResponse({lastSystemId:'',mappings:[]}).convertedToAudit,undefined);
 assert.throws(()=>decodeCachedMappingResponse({mappings:[],convertedToAudit:[42]}),/invalid converted-folder list/);
 assert.match(page,/if\(sharedMappings\?\.convertedToAudit\?\.length\)notify\(convertedToAuditNotice\(sharedMappings\.convertedToAudit\),'warning',sharedMappings\.convertedToAudit\.length===1\?'Open This System in A\.U\.D\.I\.T\.':'Open These Systems in A\.U\.D\.I\.T\.'\)/);
});

test('forced read-only mode presents retry, verified-backup, and continue options',()=>{
 assert.match(panel,/Protected Read-Only Recovery/);
 assert.match(panel,/Restore Verified Backup/);
 assert.match(panel,/Continue In Read-Only/);
 assert.match(panel,/never bypasses database, audit-chain, application-version, or exclusive-editor protections/);
 assert.match(page,/activateReadOnlyRecovery\(target,'Startup storage verification failed\.'/);
 assert.match(page,/activateReadOnlyRecovery\(mappedSystemId,'Mapped-folder startup storage verification failed\.'/);
 assert.doesNotMatch(page,/System-switch startup storage verification failed/,'R.A.P.T.O.R. has one system, so there is no system switch');
 assert.match(page,/activateReadOnlyRecovery\(systemId,'Reconnection storage verification failed\.'/);
 assert.match(page,/activateReadOnlyRecovery\(systemId,'Switch to Full Access failed\.'/);
 assert.match(page,/readOnlyRecovery&&sessionState==='active'&&modal!=='restore'/);
});

test('backup inspection is read-only but restoration still requires Full Access and the exclusive lease',()=>{
 assert.match(policy,/action, "restore-drill"[\s\S]*?method, "POST"[\s\S]*?return true/);
 assert.match(policy,/action, "backups"[\s\S]*?StringComparison\.Ordinal/);
 assert.doesNotMatch(policy,/action, "restore"[\s\S]{0,100}return true/);
 assert.match(page,/if\(recovering\)[\s\S]*?upgradeLauncherSession\(\)[\s\S]*?acquireLease\(root,sessionId\)/);
 assert.match(page,/Verifying Restored Database And Audit Chain/);
 assert.match(page,/if\(recoveryLease\)await releaseLease/);
});
