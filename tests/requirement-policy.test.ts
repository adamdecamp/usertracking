import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {decodeRequirementPolicy,defaultRequirementPolicy,describeRequirementPolicyChange,requiredKindsUnder,sameRequirementPolicy,type RequirementPolicy} from '../app/domain/requirement-policy.ts';
import {draftFromPolicy,policyFromDraft} from '../app/application/requirement-policy-draft.ts';
import {allUserKindsFor,registerSystemRequirementPolicies,requiredKindsForUser,requirementPolicyFor} from '../app/user-requirements.ts';
import {requirementDueDate} from '../app/compliance-rules.ts';
import {registerSystemTimeZones} from '../app/compliance-time-zone.ts';
import {statusFor} from '../app/user-status-utils.ts';
import {complianceTrend} from '../app/application/compliance-trend.ts';
import {describeSystemEdit} from '../app/application/system-edit.ts';
import {rollbackManifestV11ToV10} from '../app/data-migrations.ts';
import type {SystemRecord,UserRecord} from '../app/domain/tracker-models.ts';

// Synthetic records only; no operational data.
const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
const general={roles:['General'],privilegedTypes:[]},admin={roles:['Privileged'],privilegedTypes:['ADM']},dtaOnly={roles:['Privileged'],privilegedTypes:['DTA']},mixed={roles:['Privileged'],privilegedTypes:['DTA','DEV']};
const sixMonthCyber:RequirementPolicy={requirements:[{kind:'SAAR',audience:'All Users'},{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:6},{kind:'Privileged User Training Cert',audience:'Privileged Users',renewalMonths:24}]};

test('the built-in policy is exactly the rule set every system followed before policies existed',()=>{
 assert.deepEqual(requiredKindsUnder(defaultRequirementPolicy,general),['SAAR','DoD Cyber Cert','User Agreement']);
 assert.deepEqual(requiredKindsUnder(defaultRequirementPolicy,admin),['SAAR','DoD Cyber Cert','User Agreement','8140 Cert Memo','Privileged User Training Cert']);
 assert.deepEqual(requiredKindsUnder(defaultRequirementPolicy,dtaOnly),['SAAR','DoD Cyber Cert','User Agreement','Privileged User Training Cert','DTA Training']);
 assert.deepEqual(requiredKindsUnder(defaultRequirementPolicy,mixed),['SAAR','DoD Cyber Cert','User Agreement','8140 Cert Memo','Privileged User Training Cert','DTA Training']);
 assert.deepEqual(requiredKindsUnder(defaultRequirementPolicy,{roles:['General'],privilegedTypes:['DTA']}),['SAAR','DoD Cyber Cert','User Agreement'],'type data on a general user changes nothing');
 assert.ok(Object.isFrozen(defaultRequirementPolicy)&&Object.isFrozen(defaultRequirementPolicy.requirements),'no caller can change the built-in rules for everyone');
});

test('each system follows its own requirements, and a system without a policy keeps the built-in rules',()=>{
 registerSystemRequirementPolicies([{id:'custom',requirementPolicy:sixMonthCyber},{id:'standard'}]);
 assert.deepEqual(requiredKindsForUser({...general,systemId:'custom'}),['SAAR','DoD Cyber Cert']);
 assert.deepEqual(requiredKindsForUser({...admin,systemId:'custom'}),['SAAR','DoD Cyber Cert','Privileged User Training Cert']);
 assert.deepEqual(requiredKindsForUser({...general,systemId:'standard'}),['SAAR','DoD Cyber Cert','User Agreement']);
 assert.deepEqual(requiredKindsForUser(general),['SAAR','DoD Cyber Cert','User Agreement'],'a record without a system uses the built-in rules');
 assert.deepEqual(allUserKindsFor('custom'),['SAAR','DoD Cyber Cert']);
 assert.equal(requirementPolicyFor('standard'),defaultRequirementPolicy);
 registerSystemRequirementPolicies([]);
 assert.equal(requirementPolicyFor('custom'),defaultRequirementPolicy,'registering again replaces the earlier policies');
});

