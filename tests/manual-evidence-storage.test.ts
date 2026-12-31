import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {readPageSource} from './page-source.ts';

const page = readPageSource();
const directoryHeader = readSource(new URL('../app/components/DirectoryHeader.tsx', import.meta.url), 'utf8');
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const storageRequest = readSource(
  new URL('../app/infrastructure/portable-storage-request.ts', import.meta.url),
  'utf8'
);
const identityReview = readSource(new URL('../app/components/SyncIdentityReview.tsx', import.meta.url), 'utf8');
const store = page.slice(
  page.indexOf('type StoredEvidenceResult'),
  page.indexOf('function ensureBrowserOrganizationDocumentFolders')
);
assert.ok(store.length > 1000, 'the manual evidence storage functions were found');

test('manual evidence storage uses bounded stages instead of one composite two-minute timer', () => {
  const artifact = store.slice(store.indexOf('async function storeEvidenceArtifact'));
  assert.doesNotMatch(artifact, /withOperationTimeout/);
  assert.doesNotMatch(artifact, /standardArtifactFile/);
  assert.match(store, /evidence-pdf\?organization=/);
  assert.match(store, /pdfUploadBytes=new Uint8Array\(inspected\.pdfBytes\.byteLength\)/);
  assert.match(storageRequest, /stage==='evidence'\|\|stage==='evidence-pdf'\|\|stage==='file'\?5\*60\*1000/);
});

test('a late portable write is reconciled from its exact path and SHA-256 receipt', () => {
  assert.match(store, /reconcilePortableEvidenceWrite/);
  assert.match(store, /reconcilePortablePdfEvidenceWrite/);
  assert.match(store, /error instanceof PortableRequestTimeoutError/);
  assert.match(store, /if\(reconciled\)return reconciled/);
  assert.match(launcher, /action == "evidence-status" && parts\[0\] == "GET"/);
  assert.match(launcher, /action == "evidence-pdf-status" && parts\[0\] == "GET"/);
  assert.match(policy, /!String\.Equals\(action, "evidence-status", StringComparison\.Ordinal\)/);
  assert.match(storage, /public string VerifyStoredEvidence/);
  assert.match(storage, /public string VerifyStoredEvidencePdf/);
  assert.match(storage, /bool stored = String\.Equals\(actual, expected, StringComparison\.OrdinalIgnoreCase\)/);
});

