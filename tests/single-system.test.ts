import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {
  changedLocalCopyNotice,
  droppedMappingsNotice,
  otherLocalCopyNotice
} from '../app/application/read-only-recovery.ts';
import {decodeCachedMappingResponse, decodeSelectedFolderResponse} from '../app/infrastructure/portable-contracts.ts';
import {notificationSummary, withoutTitle} from '../app/notification-summary.ts';
import {readPageSource} from './page-source.ts';

// R.A.P.T.O.R. is purpose-made for one information system: set up once, then edited, never added to, switched, archived, or deleted.
const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const page = readPageSource(),
  header = read('../app/components/OperatorDashboardHeader.tsx'),
  systemsWindow = read('../app/components/SystemsModal.tsx');

test('the header names the one system and offers Set Up or Edit, never a system picker or archive view', () => {
  assert.doesNotMatch(header, /<select aria-label="Information System"/);
  assert.match(header, /<h2 className="system-name">\{props\.system\?\.name\?\?'No System Set Up'\}<\/h2>/);
  assert.match(header, /\{props\.system\?'Edit System':'Set Up System'\}/);
  assert.doesNotMatch(header, /Archived Systems|onSelectSystem|onArchivedSystems/);
  assert.match(header, /Unarchive Evidence/, 'restoring archived evidence is a different feature and stays');
});