test('status and the trend use the renewal period of the user’s own system',()=>{
 registerSystemTimeZones([{id:'custom',timeZone:'UTC'},{id:'standard',timeZone:'UTC'}]);
 registerSystemRequirementPolicies([{id:'custom',requirementPolicy:sixMonthCyber}]);
 const user=(systemId:string):UserRecord=>({id:`u-${systemId}`,systemId,organization:'GOV',affiliatedOrganizations:[],last:'Ames',first:'Test',middle:'',email:'ames@example.test',disabled:false,roles:['General'],privilegedUsernames:[],privilegedTypes:[],artifacts:[{kind:'SAAR',filename:'Ames_Test_(GOV)_GEN_SAAR_01JAN2026.pdf.zip'},{kind:'DoD Cyber Cert',filename:'Ames_Test_(GOV)_DoD_Cyber_Cert_01MAR2026.pdf.zip'},{kind:'User Agreement',filename:'Ames_Test_(GOV)_User_Agreement_01MAR2026.pdf.zip'}]});
 const asOf=new Date('2026-11-27T12:00:00Z');
 assert.equal(statusFor(user('standard'),'DoD Cyber Cert',asOf),'Current','a year has not passed');
 assert.equal(statusFor(user('custom'),'DoD Cyber Cert',asOf),'Overdue','six months have passed');
 const trend=complianceTrend([user('custom')],3,asOf);
 assert.equal(trend.points.at(-1)!.percent,0,'the chart counts the same overdue certificate');
 registerSystemRequirementPolicies([]);
});

test('renewal periods count calendar months and whole years keep the old one-year rule',()=>{
 const date=(value:string)=>new Date(`${value}T00:00:00.000Z`),due=(kind:string,value:string,policy?:RequirementPolicy)=>requirementDueDate(kind,date(value),policy)?.toISOString().slice(0,10);
 assert.equal(due('DoD Cyber Cert','2024-02-29'),'2025-03-01','a 29 FEB date still falls due on 1 MAR a year later');
 const months=(renewalMonths:number):RequirementPolicy=>({requirements:[{kind:'SAAR',audience:'All Users'},{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths}]});
 assert.equal(due('DoD Cyber Cert','2025-08-31',months(6)),'2026-02-28','a period ending past a short month falls on its last day');
 assert.equal(due('DoD Cyber Cert','2027-08-31',months(6)),'2028-02-29');
 assert.equal(due('DoD Cyber Cert','2025-11-15',months(3)),'2026-02-15','the year rolls over');
 assert.equal(due('DoD Cyber Cert','2025-01-10',months(24)),'2027-01-10');
 assert.equal(due('SAAR','2020-01-01',months(6)),undefined,'the SAAR never expires');
 assert.equal(due('User Agreement','2025-01-10',months(6)),'2026-01-10','a type the system no longer lists keeps its built-in period');
});