test('portable manual PDF uploads are compressed by the Windows launcher instead of the browser', () => {
  assert.match(launcher, /action == "evidence-pdf" && parts\[0\] == "POST"/);
  assert.match(storage, /public string StoreEvidencePdf/);
  assert.match(storage, /LocalPerformanceCacheDirectory\(Root\(systemId\), "Manual Evidence Staging"\)/);
  assert.match(storage, /root = LocalEvidenceRoot\(systemId\)/);
  assert.match(storage, /archive\.CreateEntry\(pdfName, CompressionLevel\.Optimal\)/);
  assert.match(storage, /ValidateEvidenceZip\(output, zipName\)/);
  const portableBranch = store.slice(
    store.indexOf('if(isPortableRoot(root))'),
    store.indexOf('const compressed=alreadyCanonical')
  );
  assert.doesNotMatch(portableBranch, /zipFiles\(/);
});

test('missing supporting evidence does not change the single-SAAR storage path', () => {
  const addUser = page.slice(page.indexOf('function AddUser'), page.indexOf('function UserModal'));
  assert.match(
    addUser,
    /const uploaded=fileKinds\.flatMap\(kind=>\{const file=uploads\[kind\];return file\?\[\{kind,file\}\]:\[\]\}\)/
  );
  assert.match(
    addUser,
    /for\(const\{kind,file\} of uploaded\)\{beforeStore\(\);artifacts\.push\(await storeEvidenceArtifact/
  );
  assert.match(addUser, /missing evidence override/);
});

test('manual disable stores a disabled-name SAAR now and archives it with the other files at Session Commit', () => {
  assert.match(
    store,
    /canonicalZipName=manualEvidenceTarget\(user,kind,\{filename:source\.name,pdfName:inspected\.pdfName\},disabledSaar\)/
  );
  assert.match(
    readSource(new URL('../app/filename-utils.ts', import.meta.url), 'utf8'),
    /disabledSaar:canonicalArtifactKind\(kind\)==='SAAR'&&disabledSaar/
  );
  assert.doesNotMatch(
    page,
    /async function storeAndArchiveDisabledSaar/,
    'the upload is no longer moved to the SAAR Archive while the operator waits'
  );
  assert.match(
    page,
    /if\(saar\)\{beforeStore\(\);replacements\.set\('SAAR',await storeEvidenceArtifact\(root,draft,'SAAR',saar,'Manual Update',disabling\)\)/
  );
  assert.match(page, /moves=disabling\?\[newPendingEvidenceMove\('archive-user',draft,currentActor\(\)\)\]/);
  assert.match(page, /queued its evidence files for the organization Archive at the next Commit/);
});

test('manual re-enable queues the newest disabled SAAR to return to the active folder at Session Commit', () => {
  assert.match(page, /async function restoreDisabledSaarForReactivation/);
  assert.match(page, /disabledSaarFilename\(artifact\.filename\)/);
  assert.match(
    page,
    /sort\(\(left,right\)=>parseDate\(right\.filename\)!\.getTime\(\)-parseDate\(left\.filename\)!\.getTime\(\)\)\[0\]/
  );
  assert.match(
    page,
    /target=preserveEvidenceExtension\(located\.path,filename\)/,
    'a disabled SAAR stored as a plain PDF keeps its .pdf extension'
  );
  assert.match(
    page,
    /relocateUserEvidenceFile\(root,located\.path,located\.ref,user,'SAAR',target,'',undefined,answers\)/
  );
  assert.match(page, /restoreQueued=reactivating&&!replacements\.has\('SAAR'\)/);
  assert.match(page, /restoreQueued\?\[newPendingEvidenceMove\('restore-saar',draft,currentActor\(\)\)\]/);
  assert.match(
    page,
    /restoreSaar:user=>storage\.restoreDisabledSaarForReactivation\(root,user,answers\)/,
    'Session Commit performs the restore'
  );
  assert.doesNotMatch(
    page,
    /restoredDisabledSaar=await restoreDisabledSaarForReactivation/,
    'the restore no longer runs while the operator waits'
  );
});

test('encrypted evidence requires the complete filename gate in manual storage and Sync', () => {
  assert.match(store, /validateReadableOrStrictEncryptedEvidence\(inspected,source\.name,sourcePath/);
  assert.match(store, /last:user\.last,first:user\.first,organization:user\.organization,kind/);
  assert.match(page, /const activeSaarEvidence=scanResult\.evidence\.filter\(item=>!item\.encryptedPdf/);
  assert.match(page, /const emailAdmission=saarEmailAdmission\(emailResult\)/);
  assert.match(page, /if\(!emailAdmission\.allowed\)/);
  assert.match(page, /emailRequired:!emailAdmission\.missingOfficialEmail/);
  assert.match(page, /missingOfficialEmail:emailAdmission\.missingOfficialEmail/);
  assert.match(identityReview, /readOnly=\{!item\.missingOfficialEmail\}/);
  assert.match(identityReview, /Official Email Missing/);
  assert.match(page, /missingEmailUsers=newDiscoveries\.filter\(item=>!failedNewUserIds\.has\(item\.record\.id\)/);
  assert.match(directoryHeader, /aria-label="Official Email Filter"/);
  assert.match(page, /emailFilter==='Official Email missing'/);
});

test('User Directory can directly isolate records with a missing SAAR', () => {
  assert.match(directoryHeader, /aria-label="SAAR Status Filter"/);
  assert.match(directoryHeader, /<option value="SAAR missing">SAAR Missing<\/option>/);
  assert.match(page, /\.filter\(u=>matchesSaarFilter\(u,saarFilter,asOf\)\)/);
  assert.match(page, /setSaarFilter\('All SAAR statuses'\)/);
  assert.match(page, /SAAR \$\{saarFilter\}/);
});