test('the system window sets the one system up once, then edits it; it cannot add, archive, or delete', () => {
  assert.match(systemsWindow, /<h2>Set Up Your Information System<\/h2>/);
  assert.match(
    systemsWindow,
    /setSystems\(\[\{id,name:cleanName,type:cleanType,organization:cleanOrg,archived:false\}\]\)/,
    'setting up replaces, never appends'
  );
  assert.match(systemsWindow, /SET UP SYSTEM:/);
  assert.match(systemsWindow, /<h2>Edit System<\/h2>/);
  for (const removed of [/Add System/, /Archive System/, /Unarchive/, /Delete System/, /systems\.map\(/])
    assert.doesNotMatch(systemsWindow, removed);
  assert.match(
    page,
    /<SystemsModal system=\{system\} setSystems=\{setSystems\} folderName=\{system\?folderNames\[system\.id\]:undefined\} onMap=\{systemId=>void mapFolder\(systemId\)\} onReplace=\{systemId=>\{setModal\(null\);void mapFolder\(systemId,\{replace:true\}\)\}\} onEdit=\{updateInformationSystem\}\/>/
  );
  assert.match(systemsWindow, /onClick=\{\(\)=>onReplace\(system\.id\)\}>Use a Different System Folder<\/button>/);
  assert.match(
    page,
    /updated:SystemRecord=\{\.\.\.previous,name,type,organization,archived:false,/,
    'an edit never archives the system'
  );
});

test('a new workstation can set up its first system in Full Access before any folder is mapped', () => {
  assert.match(
    header,
    /\{props\.accessMode==='full'&&<button disabled=\{props\.syncRunning\} onClick=\{\(\)=>runMenuAction\(props\.onManageSystems\)\}>\{props\.system\?'Edit System':'Set Up System'\}<\/button>\}/,
    'not gated on an active (mapped) session'
  );
  assert.match(
    page,
    /if\(!current\)throw new Error\('Set up the information system first \(User Administration → Set Up System\), or select a folder that already contains a system\.'\)/
  );
});

test('moving to another system asks first and never points the current workspace at the other folder', () => {
  const start = page.indexOf('async function mapFolder('),
    mapping = page.slice(start, page.indexOf('async function scan(', start));
  assert.ok(start >= 0);
  assert.match(
    mapping,
    /if\(!\(?await requestConfirmation\(\{title:'Open a Different System Folder\?'/,
    'Full Access asks before anything happens'
  );
  assert.match(
    mapping,
    /await publishSystemWorkspace\(leavingRoot,leaving\.id,systems,users\),89\+leaving\.name\.length\);warnAuditFailure\(await appendAudit\(`SYSTEM FOLDER CHANGE: pending changes/,
    'pending changes are published before a folder is chosen'
  );
  assert.match(
    mapping,
    /const storageId=leaving\?uid\(\):targetSystemId\|\|uid\(\)/,
    'the new folder is mapped under a fresh key'
  );
  assert.match(
    mapping,
    /if\(!readOnly\)throw new Error\(`This folder belongs to \$\{stored\.name\}, not \$\{current\.name\}\. To open \$\{stored\.name\} instead, use User Administration → Edit System → Use a Different System Folder\.`\)/,
    'the ordinary Map Folder never swaps systems in Full Access'
  );
  assert.match(
    mapping,
    /if\(!\(?await requestConfirmation\(\{title:`Open \$\{stored\.name\} Instead\?`/,
    'Read-Only, which writes nothing, asks and then switches'
  );
  assert.match(
    mapping,
    /SYSTEM FOLDER CHANGE: this computer now opens \$\{stored\.name\} instead of \$\{replaced\.name\}/
  );
  assert.match(
    mapping,
    /h=\{\.\.\.h,name:confirmed\.folderName\?\?h\.name\}\}accepted=true;unconfirmedChange=undefined\};/,
    'a folder counts as accepted only once every check has passed and the launcher has confirmed it'
  );
  assert.match(
    mapping,
    /showOperationalError\('System folder mapping failed\.',error,mappedSystemId\|\|targetSystemId\):undefined;if\(!accepted\)\{/,
    'a refused folder leaves the open session mapped, with Sync and Commit still available'
  );
  assert.ok(
    mapping.indexOf('if(!accepted){') < mapping.indexOf("setSessionState('unmapped')"),
    'the refusal returns before the session is marked unmapped'
  );
  assert.match(
    mapping,
    /mappedSystemId=stored\.id;nextSystems=\[stored\];nextUsers=existing\.users\.filter\(u=>u\.systemId===stored\.id\);/,
    'only the one system remains'
  );
});

test('a chosen folder is only inspected until the app accepts it, so a refusal or Cancel changes nothing', () => {
  const program = read('../portable-launcher/Program.cs'),
    policy = read('../portable-launcher/LauncherPolicy.cs');
  const select = program.slice(
    program.indexOf('if (action == "select" && parts[0] == "POST")'),
    program.indexOf('else if (action == "select-confirm"')
  );
  assert.doesNotMatch(select, /MapForFullSession|MapReadOnly/, 'picking a folder maps nothing');
  assert.match(
    select,
    /storage\.InspectFolderManifest\(selected\), selection = RememberFolderSelection\(systemId, selected, false\)/
  );
  assert.match(
    select,
    /storage\.InspectFolderManifest\(selected\), selection = RememberFolderSelection\(systemId, selected, true\)/
  );
  assert.match(
    program,
    /else if \(action == "select-confirm" && parts\[0\] == "POST"\) \{ PendingFolderSelection pending = TakeFolderSelection\(QueryValue\(target, "selection"\), systemId\);/
  );
  assert.match(
    program,
    /if \(!pending\.ReadOnly && !String\.Equals\(SessionAccessMode\(\), "full", StringComparison\.Ordinal\)\)/,
    'a Read-Only session cannot confirm an editing map'
  );
  assert.match(policy, /String\.Equals\(action, "select-confirm", StringComparison\.Ordinal\)\) return false;/);
  const start = page.indexOf('async function mapFolder('),
    mapping = page.slice(start, page.indexOf('async function scan(', start));
  assert.match(mapping, /pendingSelection=selection\.selection;/);
  assert.ok(
    mapping.indexOf('await confirmFolder();') > mapping.indexOf('Open ${stored.name} Instead?'),
    'confirmed only after the mismatch checks and their confirmation'
  );
  assert.ok(
    mapping.indexOf('await confirmFolder();') < mapping.indexOf('systemRoots().delete(replaced.id)'),
    'and before anything is switched'
  );
  assert.ok(
    mapping.indexOf('SYSTEM FOLDER CHANGE: this computer now opens') < mapping.indexOf('await confirmFolder();'),
    'the change is recorded in the log of the system being left, before confirming re-points its mapping'
  );
  assert.match(
    mapping,
    /if\(!current\)throw new Error\('Set up the information system first[^']*'\);await confirmFolder\(\);mappedSystemId=current\.id/
  );
});

test('a system an earlier release archived opens as active, since there is no way to unarchive it', () => {
  const decoder = read('../app/application/manifest-service.ts');
  assert.match(decoder, /typeof s\.archived!=='boolean'\)return;/, 'a malformed flag is still refused');
  assert.match(
    decoder,
    /systems\.push\(\{id:s\.id,name:s\.name,type:s\.type,organization:s\.organization,archived:false,/,
    'every loaded system is active, so its users are shown and its records editable'
  );
});

test('the User Guide describes how the one system is changed, and no system filter', () => {
  const guide = read('../app/user-guide/page.tsx');
  assert.doesNotMatch(
    guide,
    /mapping another folder replaces it/,
    'Full Access Map System Folder refuses another system'
  );
  assert.doesNotMatch(read('../README.md'), /mapping another folder replaces it/);
  assert.match(guide, /<b>User Administration → Edit System → Use a Different System Folder<\/b>/);
  assert.doesNotMatch(guide, /Filter by system/, 'the directory has no system filter');
});

test('on-screen and report wording names one system', () => {
  assert.match(read('../app/components/DirectoryHeader.tsx'), /'No Information System Set Up'/);
  assert.match(read('../app/compliance-report.ts'), /text\(`Information System: \$\{/);
  assert.match(read('../app/components/MessageAutomation.tsx'), /Map the system folder before opening this draft/);
});

test('editing a system without a time zone keeps it unset unless one is chosen', () => {
  assert.match(
    systemsWindow,
    /setEditTimeZone\(current\.timeZone\?\?''\)/,
    'the form starts unset instead of pre-filling this computer’s zone'
  );
  assert.match(systemsWindow, /timeZone:editTimeZone\|\|undefined/);
  assert.match(
    systemsWindow,
    /unsetLabel=\{system\.timeZone\?undefined:'Not Set \(using each computer’s time zone\)'\}/,
    'a zone, once set, cannot be cleared here'
  );
  assert.match(
    read('../app/components/TimeZonePrompt.tsx'),
    /\{unsetLabel!==undefined&&<option value="">\{unsetLabel\}<\/option>\}/
  );
});

test('reports and notices always cover the one system', () => {
  const report = read('../app/components/ComplianceReportModal.tsx'),
    notices = read('../app/components/MessageAutomation.tsx');
  assert.doesNotMatch(report, /<h3>Information Systems<\/h3>|toggle\(system\.id/);
  assert.match(report, /systemIds=\(defaults\.length\?defaults:systems\.map\(system=>system\.id\)\)\.slice\(0,1\)/);
  assert.doesNotMatch(notices, /All Active Systems|setSys\(/);
  assert.match(notices, /const sys=initialSystem,/);
});

test('a second local copy that may hold changes or files is named to the operator, with what happens next', () => {
  const folder = 'C:\\Users\\sample\\AppData\\Local\\InformationSystemUserTracker\\Local Workspaces\\0123',
    text = otherLocalCopyNotice(folder);
  // Only the first line shows until View Details is opened, and it is cut above 220 characters (NotificationCenter.tsx).
  const [first] = text.split('\n');
  assert.ok(first !== undefined && first.length <= 220);
  assert.equal(notificationSummary('Second Local Copy', text.split('\n')), first);
  assert.match(first, /has a second local copy of this system\. It may hold changes or files not shown here\./);
  assert.match(first, /Finish and commit work here, then restart R\.A\.P\.T\.O\.R\./);
  assert.match(first, /Keep both folders\.$/);
  assert.ok(text.includes(`The second copy is in ${folder}.`));
  assert.match(text, /opens it by the next start after no such work is left in the copy shown here\./);
  assert.match(
    text,
    /REWORK files that are not in the records, ZIPs whose PDF is also beside them as a REWORK file, and PDFs and ZIPs that only Legacy Import lists, do not count as work\./
  );
  assert.match(
    read('../app/components/NotificationCenter.tsx'),
    /notificationLifetimeMs:Record<NotificationKind,number\|undefined>=\{[^}]*error:undefined\}/,
    'the kind of this notice stays until it is dismissed'
  );
  for (const decode of [decodeCachedMappingResponse, decodeSelectedFolderResponse]) {
    assert.equal(decode({mappings: [], otherLocalCopy: folder}).otherLocalCopy, folder);
    assert.equal('otherLocalCopy' in decode({mappings: []}), false);
    assert.throws(() => decode({mappings: [], otherLocalCopy: 1}), /otherLocalCopy/);
  }
});

test('the notice of a second local copy shows once, and goes when another system is opened', () => {
  const first = 'C:\\sample\\W\\0123',
    second = 'C:\\sample\\W\\4567';
  assert.equal(changedLocalCopyNotice(undefined), undefined);
  assert.equal(changedLocalCopyNotice(first), otherLocalCopyNotice(first));
  assert.equal(changedLocalCopyNotice(first), undefined, 'a later answer carries it again and changes nothing');
  assert.equal(changedLocalCopyNotice(second), otherLocalCopyNotice(second), 'another system with two copies');
  assert.equal(changedLocalCopyNotice(undefined), '', 'another system with one copy: the notice is only removed');
  assert.equal(changedLocalCopyNotice(second), otherLocalCopyNotice(second), 'opened again, it is told again');
  assert.match(page, /replaceNotice\(changedLocalCopyNotice\(cached\.otherLocalCopy\),'error','Second Local Copy'\);/);
  assert.match(
    page,
    /replaceNotice\(changedLocalCopyNotice\(confirmed\.otherLocalCopy\),'error','Second Local Copy'\);/
  );
  assert.deepEqual(withoutTitle([{title: 'Second Local Copy'}, {title: 'Action Failed'}], 'Second Local Copy'), [
    {title: 'Action Failed'}
  ]);
  assert.match(
    read('../app/components/NotificationCenter.tsx'),
    /if\(message===undefined\)return;listeners\.forEach\(listener=>listener\(items=>withoutTitle\(items,title\)\)\);notify\(message,kind,title\);?\}/
  );
});

test('the REWORK hint says the launcher keeps a ZIP', () => {
  assert.match(
    read('../app/components/SyncReview.tsx'),
    /the ZIP is \{isPortableRoot\(pending\.handle\)\?'kept':'removed only after that PDF passes its SHA-256 check'\}\. Fix/
  );
  assert.match(
    read('../portable-launcher/PortableStorage.cs'),
    /\{ "extracted", true \}, \{ "sourceRemoved", false \}, \{ "sourcePreserved", true \}/
  );
});

test('the launcher moves an older local copy before anything uses it, and only as the one launcher', () => {
  const session = read('../portable-launcher/PortableCommitJobSession.cs'),
    program = read('../portable-launcher/Program.cs');
  assert.match(
    session,
    /instance\.Listen\(OnLaterLaunch\);[\s\S]*storage\.MoveOlderLocalCopies\(instance\.Owned && !LauncherInstance\.AnotherIsRunning\(\)\);/
  );
  const order = [
    'listener.Start();',
    'StartSessionHooks(instance);',
    'StartCommitJobs(menu);',
    'Task.Run((Func<Task>)ListenLoop);'
  ].map(step => program.indexOf(step));
  assert.deepEqual(
    order,
    [...order].sort((left, right) => left - right)
  );
  assert.ok(order[0]! > 0);
});

test('a workstation that had several folders mapped keeps the last-used one and is told once', () => {
  assert.equal(
    droppedMappingsNotice(['ALPHA']),
    'R.A.P.T.O.R. tracks one information system, so this computer now keeps only the system you used last. ALPHA is no longer mapped here; nothing in that system folder was changed.'
  );
  assert.match(
    droppedMappingsNotice(['ALPHA', 'BRAVO']),
    /ALPHA and BRAVO are no longer mapped here; nothing in those system folders was changed\./
  );
  assert.deepEqual(decodeCachedMappingResponse({mappings: [], droppedMappings: ['ALPHA']}).droppedMappings, ['ALPHA']);
  assert.equal(decodeCachedMappingResponse({mappings: []}).droppedMappings, undefined);
  assert.throws(
    () => decodeCachedMappingResponse({mappings: [], droppedMappings: [1]}),
    /invalid dropped-mapping list/
  );
  assert.match(page, /const localMappings=await readMappings\(true\);noticeDroppedMappings\(localMappings\);/);
  assert.match(page, /if\(sharedMappings\)noticeDroppedMappings\(sharedMappings\);/);
  const launcher = read('../portable-launcher/PortableStorage.cs');
  assert.match(
    launcher,
    /foreach \(string other in cachedRoots\.Keys\.Where\(key => !String\.Equals\(key, systemId, StringComparison\.Ordinal\)\)\.ToArray\(\)\) cachedRoots\.Remove\(other\);/,
    'mapping a folder replaces the saved mapping'
  );
});