test('a stored policy is decoded strictly and put in the built-in order',()=>{
 const valid={requirements:[{kind:'DTA Training',audience:'Privileged Users',onlyForPrivilegedTypes:['_dta'],renewalMonths:12},{kind:'SAAR',audience:'All Users'}]};
 assert.deepEqual(decodeRequirementPolicy(valid),{requirements:[{kind:'SAAR',audience:'All Users'},{kind:'DTA Training',audience:'Privileged Users',onlyForPrivilegedTypes:['DTA'],renewalMonths:12}]});
 assert.ok(decodeRequirementPolicy(structuredClone(defaultRequirementPolicy)),'the built-in rules are a valid stored policy');
 const saar={kind:'SAAR',audience:'All Users'};
 for(const[label,value]of [
  ['not an object',[]],
  ['an extra field',{requirements:[saar],note:'x'}],
  ['no requirements',{requirements:[]}],
  ['no SAAR',{requirements:[{kind:'DoD Cyber Cert',audience:'All Users'}]}],
  ['a SAAR that expires',{requirements:[{...saar,renewalMonths:12}]}],
  ['a SAAR for privileged users only',{requirements:[{...saar,audience:'Privileged Users'}]}],
  ['an unknown evidence type',{requirements:[saar,{kind:'Badge Photo',audience:'All Users'}]}],
  ['a repeated evidence type',{requirements:[saar,saar]}],
  ['an unknown audience',{requirements:[saar,{kind:'DoD Cyber Cert',audience:'Everyone'}]}],
  ['a zero renewal period',{requirements:[saar,{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:0}]}],
  ['a renewal period over ten years',{requirements:[saar,{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:121}]}],
  ['a fractional renewal period',{requirements:[saar,{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:1.5}]}],
  ['type conditions on an all-users requirement',{requirements:[saar,{kind:'DoD Cyber Cert',audience:'All Users',onlyForPrivilegedTypes:['DTA']}]}],
  ['an empty type list',{requirements:[saar,{kind:'DTA Training',audience:'Privileged Users',onlyForPrivilegedTypes:[]}]}],
  ['types that repeat once normalized',{requirements:[saar,{kind:'DTA Training',audience:'Privileged Users',onlyForPrivilegedTypes:['DTA','dta']}]}],
  ['an unknown requirement field',{requirements:[saar,{kind:'DoD Cyber Cert',audience:'All Users',grace:30}]}],
 ] as const)assert.equal(decodeRequirementPolicy(value),undefined,label);
});

test('the editor rows round-trip the built-in rules and explain what an operator must fix',()=>{
 const draft=draftFromPolicy(),{rows}=draft,withRows=(next:typeof rows)=>({...draft,rows:next});
 assert.equal(rows.length,6);assert.deepEqual(rows.find(row=>row.kind==='8140 Cert Memo'),{kind:'8140 Cert Memo',choice:'Privileged Users',renewalMonths:'12',onlyForTypes:'',exceptWhenOnlyTypes:'DTA',instruction:'',label:''});
 assert.deepEqual([draft.dueSoonDays,draft.retentionYears],['30','5'],'the built-in windows are shown, not left blank');
 const result=policyFromDraft(draft);
 assert.ok('policy'in result&&sameRequirementPolicy(result.policy,undefined));
 assert.ok('policy'in result&&!('dueSoonDays'in result.policy)&&!('retentionYears'in result.policy),'the built-in windows are not stored');
 const edited=rows.map(row=>row.kind==='User Agreement'?{...row,choice:'Not Required' as const}:row.kind==='DoD Cyber Cert'?{...row,renewalMonths:' 6 '}:row),changed=policyFromDraft(withRows(edited));
 assert.ok('policy'in changed);
 assert.deepEqual(requiredKindsUnder(changed.policy,general),['SAAR','DoD Cyber Cert']);
 assert.equal(changed.policy.requirements[1].renewalMonths,6);
 assert.match((policyFromDraft(withRows(rows.map(row=>row.kind==='DoD Cyber Cert'?{...row,renewalMonths:'0'}:row))) as {error:string}).error,/DoD Cyber Cert: enter a renewal period from 1 to 120 months/);
 assert.match((policyFromDraft(withRows(rows.map(row=>row.kind==='DoD Cyber Cert'?{...row,renewalMonths:'six'}:row))) as {error:string}).error,/DoD Cyber Cert/);
 assert.match((policyFromDraft(withRows(rows.map(row=>row.kind==='SAAR'?{...row,choice:'Not Required' as const}:row))) as {error:string}).error,/The SAAR must stay required/);
 const timed=policyFromDraft({...draft,dueSoonDays:' 45 ',retentionYears:'7'});
 assert.ok('policy'in timed);assert.deepEqual([timed.policy.dueSoonDays,timed.policy.retentionYears],[45,7]);
 for(const[field,value]of [['dueSoonDays','0'],['dueSoonDays','181'],['dueSoonDays',''],['retentionYears','0'],['retentionYears','51'],['retentionYears','2.5']] as const)
  assert.match((policyFromDraft({...draft,[field]:value}) as {error:string}).error,field==='dueSoonDays'?/^Due Soon: .*from 1 to 180/:/^Archive retention: .*from 1 to 50/,`${field}=${value}`);
 // Type conditions only mean something for privileged users, so switching a row to all users drops them.
 const widened=policyFromDraft(withRows(rows.map(row=>row.kind==='DTA Training'?{...row,choice:'All Users' as const}:row)));
 assert.ok('policy'in widened);assert.deepEqual(widened.policy.requirements.find(item=>item.kind==='DTA Training'),{kind:'DTA Training',audience:'All Users',renewalMonths:12});
});

