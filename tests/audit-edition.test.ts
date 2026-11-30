import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {renewalText,systemRulesHeadline,systemRulesSummary} from '../app/application/system-rules-summary.ts';
import {applicationFullName,applicationName,editionLabel} from '../app/app-edition.ts';
import {decodeRequirementPolicy} from '../app/domain/requirement-policy.ts';
import {registerSystemRequirementPolicies} from '../app/user-requirements.ts';
import {readPageSource} from './page-source.ts';

// Synthetic settings only; no operational data.
const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');

test('A.U.D.I.T. names itself, with its edition, wherever it introduces itself',()=>{
 assert.equal(applicationName,'A.U.D.I.T.');
 assert.equal(applicationFullName,'Automated User Data Integration and Tracking');
 assert.equal(editionLabel,'Multi-System');
 const header=read('../app/components/OperatorDashboardHeader.tsx'),session=read('../app/components/SessionPanels.tsx'),guide=read('../app/user-guide/page.tsx'),layout=read('../app/layout.tsx');
 assert.match(header,/<h1>A\.U\.D\.I\.T\.<\/h1><span className="edition-badge">\{editionLabel\}<\/span>/);
 assert.match(session,/A\.U\.D\.I\.T\. Session <span className="edition-badge light">\{editionLabel\}<\/span>/,'the access choice shows the edition');
 assert.match(session,/Verified Operator Identity <span className="edition-badge light">\{editionLabel\}<\/span>/,'so does the name prompt');
 assert.match(guide,/<h1>A\.U\.D\.I\.T\. User Guide<\/h1><p className="guide-edition">\{editionLabel\}<\/p>/);
 assert.match(layout,/title:'A\.U\.D\.I\.T\. — Automated User Data Integration and Tracking'/);
 // A.U.D.I.T. stands on its own: no other application is named where it introduces itself or anywhere in its User Guide.
 for(const [path,source] of [['header',header],['session',session],['guide',guide],['layout',layout]] as const)assert.doesNotMatch(source,/R\.A\.P\.T\.O\.R\.|Role-Based Access Personnel/,`${path} names no other application`);
});

test('deleting a system other than the one in use leaves that session, its lease, and its unpublished work alone',()=>{
 const page=readPageSource(),start=page.indexOf('async function deleteInformationSystem('),remove=page.slice(start,page.indexOf('function openUser(',start));
 assert.ok(start>=0);
 const keep=remove.indexOf('if(activeSystemId&&activeSystemId!==systemId)return;');
 assert.ok(keep>0,'returns before touching the session');
 for(const reset of ["trackerWindow().__activeSystemId=''","setSessionState('unmapped')",'setSelected(nextSelected)','await selectInformationSystem(nextSelected)'])assert.ok(remove.indexOf(reset)>keep,`${reset} happens only when the deleted system was the one in use`);
});

