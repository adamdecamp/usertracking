import test from 'node:test';
import assert from 'node:assert/strict';
import {PDFDocument} from 'pdf-lib';
import {readFileSync} from 'node:fs';
import {createComplianceSnapshotPdf,summarizeCompliance,type ComplianceReportInput} from '../app/compliance-report.ts';

const input:ComplianceReportInput={
 reportId:'RPT-TEST-001',generatedAtUtc:'2026-08-26T12:00:00.000Z',operator:'DOMAIN\\operator',applicationVersion:'1.0.0',ruleSetVersion:'2026.08.26-1',reportingDate:'2026-08-26',recordStatus:'All',selectedSystems:['System Alpha'],selectedOrganizations:['GOV'],
 users:[
  {id:'u1',systemId:'s1',systemName:'System Alpha',organization:'GOV',affiliatedOrganizations:['Agency One'],disabled:false,roles:['General'],privilegedTypes:[]},
  {id:'u2',systemId:'s1',systemName:'System Alpha',organization:'GOV',affiliatedOrganizations:['Prime Contractor','Subcontractor A'],disabled:false,roles:['Privileged'],privilegedTypes:['DTA']},
 ],
 requirements:[
  {userId:'u1',systemId:'s1',systemName:'System Alpha',organization:'GOV',affiliatedOrganizations:['Agency One'],roles:['General'],privilegedTypes:[],artifact:'SAAR',status:'Current',daysOverdue:0},
  {userId:'u1',systemId:'s1',systemName:'System Alpha',organization:'GOV',affiliatedOrganizations:['Agency One'],roles:['General'],privilegedTypes:[],artifact:'DoD Cyber Cert',status:'Missing',daysOverdue:0},
  {userId:'u2',systemId:'s1',systemName:'System Alpha',organization:'GOV',affiliatedOrganizations:['Prime Contractor','Subcontractor A'],roles:['Privileged'],privilegedTypes:['DTA'],artifact:'SAAR',status:'Current',daysOverdue:0},
  {userId:'u2',systemId:'s1',systemName:'System Alpha',organization:'GOV',affiliatedOrganizations:['Prime Contractor','Subcontractor A'],roles:['Privileged'],privilegedTypes:['DTA'],artifact:'8140 Cert Memo',status:'Overdue',daysOverdue:45,exceptionThrough:'2026-09-30',exceptionApprover:'AO'},
  {userId:'u2',systemId:'s1',systemName:'System Alpha',organization:'GOV',affiliatedOrganizations:['Prime Contractor','Subcontractor A'],roles:['Privileged'],privilegedTypes:['DTA'],artifact:'User Agreement',status:'Overdue',daysOverdue:95},
 ],
};

test('calculates counts, breakdowns, and aging',()=>{
 const summary=summarizeCompliance(input);
 assert.equal(summary.users,2);assert.equal(summary.generalUsers,1);assert.equal(summary.privilegedUsers,1);
 assert.equal(summary.current,2);assert.equal(summary.missing,1);assert.equal(summary.overdue,2);
 assert.equal(summary.exceptions,1);
 assert.equal(summary.aging['31-60 days'],1);assert.equal(summary.aging['Over 90 days'],1);
 assert.equal(summary.byPrivilegedType[0].label,'DTA');
 assert.equal(summary.byAffiliatedOrganization.find(row=>row.label==='Subcontractor A')?.users,1);
});

test('combines privileged account type case variants into one report category',()=>{
 const variantInput:ComplianceReportInput={...input,users:[...input.users,{...input.users[1],id:'u3',privilegedTypes:['dev']},{...input.users[1],id:'u4',privilegedTypes:['DEV']}],requirements:[...input.requirements,{...input.requirements[2],userId:'u3',privilegedTypes:['dev']},{...input.requirements[2],userId:'u4',privilegedTypes:['DEV']}]};
 const summary=summarizeCompliance(variantInput);
 assert.equal(summary.privilegedTypes.filter(type=>type==='DEV').length,1);
 assert.equal(summary.byPrivilegedType.filter(row=>row.label==='DEV').length,1);
});

test('generates a readable multi-section PDF',async()=>{
 const progress:{phase:string;processed:number;total:number}[]=[],bytes=await createComplianceSnapshotPdf(input,(phase,processed,total)=>progress.push({phase,processed,total})),document=await PDFDocument.load(bytes);
 assert.ok(bytes.length>3000);assert.ok(document.getPageCount()>=2);assert.equal(document.getTitle(),'Compliance Snapshot RPT-TEST-001');
 assert.equal(progress[0].processed,0);assert.equal(progress.at(-1)?.processed,9);assert.equal(progress.at(-1)?.phase,'PDF Ready');
});

test('report breakdowns use the names the systems in scope share, and the built-in names when they differ',async()=>{
 const {registerSystemRequirementPolicies,sharedLabelsFor}=await import('../app/user-requirements.ts');
 const {defaultRequirementPolicy}=await import('../app/domain/requirement-policy.ts');
 const renamed={...defaultRequirementPolicy,typeLabels:[{kind:'DoD Cyber Cert',label:'Cyber Awareness'}],roleLabels:{General:'Standard',Privileged:'Admin'}};
 registerSystemRequirementPolicies([{id:'s1',requirementPolicy:renamed},{id:'s2',requirementPolicy:renamed},{id:'s3'}]);
 const kinds=input.requirements.map(row=>row.artifact);
 const shared=summarizeCompliance({...input,...sharedLabelsFor(['s1','s2'],kinds)});
 assert.ok(shared.byArtifact.some(row=>row.label==='Cyber Awareness'));assert.ok(!shared.byArtifact.some(row=>row.label==='DoD Cyber Cert'));
 assert.deepEqual(shared.byRole.map(row=>row.label).sort(),['Admin','Standard']);
 const mixed=summarizeCompliance({...input,...sharedLabelsFor(['s1','s3'],kinds)});
 assert.ok(mixed.byArtifact.some(row=>row.label==='DoD Cyber Cert'),'systems that differ keep the built-in name');
 assert.deepEqual(mixed.byRole.map(row=>row.label).sort(),['General','Privileged']);
 assert.deepEqual(summarizeCompliance(input).byRole.map(row=>row.label).sort(),['General','Privileged'],'no labels means the built-in names');
 registerSystemRequirementPolicies([]);
 const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
 assert.match(read('../app/compliance-report.ts'),/\{label:`\$\{input\.roleLabels\?\.General\?\?'General'\} Users`/);
 assert.match(read('../app/components/ComplianceReportModal.tsx'),/\.\.\.sharedLabelsFor\(reportUsers\.map\(user=>user\.systemId\),requirements\.map\(row=>row\.artifact\)\)\}/);
 const review=read('../app/components/SyncReview.tsx');
 assert.match(review,/const shownKind=\(kind:string\)=>kindLabelFor\(kind,pending\.systemId\);/);
 assert.equal((review.match(/\{shownKind\(candidate\.kind\)\}/g)??[]).length,3,'every Sync Review line names the type by the system’s name');
 assert.doesNotMatch(review,/<strong>[^<]*\{candidate\.kind\}/);
 assert.match(read('../app/components/UserModal.tsx'),/activeExceptions\.map\(item=><article key=\{item\.id\}><div><strong>\{kindLabelFor\(item\.artifact,draft\.systemId\)\}<\/strong>/);
});