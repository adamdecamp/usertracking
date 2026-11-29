import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {auditConversionRequest,RaptorSystemKeptError,raptorSystemKeptContext,raptorSystemKeptMessage} from '../app/application/edition-conversion.ts';
import {readOnlyRecoveryFor} from '../app/application/read-only-recovery.ts';
import {decodeStorageVerificationResponse} from '../app/infrastructure/portable-contracts.ts';

// Synthetic values only; no operational data.
const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
const hash='a'.repeat(64),verification={saved:'2026-11-29T00:00:00Z',backup:'2026-11-29T00:00:00Z',filename:'backup.json',auditEntries:3,auditHeadHash:hash,manifestSha256:hash};

test('converting a R.A.P.T.O.R. system is asked once, in plain terms, with Cancel keeping it read-only',()=>{
 const request=auditConversionRequest('Synthetic Test System');
 assert.equal(request.title,'Convert This System to A.U.D.I.T.?');
 assert.match(request.summary,/^Synthetic Test System was last saved by R\.A\.P\.T\.O\.R\./);
 assert.ok(request.items.some(item=>/R\.A\.P\.T\.O\.R\. no longer opens this system/.test(item)),'says what the operator gives up');
 assert.ok(request.items.some(item=>/Every user, evidence record, exception, and audit entry is kept/.test(item)));
 assert.ok(request.items.some(item=>/Cancel to keep it as a R\.A\.P\.T\.O\.R\. system and continue in Read-Only Access/.test(item)));
 assert.equal(request.confirmLabel,'Convert and Open Full Access');
 assert.match(auditConversionRequest().summary,/^This information system was last saved/);
});

test('a declined conversion, or a save the launcher refuses, reads as a choice, not a failure',()=>{
 const storage=read('../portable-launcher/PortableStorage.cs'),launcherMessage=/RaptorSystemNeedsConversionMessage = "([^"]+)";/.exec(storage)?.[1];
 assert.ok(launcherMessage);
 for(const message of [raptorSystemKeptMessage,launcherMessage]){
  const recovery=readOnlyRecoveryFor('s','Startup storage verification failed.',new Error(message));
  assert.equal(recovery.category,'other-edition');
  assert.equal(recovery.title,'Kept as a R.A.P.T.O.R. System');
  assert.equal(recovery.retryLabel,'Ask Again','retrying asks the question again');
  assert.equal(recovery.backupRestoreAvailable,false);
 }
 const kept=readOnlyRecoveryFor('s','Startup storage verification failed.',new RaptorSystemKeptError());
 assert.equal(kept.context,raptorSystemKeptContext,'a declined conversion is not described as a failed verification');
 const session=read('../app/storage-session.ts'),page=read('../app/page.tsx');
 assert.match(session,/if\(error instanceof RaptorSystemKeptError\)return\{detail:error\.message,audit:'skipped' as const,errorReport:'',message:error\.message\};\r?\n const detail=/,'nothing is written to the error report or audit log');
 assert.match(page,/setSessionMessage\(error instanceof RaptorSystemKeptError\?error\.message:message\);updateHealth\(systemId,error instanceof RaptorSystemKeptError\?\{status:'healthy',message:raptorSystemKeptHealth\}:\{status:'error',message:healthMessage\}\)/,'storage stays green: it was verified');
});

test('the launcher reports which edition last wrote the shared folder, and only those three answers are accepted',()=>{
 for(const sharedEdition of ['new','audit','raptor'] as const)assert.equal(decodeStorageVerificationResponse({...verification,sharedEdition}).sharedEdition,sharedEdition);
 assert.equal(decodeStorageVerificationResponse(verification).sharedEdition,undefined,'an older launcher that does not report it is still accepted');
 assert.throws(()=>decodeStorageVerificationResponse({...verification,sharedEdition:'other'}),/unknown shared edition/);
});

test('every Full Access verification asks before A.U.D.I.T. saves a R.A.P.T.O.R. system, and the launcher enforces it',()=>{
 const page=read('../app/page.tsx'),storage=read('../portable-launcher/PortableStorage.cs'),program=read('../portable-launcher/Program.cs'),policy=read('../portable-launcher/LauncherPolicy.cs');
 const fullAccessChecks=[...page.matchAll(/const verification=await verifyMappedStorageHealth\((\w+),(\w+),true,true\);await confirmAuditEdition\(\1,\2,verification\);/g)];
 assert.equal(fullAccessChecks.length,5,'startup, switch to Full Access, mapped folder, system switch, and reconnection');
 assert.equal(page.match(/verifyMappedStorageHealth\(\w+,\w+,true,true\)/g)?.length,5,'no Full Access verification skips the question');
 assert.match(page,/if\(verification\.sharedEdition!=='raptor'\|\|trackerWindow\(\)\.__trackerAccessMode!=='full'\)return;/,'Read-Only Access never asks');
 assert.match(page,/if\(!await requestConfirmation\(auditConversionRequest\(.*?\)\)\)throw new RaptorSystemKeptError\(\);\r?\n\s+await convertSharedSystemToAudit\(root\);\r?\n\s+warnAuditFailure\(await appendAudit\('EDITION CONVERSION:/);
 assert.match(storage,/internal const int AuditEditionCatalogVersion = 8;/);
 assert.match(storage,/var catalog = new Dictionary<string, object> \{ \{ "version", AuditEditionCatalogVersion \}/,'every shared write is an A.U.D.I.T. catalog');
 assert.match(storage,/if \(!convertEdition && String\.Equals\(SharedEdition\(manifest\), "raptor", StringComparison\.Ordinal\)\) throw new InvalidDataException\(RaptorSystemNeedsConversionMessage\);/,'an unconverted save is refused');
 assert.match(storage,/if \(String\.Equals\(SharedEdition\(manifestPath\), "raptor", StringComparison\.Ordinal\)\) throw new InvalidDataException\(RaptorSystemNeedsConversionMessage\);\r?\n\s+if \(File\.Exists\(manifestPath\)\)\r?\n\s+\{\r?\n\s+string catalogHash;/,'so is restoring a backup over one');
 assert.match(storage,/\{ "healthy", true \}, \{ "sharedEdition", SharedEdition\(manifestPath\) \}/);
 assert.match(program,/else if \(action == "convert-edition" && parts\[0\] == "POST"\) response = storage\.ConvertToAuditEdition\(systemId\);/);
 assert.doesNotMatch(policy,/convert-edition/,'not exempted, so converting needs Full Access and the exclusive editor lease');
});