test('Add System is unavailable until a name and type are entered, instead of silently doing nothing',()=>{
 assert.match(read('../app/components/SystemsModal.tsx'),/<button className="primary" disabled=\{!oneLine\(name\)\|\|!oneLine\(type\)\} onClick=\{\(\)=>\{const cleanName=oneLine\(name\)/);
});

test('the User Guide lists only the directory filters that exist; the system is chosen in the header',()=>{
 const guide=read('../app/user-guide/page.tsx'),filters=read('../app/components/DirectoryHeader.tsx');
 assert.doesNotMatch(filters,/aria-label="[^"]*System[^"]*Filter"/);
 assert.doesNotMatch(guide,/Filter by system/);
 assert.match(guide,/The directory shows the information system chosen in the header\. Filter by organization, affiliated organization,/);
});

test('editing a system without a time zone keeps it unset unless one is chosen',()=>{
 const systemsWindow=read('../app/components/SystemsModal.tsx');
 assert.match(systemsWindow,/setEditTimeZone\(system\.timeZone\?\?''\)/,'the form starts unset instead of pre-filling this computer’s zone');
 assert.match(systemsWindow,/timeZone:editTimeZone\|\|undefined/);
 assert.match(systemsWindow,/unsetLabel=\{system\.timeZone\?undefined:'Not Set \(using each computer’s time zone\)'\}/,'a zone, once set, cannot be cleared here');
 assert.match(read('../app/components/TimeZonePrompt.tsx'),/\{unsetLabel!==undefined&&<option value="">\{unsetLabel\}<\/option>\}/);
});

test('a new workstation can add its first system in Full Access before any folder is mapped',()=>{
 const header=read('../app/components/OperatorDashboardHeader.tsx');
 assert.match(header,/\{props\.accessMode==='full'&&<button disabled=\{props\.syncRunning\} onClick=\{\(\)=>runMenuAction\(props\.onManageSystems\)\}>Manage Systems<\/button>\}/,'not gated on an active (mapped) session, which a new workstation does not have');
 assert.match(header,/\(props\.accessMode==='full'\?'Add a System to Begin':'Map an Existing System to Begin'\)/);
});

test('the dashboard shows the selected system’s own rules up front, with an edit link only for Full Access',()=>{
 registerSystemRequirementPolicies([]);
 const builtIn=systemRulesSummary('plain');
 assert.equal(builtIn.tailored,false);
 assert.deepEqual(builtIn.requirements.map(rule=>`${rule.label} | ${rule.who} | ${rule.renewal}`),[
  'SAAR | All users | Never expires',
  'DoD Cyber Cert | All users | Every year',
  'User Agreement | All users | Every year',
  '8140 Cert Memo | Privileged users, except DTA only | Every year',
  'Privileged User Training Cert | Privileged users | Every year',
  'DTA Training | Privileged users with type DTA | Every year',
 ]);
 assert.equal(systemRulesHeadline(builtIn),'Built-in rules · Due Soon 30 days ahead · Archive retention 5 years · No custom types');
 const tailored=decodeRequirementPolicy({requirements:[{kind:'SAAR',audience:'All Users'},{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:6},{kind:'Badge Training',audience:'Privileged Users',renewalMonths:24}],dueSoonDays:45,retentionYears:7,customTypes:[{name:'Badge Training',code:'Badge_Training'}],typeLabels:[{kind:'SAAR',label:'Access Request'}],roleLabels:{Privileged:'Admin'}})!;
 registerSystemRequirementPolicies([{id:'tailored',requirementPolicy:tailored}]);
 const summary=systemRulesSummary('tailored');
 assert.equal(summary.tailored,true);
 assert.deepEqual(summary.requirements.map(rule=>`${rule.label} | ${rule.who} | ${rule.renewal}`),['Access Request | All users | Never expires','DoD Cyber Cert | All users | Every 6 months','Badge Training | Admin users | Every 2 years'],'the system’s own type and role names');
 assert.equal(systemRulesHeadline(summary),'Tailored for this system · Due Soon 45 days ahead · Archive retention 7 years · 1 custom type');
 assert.deepEqual(summary.customTypes,[{name:'Badge Training',code:'Badge_Training'}]);
 registerSystemRequirementPolicies([]);
 assert.deepEqual([1,6,12,18,36].map(renewalText),['Every month','Every 6 months','Every year','Every 18 months','Every 3 years']);
 const page=read('../app/page.tsx');
 assert.match(page,/\{system&&<SystemRulesSummary systemId=\{system\.id\} systemName=\{system\.name\} canEdit=\{canWrite&&!snapshotView\} onEdit=\{\(\)=>setModal\('systems'\)\}\/>\}\r?\n <ComplianceTrendChart/,'above the trend chart, editable only with Full Access and never from a status file');
});

test('a chosen folder is only inspected until the app accepts it, so a refusal changes nothing',()=>{
 const program=read('../portable-launcher/Program.cs'),policy=read('../portable-launcher/LauncherPolicy.cs'),page=read('../app/page.tsx');
 const select=program.slice(program.indexOf('if (action == "select" && parts[0] == "POST")'),program.indexOf('else if (action == "select-confirm"'));
 assert.doesNotMatch(select,/MapForFullSession|MapReadOnly/,'picking a folder maps nothing');
 assert.match(select,/storage\.InspectFolderManifest\(selected\), selection = RememberFolderSelection\(systemId, selected, false\)/);
 assert.match(select,/storage\.InspectFolderManifest\(selected\), selection = RememberFolderSelection\(systemId, selected, true\)/);
 assert.match(program,/else if \(action == "select-confirm" && parts\[0\] == "POST"\) \{ PendingFolderSelection pending = TakeFolderSelection\(QueryValue\(target, "selection"\), systemId\);/);
 assert.match(program,/if \(!pending\.ReadOnly && !String\.Equals\(SessionAccessMode\(\), "full", StringComparison\.Ordinal\)\)/);
 assert.match(policy,/String\.Equals\(action, "select-confirm", StringComparison\.Ordinal\) \|\| String\.Equals\(action, "forget"/);
 assert.match(page,/pendingSelection=selection\.selection;/);
 assert.match(page,/if\(current&&stored\.id!==current\.id\)throw new Error\(`This folder belongs to \$\{stored\.name\}, not \$\{current\.name\}\.`\);await confirmFolder\(\);mappedSystemId=stored\.id;/,'the folder is mapped only after the system check passes');
 assert.match(page,/if\(!current\)throw new Error\('Add an information system first[^']*'\);await confirmFolder\(\);mappedSystemId=current\.id/);
 assert.match(page,/h=\{\.\.\.h,name:confirmed\.folderName\?\?h\.name\}\}accepted=true;await leaveOpenSystem\(\)\};/,'a folder counts as accepted only once every check has passed and the launcher has confirmed it');
 assert.match(page,/showOperationalError\('System folder mapping failed\.',error,mappedSystemId\|\|targetSystemId\):undefined;if\(!accepted\)return;/,'a refused folder leaves the open session mapped, with Sync and Commit still available');
});

test('A.U.D.I.T. uses its own port and local folders',()=>{
 const program=read('../portable-launcher/Program.cs'),storage=read('../portable-launcher/PortableStorage.cs'),profile=read('../portable-launcher/OperatorProfile.cs');
 assert.match(program,/private const int DefaultPort = 38474;/);
 assert.match(profile,/LocalApplicationData\), "AUDIT", "System"\)/);
 assert.match(storage,/LocalApplicationData\), "AUDIT", "Tracker", "folder-mappings\.json"\)/);
 for(const file of ['Program.cs','PortableStorage.cs','OperatorProfile.cs','OutlookSendFrom.cs','PortableWorkspaceReconciliation.cs','OutlookDraftFallback.cs','OutlookReportAttachment.cs']){
  const source=read(`../portable-launcher/${file}`);
  assert.doesNotMatch(source,/"InformationSystemUserTracker"|GetTempPath\(\), "RAPTOR"|LocalApplicationData\), "RAPTOR"/,`${file} keeps A.U.D.I.T.'s own local folders`);
 }
 assert.match(read('../portable-launcher/app.manifest'),/name="AUDIT"/);
 const build=read('../scripts/build-portable.ps1'),clean=read('../scripts/Test-ReleaseClean.ps1');
 assert.match(build,/\$executable = Join-Path \$outputRoot "AUDIT\.exe"/);
 assert.match(clean,/\$allowedFiles = @\("AUDIT\.exe", "AUDIT-Executive-Capability-Summary\.pdf", "SHA256SUMS\.txt"\)/);
 // Data formats stay shared, so a status file or backup made by either edition is still recognized.
 assert.match(read('../app/organization-status-package.ts'),/organizationStatusPackageFormat='RAPTOR Organization Status'/);
});

test('the A.U.D.I.T. logo and icons are its own, rendered from one source',()=>{
 const png=readFileSync(new URL('../public/raptor-icon.png',import.meta.url));
 assert.equal(png.readUInt32BE(16),512);assert.equal(png.readUInt32BE(20),512);
 for(const [path,sizes] of [['../public/favicon.ico',[16,32,48]],['../portable-launcher/RAPTOR.ico',[16,24,32,48,64,128,256]]] as const){
  const ico=readFileSync(new URL(path,import.meta.url)),count=ico.readUInt16LE(4);
  assert.deepEqual(Array.from({length:count},(_,index)=>ico.readUInt8(6+16*index)||256),[...sizes],`${path} holds every size Windows asks for`);
 }
 assert.match(read('../portable-launcher/AUDIT-logo.svg'),/verified document under a magnifying glass/);
 assert.match(read('../scripts/New-AuditIcons.mjs'),/portable-launcher\/AUDIT-logo\.svg/);
});
