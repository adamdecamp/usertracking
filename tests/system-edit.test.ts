import test from 'node:test';
import assert from 'node:assert/strict';
import {describeSystemEdit,needsTimeZonePrompt,systemEditAuditEntries,systemEditIsUnchanged} from '../app/application/system-edit.ts';
import {readFileSync} from 'node:fs';
import {decodeRequirementPolicy} from '../app/domain/requirement-policy.ts';
import type {SystemRecord} from '../app/domain/tracker-models.ts';

const base:SystemRecord={id:'s1',name:'Atlas',type:'Administrative',organization:'GOV',archived:false};

test('describes only the system fields that changed, including the time zone',()=>{
 assert.equal(describeSystemEdit(base,{...base}),'');
 assert.equal(systemEditIsUnchanged(base,{...base}),true);
 assert.equal(describeSystemEdit(base,{...base,timeZone:'America/Denver'}),'time zone not set to America/Denver');
 assert.equal(describeSystemEdit({...base,timeZone:'America/Denver'},{...base,name:'Atlas 2',timeZone:'America/Chicago'}),'name Atlas to Atlas 2; time zone America/Denver to America/Chicago');
 assert.equal(systemEditIsUnchanged({...base,timeZone:'UTC'},{...base,timeZone:'UTC'}),true);
});

test('prompts only an active Full Access editor of a system with no time zone',()=>{
 const ready={editorReady:true,system:base,deferred:[] as string[]};
 assert.equal(needsTimeZonePrompt(ready),true);
 assert.equal(needsTimeZonePrompt({...ready,editorReady:false}),false,'Read-Only, snapshot, and unmapped sessions are never prompted');
 assert.equal(needsTimeZonePrompt({...ready,system:{...base,timeZone:'America/Denver'}}),false);
 assert.equal(needsTimeZonePrompt({...ready,system:{...base,archived:true}}),false);
 assert.equal(needsTimeZonePrompt({...ready,deferred:['s1']}),false,'Remind Me Later hides the prompt for this session');
 assert.equal(needsTimeZonePrompt({...ready,system:undefined}),false);
});

test('a long system edit is audited in several entries under the launcher’s 500-character limit, with no change cut off',()=>{
 assert.deepEqual(systemEditAuditEntries(base,{...base,name:'Atlas 2'}),['EDIT SYSTEM: name Atlas to Atlas 2']);
 assert.deepEqual(systemEditAuditEntries(base,{...base}),[]);
 // Synthetic policy that changes many things at once.
 const policy=decodeRequirementPolicy({requirements:[{kind:'SAAR',audience:'All Users'},...Array.from({length:8},(_,index)=>({kind:`Synthetic Type ${String.fromCharCode(65+index)}`,audience:'All Users' as const,renewalMonths:6}))],customTypes:Array.from({length:8},(_,index)=>({name:`Synthetic Type ${String.fromCharCode(65+index)}`,code:`Synthetic_${String.fromCharCode(65+index)}`})),dueSoonDays:45,retentionYears:7,noticeWording:{closing:'C'.repeat(300)},typeLabels:[{kind:'SAAR',label:'Access Request'}],roleLabels:{General:'Standard'}})!;
 const next={...base,name:'Atlas 2',requirementPolicy:policy},entries=systemEditAuditEntries(base,next),full=describeSystemEdit(base,next);
 assert.ok(full.length>1000,'the whole edit is far longer than one entry');
 assert.ok(entries.length>2);
 assert.ok(entries.every(entry=>entry.length<=480));
 assert.match(entries[0],/^EDIT SYSTEM: name Atlas to Atlas 2; /);
 assert.ok(entries.slice(1).every(entry=>entry.startsWith('EDIT SYSTEM (continued): ')));
 const joined=entries.map(entry=>entry.replace(/^EDIT SYSTEM(?: \(continued\))?: /,'')).join('; ');
 assert.equal(joined,full,'every change is recorded, in order, and none is split');
 assert.match(readFileSync(new URL('../app/page.tsx',import.meta.url),'utf8'),/warnAuditFailure\(await appendAudits\(systemEditAuditEntries\(previous,updated\),updated\.id\)\)/);
});