test('a requirement change is audited by evidence type, and a policy equal to the built-in rules is no change',()=>{
 const system:SystemRecord={id:'s1',name:'Test System',type:'Test',organization:'GOV',archived:false};
 assert.equal(describeSystemEdit(system,{...system,requirementPolicy:structuredClone(defaultRequirementPolicy)}),'');
 assert.equal(describeRequirementPolicyChange(undefined,sixMonthCyber),'DoD Cyber Cert: all users, renewed every 6 months; User Agreement no longer required; 8140 Cert Memo no longer required; Privileged User Training Cert: privileged users, renewed every 24 months; DTA Training no longer required');
 assert.match(describeSystemEdit(system,{...system,requirementPolicy:sixMonthCyber}),/^evidence requirements DoD Cyber Cert: all users, renewed every 6 months; /);
});

test('the database carries the policy: decoded strictly, rolled back cleanly, validated by the launcher, saved from Manage Systems',()=>{
 const rolled=rollbackManifestV11ToV10({version:11,systems:[{id:'s1',requirementPolicy:sixMonthCyber}],users:[]})!;
 assert.equal(rolled.version,10);assert.deepEqual(rolled.systems,[{id:'s1'}]);
 assert.equal(rollbackManifestV11ToV10({version:10,systems:[]}),undefined);
 const service=read('../app/application/manifest-service.ts'),storage=read('../portable-launcher/PortableStorage.cs'),validation=read('../portable-launcher/PortableManifestValidation.cs'),page=read('../app/page.tsx'),modal=read('../app/components/SystemsModal.tsx');
 assert.match(service,/const requirementPolicy=s\.requirementPolicy===undefined\?undefined:decodeRequirementPolicy\(s\.requirementPolicy\);if\(s\.requirementPolicy!==undefined&&!requirementPolicy\)return;/);
 assert.match(storage,/if \(version == 10\) \{ value\["version"\] = 11;version = 11; \}/);
 assert.match(storage,/ValidateSystemPendingEvidenceMoves\(system\);ValidateSystemRequirementPolicy\(system\);/);
 assert.match(validation,/internal static readonly string\[\] RequirementEvidenceKinds = \{ "SAAR", "DoD Cyber Cert", "User Agreement", "8140 Cert Memo", "Privileged User Training Cert", "DTA Training" \};/);
 assert.match(validation,/internal const int MaxRenewalMonths = 120,/);
 assert.match(page,/registerSystemTimeZones\(systems\);registerSystemRequirementPolicies\(systems\);/,'policies are registered before any status is computed');
 assert.match(page,/if\(requirementPolicy&&!sameRequirementPolicy\(requirementPolicy,undefined\)\)updated\.requirementPolicy=requirementPolicy;else delete updated\.requirementPolicy;/,'the built-in rules are never stored as a copy');
 assert.match(modal,/const requirements=policyFromDraft\(editRequirements\);if\('error'in requirements\)\{setEditError\(requirements\.error\);return\}/,'an invalid row stops the save and says why');
 // The form is taller than the window, so the reason sits beside Save Changes rather than at the top of the window.
 assert.match(modal,/\{editError&&<p className="renamer-message span2" role="alert">\{editError\}<\/p>\}<div className="system-actions">/);
 assert.match(modal,/onChange=\{draft=>\{setEditRequirements\(draft\);setEditError\(''\)\}\}/,'the reason clears once a row changes');
});
