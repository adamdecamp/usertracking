import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {readPageSource} from './page-source.ts';

const page = readPageSource();
const styles = readSource(new URL('../app/globals.css', import.meta.url), 'utf8');
const sessionPanels = readSource(new URL('../app/components/SessionPanels.tsx', import.meta.url), 'utf8');
const directoryHeader = readSource(new URL('../app/components/DirectoryHeader.tsx', import.meta.url), 'utf8');
const operatorHeader = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8');
const dashboard = `${page}\n${operatorHeader}`;
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const operatorStorage = readSource(
  new URL('../portable-launcher/PortableOperatorDirectory.cs', import.meta.url),
  'utf8'
);
const workspaceReconciliation = readSource(
  new URL('../portable-launcher/PortableWorkspaceReconciliation.cs', import.meta.url),
  'utf8'
);
const portableEntry = readSource(new URL('../portable/src/main.tsx', import.meta.url), 'utf8');
const launcherSessionClient = readSource(
  new URL('../app/infrastructure/launcher-session-client.ts', import.meta.url),
  'utf8'
);

test('startup requires an explicit Read-Only or Full Access choice', () => {
  assert.match(sessionPanels, /Enter Your Full Name/);
  assert.match(sessionPanels, /verified your Windows account/);
  assert.match(page, /operatorFullName/);
  assert.match(page, /\/api\/operator-profile/);
  assert.match(page, /headers:launcherHeaders\(\{'Content-Type':'application\/json'\}\)/);
  assert.doesNotMatch(page, /headers:\{\.\.\.launcherHeaders\(\)/);
  assert.match(launcher, /operator identity can be registered only before choosing an access mode/);
  assert.match(sessionPanels, /Choose Your Access/);
  assert.match(page, /chooseAccessMode\('read-only'\)/);
  assert.match(page, /chooseAccessMode\('full'\)/);
  // Each choice says in plain words what it lets you do, who else can work, and the idle limit.
  assert.match(
    sessionPanels,
    /Look up users and compliance\. Others can view at the same time\. Closes after 15 idle minutes\./
  );
  assert.match(sessionPanels, /Add, change and Sync records\. One person at a time\. Checks the records first\./);
  assert.doesNotMatch(sessionPanels, /checksum|audit chain|exclusive editor/);
});

test('lease contention identifies the verified operator without exposing a session token', () => {
  assert.match(page, /leaseHolderMessage/);
  assert.match(page, /Full Access is currently held by/);
  assert.match(operatorStorage, /public string LeaseHolder\(string systemId\)/);
  assert.match(operatorStorage, /"actor", holder/);
  assert.doesNotMatch(operatorStorage.slice(operatorStorage.indexOf('public string LeaseHolder')), /sessionId/);
  assert.match(operatorHeader, /Operator Directory/);
  assert.match(launcher, /storage\.ReadOperators\(systemId\)/);
});

test('Read-Only sessions never acquire or renew the editor lease', () => {
  assert.match(page, /if\(accessMode==='read-only'\)\{[\s\S]*?setSessionState\('active'\)/);
  assert.match(page, /if\(!root\|\|accessMode!=='full'\|\|leaseRenewPending\.current\|\|protectedWork\)return/);
  assert.match(
    page,
    /if\(accessMode==='full'\)\{const lease=await acquireLease\(root,sessionId\);if\(!lease\.acquired\)/
  );
});

test('the dashboard can switch between Read-Only and Full Access without restarting', () => {
  assert.match(page, /async function switchAccessMode\(\)/);
  assert.match(operatorHeader, /Switch to Read-Only Access/);
  assert.match(operatorHeader, /Switch to Full Access/);
  assert.match(page, /upgradeLauncherSession\(\)/);
  assert.match(page, /downgradeLauncherSession\(\)/);
  assert.match(launcher, /path == "\/api\/session-upgrade"/);
  // Full Access offers the switch beside its badge; Read-Only Access offers it in its banner.
  assert.match(
    operatorHeader,
    /\{props\.accessMode==='full'&&!snapshot&&props\.onSwitchAccess&&<button type="button" className="access-mode-switch" disabled=\{props\.switchAccessDisabled\} onClick=\{props\.onSwitchAccess\}>Switch to Read-Only Access<\/button>\}/
  );
});

test('Full Access requires startup integrity verification and safely falls back to Read-Only', () => {
  assert.match(page, /verifyMappedStorageHealth\(root,target,true,'quick'\)/);
  assert.match(page, /verifyMappedStorageHealth\(h,mappedSystemId,true,true\)/);
  assert.match(page, /verifyMappedStorageHealth\(root,systemId,true,'quick'\)/);
  assert.match(
    page,
    /Full Access was not opened because the start-up check failed\. Read-Only Access remains available\./
  );
  assert.match(page, /trackerWindow\(\)\.__trackerAccessMode='read-only'/);
});

test('Read-Only controls expose lookup without mutation workflows', () => {
  assert.match(dashboard, /props\.canWrite&&<button[\s\S]{0,300}props\.onSync/);
  assert.match(
    directoryHeader,
    /props\.canWrite&&<>[\s\S]{0,200}props\.onSnapshot[\s\S]{0,200}props\.onExport[\s\S]{0,200}props\.onAdd/
  );
  assert.match(page, /system\.archived\|\|trackerWindow\(\)\.__trackerAccessMode==='read-only'/);
  // The Due, Overdue and Missing figures filter the directory in every access mode; only Full Access can contact.
  assert.match(
    page,
    /function showStatus\(state:NotificationState\)\{resetFilters\(\);setAccountFilter\(activeOnlyAccountFilter\);setStatusFilter\(state\);/
  );
});

test('portable requests carry an authenticated launcher session and the launcher rejects Read-Only mutations', () => {
  assert.match(launcherSessionClient, /headers\.set\('X-RAPTOR-Session-Token'/);
  assert.match(launcherSessionClient, /headers\.set\('X-RAPTOR-Lease-Session'/);
  assert.match(launcher, /SessionTokenMatches\(presentedToken\)/);
  assert.match(launcher, /OpenSession\(mode\)/);
  assert.match(launcher, /DowngradeSessionAndReleaseLeases\(\)/);
  assert.match(launcher, /ReadOnlyStorageActionAllowed\(action, parts\[0\]\)/);
  assert.match(launcher, /Read-Only Access cannot modify the mapped information system/);
  assert.match(policy, /action, "audit-batch"/);
  assert.match(policy, /action, "manifest"/);
  assert.match(launcher, /CreateSessionToken\(\)/);
  assert.match(launcher, /#session=/);
  assert.match(portableEntry, /history\.replaceState\(null,'',`\$\{location\.pathname\}\$\{location\.search\}`\)/);
  assert.match(portableEntry, /X-RAPTOR-Session-Token/);
  assert.match(portableEntry, /portableWindow\.__portableHost=true;[\s\S]*?loadLauncherSessionToken\(\)/);
  // A passing failure to read the verified operator is retried; if it never succeeds the application does not open.
  assert.match(portableEntry, /for\(let attempt=1;attempt<=sessionUserAttempts;attempt\+\+\)/);
  assert.match(
    portableEntry,
    /if\(response\.status<500\)return ?'refused';?/,
    'an expired or refused session is not retried'
  );
  assert.match(
    portableEntry,
    /if\(identity==='unreachable'&&!guide\)\{root\.render\(<LauncherUnreachable\/>\);return\}/
  );
  assert.match(
    portableEntry,
    /if\(typeof identity==='object'\)\{[^}]*installPortableLifecycle\(\)\}/,
    'the heartbeat starts only with a verified operator'
  );
});

test('every protected mutation is authorized by the backend lease owner', () => {
  assert.match(launcher, /StorageActionRequiresLease\(action, parts\[0\]\)/);
  // The fenced check runs once per request, after queueing; before it, the lease held in memory must match.
  assert.match(
    launcher,
    /StorageActionRequiresLease\(action, parts\[0\]\) && !storage\.HoldsLease\(systemId, leaseSession\)/
  );
  assert.match(
    launcher,
    /!\(LauncherPolicy\.LeaseCheckReadsFence\(action, parts\[0\]\) \? storage\.OwnsLease\(systemId, leaseSession\) : storage\.HoldsLease\(systemId, leaseSession\)\)/
  );
  assert.match(launcher, /storage\.MapForFullSession\(systemId, pending\.Path, leaseSession\)/);
  assert.match(launcher, /The exclusive Full Access lease is missing or is owned by another session/);
  assert.match(storage, /public bool OwnsLease\(string systemId, string sessionId\)/);
  assert.match(storage, /public bool MapForFullSession\(string systemId, string path, string sessionId\)/);
  assert.match(policy, /String\.Equals\(action, "lease-release", StringComparison\.Ordinal\)/);
  assert.match(launcher, /The Full Access session ended while this operation was waiting to begin/);
});

test('clean-install folder mapping does not require a pre-existing mapped workspace', () => {
  assert.match(policy, /StorageActionUsesOperationReceipt/);
  assert.match(policy, /action, "select"[\s\S]*?action, "select-readonly"/);
  assert.doesNotMatch(policy, /"forget"/, 'R.A.P.T.O.R. keeps one mapping, so there is no forget route');
  assert.match(
    launcher,
    /operationReceiptEnabled = mutation && LauncherPolicy\.StorageActionUsesOperationReceipt\(action\)/
  );
  assert.match(
    launcher,
    /if \(operationReceiptEnabled && !String\.IsNullOrWhiteSpace\(operationId\) && storage\.TryReplayOperation/
  );
  // The receipt is saved after success (RecordStorageSuccess, PortableCommitJobTray.cs); ReceiptText leaves only the
  // times of a lease-acquire answer out of it.
  assert.match(
    launcher,
    /RecordStorageSuccess\(\s*systemId,\s*action,\s*operationReceiptEnabled \? operationId : null,/
  );
  assert.match(
    readSource(new URL('../portable-launcher/PortableCommitJobTray.cs', import.meta.url), 'utf8'),
    /if \(!String\.IsNullOrWhiteSpace\(operationId\)\) storage\.SaveOperationReceipt\(systemId, operationId, action, requestSha256, PortableStorage\.ReceiptText\(action, response\)\);/
  );
  assert.match(launcher, /Program\.WriteLocalError\("Windows launcher storage operation "/);
});

test('Read-Only mapping avoids shared-folder initialization and all session boundaries are audited', () => {
  const mapReadOnly = storage.slice(
    storage.indexOf('public void MapReadOnly'),
    storage.indexOf('public string CachedMappings')
  );
  assert.doesNotMatch(mapReadOnly, /MigrateSupportDirectories|EnsureOrganizationDocumentFolders|ProbeMappedFolder/);
  assert.match(page, /READ-ONLY SESSION START/);
  assert.match(page, /READ-ONLY SESSION END: inactivity timeout after 15 minutes/);
  assert.match(page, /READ-ONLY SESSION END: operator logoff/);
  assert.match(storage, /audit-chain\.lock/);
});

test('the dashboard opens the selected protected local workspace in File Explorer', () => {
  assert.match(dashboard, /Open Local Copy Folder/);
  assert.match(page, /portableRequest\(root,'workspace-open',\{method:'POST'\}\)/);
  assert.match(
    launcher,
    /action == "workspace-open"[\s\S]*?LocalWorkspacePath\(systemId\)[\s\S]*?Process\.Start\("explorer\.exe"/
  );
});

test('Full Access User Record evidence controls open the verified folder location instead of a browser preview', () => {
  assert.match(page, /async function openEvidenceLocation\(user:UserRecord,artifact:Artifact\)/);
  assert.match(
    page,
    /portableRequest\(root,`file-location\?path=\$\{encodeURIComponent\(path\)\}`,\{method:'POST'\}\)/
  );
  assert.match(page, />Open File Location<\/button>/);
  assert.doesNotMatch(page, /onPreview=\{\(user,artifact\)=>void openEvidence\(/);
  assert.match(styles, /access-mode-badge\.read-only\) \.artifact-card>button\{display:none\}/);
  assert.doesNotMatch(
    policy,
    /String\.Equals\(action, "file-location", StringComparison\.Ordinal\) && String\.Equals\(method, "POST", StringComparison\.Ordinal\)\) return true/
  );
  assert.match(
    policy,
    /String\.Equals\(action, "error-report", StringComparison\.Ordinal\) && String\.Equals\(method, "POST", StringComparison\.Ordinal\)\) return true/
  );
  assert.match(
    launcher,
    /action == "file-location"[\s\S]*?EvidenceLocation\(systemId,[\s\S]*?explorer\.exe[\s\S]*?\/select/
  );
});

test('blocked sessions always offer a safe exit that preserves recovery state', () => {
  assert.match(
    sessionPanels,
    /state==='blocked'&&<button type="button" onClick=\{\(\)=>void onEndSession\(\)\}>End Session Safely<\/button>/
  );
  assert.match(page, /async function endBlockedSession\(\)[\s\S]*?backup-failed[\s\S]*?shutdown-ready/);
});

test('the live JSON database has an independently verified SHA-256 sidecar', () => {
  assert.match(page, /manifestChecksumFilename=checksumFilename\(manifestFilename\)/);
  assert.match(page, /verifyBrowserManifestChecksum\(directory,text\)/);
  assert.match(page, /writeTextFile\(operational,manifestChecksumFilename/);
  assert.match(storage, /ManifestChecksumFilename = ManifestFilename \+ "\.sha256"/);
  assert.match(storage, /WriteManifestChecksum\(manifest, destinationHash, transaction\)/);
  assert.match(storage, /VerifyManifestChecksum\(manifestPath, false\)/);
  assert.match(storage, /records file failed its SHA-256 integrity check/i);
});

test('the local working database is Windows-user protected and publication is journaled', () => {
  assert.match(
    storage,
    /ProtectedData\.Protect\(clear, LocalWorkspaceEntropy\(purpose\), DataProtectionScope\.CurrentUser\)/
  );
  assert.match(workspaceReconciliation, /HardenLocalWorkspaceAcl\(workspace\)/);
  assert.match(storage, /WritePublicationJournal\(workspaceRoot, "prepared"/);
  assert.match(storage, /WritePublicationJournal\(workspaceRoot, "evidence-verified"/);
  assert.match(storage, /WritePublicationJournal\(workspaceRoot, "manifest-committed"/);
  assert.match(storage, /DeletePublicationJournal\(workspaceRoot\)/);
});

test('backend schema validation runs before local or shared database writes', () => {
  assert.match(storage, /SaveSystemState[\s\S]*?ValidateDatabaseObject\(database\)/);
  assert.match(storage, /PublishWorkspace[\s\S]*?ValidateDatabaseObject\(requestedDatabase\)/);
  assert.match(storage, /duplicate system ID/);
  assert.match(storage, /user references an unknown information system/);
  assert.match(storage, /Document record contains an invalid SHA-256 value/);
  assert.match(storage, /Document record contains an invalid stored path/);
});
