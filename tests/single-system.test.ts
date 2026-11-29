import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {droppedMappingsNotice} from '../app/application/read-only-recovery.ts';
import {decodeCachedMappingResponse} from '../app/infrastructure/portable-contracts.ts';
import {readPageSource} from './page-source.ts';

// R.A.P.T.O.R. is purpose-made for one information system: set up once, then edited, never added to, switched, archived, or deleted.
const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
const page=readPageSource(),header=read('../app/components/OperatorDashboardHeader.tsx'),systemsWindow=read('../app/components/SystemsModal.tsx');

test('the header names the one system and offers Set Up or Edit, never a system picker or archive view',()=>{
 assert.doesNotMatch(header,/<select aria-label="Information System"/);
 assert.match(header,/<strong className="system-name">\{props\.system\?\.name\?\?'No System Set Up'\}<\/strong>/);
 assert.match(header,/\{props\.system\?'Edit System':'Set Up System'\}/);
 assert.doesNotMatch(header,/Archived Systems|onSelectSystem|onArchivedSystems/);
 assert.match(header,/Unarchive Evidence/,'restoring archived evidence is a different feature and stays');
});

test('the system window sets the one system up once, then edits it; it cannot add, archive, or delete',()=>{
 assert.match(systemsWindow,/<h2>Set Up Your Information System<\/h2>/);
 assert.match(systemsWindow,/setSystems\(\[\{id,name:cleanName,type:cleanType,organization:cleanOrg,archived:false\}\]\)/,'setting up replaces, never appends');
 assert.match(systemsWindow,/SET UP SYSTEM:/);
 assert.match(systemsWindow,/<h2>Edit System<\/h2>/);
 for(const removed of [/Add System/,/Archive System/,/Unarchive/,/Delete System/,/systems\.map\(/])assert.doesNotMatch(systemsWindow,removed);
 assert.match(page,/<SystemsModal system=\{system\} setSystems=\{setSystems\} folderName=\{system\?folderNames\[system\.id\]:undefined\} onMap=\{systemId=>void mapFolder\(systemId\)\} onEdit=\{updateInformationSystem\}\/>/);
 assert.match(page,/updated:SystemRecord=\{\.\.\.previous,name,type,organization,archived:false,/,'an edit never archives the system');
});

test('reports and notices always cover the one system',()=>{
 const report=read('../app/components/ComplianceReportModal.tsx'),notices=read('../app/components/MessageAutomation.tsx');
 assert.doesNotMatch(report,/<h3>Information Systems<\/h3>|toggle\(system\.id/);
 assert.match(report,/systemIds=\(defaults\.length\?defaults:systems\.map\(system=>system\.id\)\)\.slice\(0,1\)/);
 assert.doesNotMatch(notices,/All Active Systems|setSys\(/);
 assert.match(notices,/const sys=initialSystem,/);
});

test('a workstation that had several folders mapped keeps the last-used one and is told once',()=>{
 assert.equal(droppedMappingsNotice(['ALPHA']),'R.A.P.T.O.R. tracks one information system, so this computer now keeps only the system you used last. ALPHA is no longer mapped here; nothing in that shared folder was changed. A.U.D.I.T. manages several systems.');
 assert.match(droppedMappingsNotice(['ALPHA','BRAVO']),/ALPHA and BRAVO are no longer mapped here; nothing in those shared folders was changed\./);
 assert.deepEqual(decodeCachedMappingResponse({mappings:[],droppedMappings:['ALPHA']}).droppedMappings,['ALPHA']);
 assert.equal(decodeCachedMappingResponse({mappings:[]}).droppedMappings,undefined);
 assert.throws(()=>decodeCachedMappingResponse({mappings:[],droppedMappings:[1]}),/invalid dropped-mapping list/);
 assert.match(page,/const localMappings=await readMappings\(true\);noticeDroppedMappings\(localMappings\);/);
 assert.match(page,/if\(sharedMappings\)noticeDroppedMappings\(sharedMappings\);/);
 const launcher=read('../portable-launcher/PortableStorage.cs');
 assert.match(launcher,/foreach \(string other in cachedRoots\.Keys\.Where\(key => !String\.Equals\(key, systemId, StringComparison\.Ordinal\)\)\.ToArray\(\)\) cachedRoots\.Remove\(other\);/,'mapping a folder replaces the saved mapping');
});
