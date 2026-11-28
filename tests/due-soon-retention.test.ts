import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {decodeRequirementPolicy,defaultRequirementPolicy,describeRequirementPolicyChange,dueSoonLabel,sameRequirementPolicy,type RequirementPolicy} from '../app/domain/requirement-policy.ts';
import {dueSoonLabelFor,registerSystemRequirementPolicies,retentionYearsFor,sharedDueSoonDays} from '../app/user-requirements.ts';
import {registerSystemTimeZones} from '../app/compliance-time-zone.ts';
import {directoryStatusFor,isDueWithin30Days} from '../app/user-status-utils.ts';
import {annualRevalidationNotice,individualNotificationBody,mixedRevalidationNotice,notificationBody,notificationStateLabel,notificationWordingFor,revalidationNoticeFor} from '../app/notification-utils.ts';
import {archiveRetentionDisposition} from '../app/workflow-utils.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';

// Synthetic records only; no operational data.
const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
const saar={kind:'SAAR',audience:'All Users'} as const;
const wide:RequirementPolicy={...structuredClone(defaultRequirementPolicy),dueSoonDays:45,retentionYears:7};
const sixMonth:RequirementPolicy={requirements:[saar,{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:6},{kind:'User Agreement',audience:'All Users',renewalMonths:12},{kind:'Privileged User Training Cert',audience:'Privileged Users',renewalMonths:24}]};

test('a policy stores its Due Soon window and retention only when they differ from the built-in 30 days and 5 years',()=>{
 assert.deepEqual(decodeRequirementPolicy({requirements:[saar],dueSoonDays:45,retentionYears:7}),{requirements:[saar],dueSoonDays:45,retentionYears:7});
 for(const value of [0,181,1.5,'45'])assert.equal(decodeRequirementPolicy({requirements:[saar],dueSoonDays:value}),undefined,`dueSoonDays ${value}`);
 for(const value of [0,51,2.5,'7'])assert.equal(decodeRequirementPolicy({requirements:[saar],retentionYears:value}),undefined,`retentionYears ${value}`);
 assert.ok(sameRequirementPolicy({...structuredClone(defaultRequirementPolicy),dueSoonDays:30,retentionYears:5},undefined),'stating the built-in values is no change');
 assert.ok(!sameRequirementPolicy(wide,undefined));
 assert.equal(describeRequirementPolicyChange(undefined,wide),'Due Soon window 30 to 45 days; archive retention 5 to 7 years');
});

test('Due Soon follows the window of the user’s own system, and its label names that window',()=>{
 registerSystemTimeZones([{id:'wide',timeZone:'UTC'},{id:'standard',timeZone:'UTC'}]);
 registerSystemRequirementPolicies([{id:'wide',requirementPolicy:wide}]);
 // The certificate is due 1 JAN 2027; on 20 NOV 2026 that is 42 days away.
 const user=(systemId:string):UserRecord=>({id:`u-${systemId}`,systemId,organization:'GOV',affiliatedOrganizations:[],last:'Ames',first:'Test',middle:'',email:'ames@example.test',disabled:false,roles:['General'],privilegedUsernames:[],privilegedTypes:[],artifacts:[{kind:'DoD Cyber Cert',filename:'Ames_Test_(GOV)_DoD_Cyber_Cert_01JAN2026.pdf.zip'}]});
 const asOf=new Date('2026-11-20T12:00:00Z');
 assert.equal(isDueWithin30Days(user('wide'),'DoD Cyber Cert',asOf),true,'inside a 45-day window');
 assert.equal(isDueWithin30Days(user('standard'),'DoD Cyber Cert',asOf),false,'outside the built-in 30 days');
 assert.equal(directoryStatusFor(user('wide'),'DoD Cyber Cert',asOf),'Due Within 30 Days','the stored status key stays the same for filters');
 assert.equal(dueSoonLabel(30),'Due Within 30 Days');assert.equal(dueSoonLabel(1),'Due Within 1 Day');assert.equal(dueSoonLabel(undefined),'Due Soon');
 assert.equal(dueSoonLabelFor(['wide']),'Due Within 45 Days');
 assert.equal(dueSoonLabelFor(['standard']),'Due Within 30 Days');
 assert.equal(sharedDueSoonDays(['wide','standard']),undefined);assert.equal(dueSoonLabelFor(['wide','standard']),'Due Soon','systems that disagree get a label true for both');
 assert.equal(retentionYearsFor('wide'),7);assert.equal(retentionYearsFor('standard'),5);
 registerSystemRequirementPolicies([]);
});

test('notices keep the built-in wording exactly and otherwise name each system’s own periods',()=>{
 const builtIn=notificationWordingFor([defaultRequirementPolicy]);
 assert.deepEqual(builtIn,{dueSoonDays:30,revalidationNotice:annualRevalidationNotice});
 assert.equal(notificationBody('Due Within 30 Days','DoD Cyber Cert',builtIn),notificationBody('Due Within 30 Days','DoD Cyber Cert'),'a system on the built-in rules sends the same draft as before');
 assert.match(notificationBody('Due Within 30 Days','DoD Cyber Cert'),/your DoD Cyber Cert is due within 30 days\.\n\nDoD Cyber Certifications, 8140 Certification Memos, DTA Training, Privileged User Training, and User Agreements must be revalidated annually\./);
 assert.equal(revalidationNoticeFor(sixMonth),'DoD Cyber Certifications must be revalidated every 6 months. User Agreements must be revalidated annually. Privileged User Training must be revalidated every 2 years.');
 assert.equal(revalidationNoticeFor({requirements:[saar]}),'','nothing expires, so nothing is said about renewal');
 const custom=notificationWordingFor([{...sixMonth,dueSoonDays:45}]);
 assert.match(notificationBody('Due Within 30 Days','DoD Cyber Cert',custom),/is due within 45 days\.\n\nDoD Cyber Certifications must be revalidated every 6 months\./);
 assert.doesNotMatch(notificationBody('Missing','User Agreement',notificationWordingFor([{requirements:[saar]}])),/revalidated/);
 const mixed=notificationWordingFor([wide,sixMonth]);
 assert.deepEqual(mixed,{dueSoonDays:undefined,revalidationNotice:mixedRevalidationNotice},'one BCC draft to systems that disagree says what is true for all of them');
 assert.match(notificationBody('Due Within 30 Days','DoD Cyber Cert',mixed),/is due soon\./);
 assert.equal(notificationStateLabel('Due Within 30 Days',45),'Due Within 45 Days');assert.equal(notificationStateLabel('Overdue',45),'Overdue');
 assert.match(individualNotificationBody([{state:'Due Within 30 Days',requirement:'DoD Cyber Cert'}],1,custom),/• DoD Cyber Cert — Due Within 45 Days/);
});

test('archived evidence moves to Superseded after the system’s retention period',()=>{
 const asOf=new Date('2026-11-27T12:00:00Z'),sixYearsOld='Ames_Test_(GOV)_DoD_Cyber_Cert_01JAN2020.pdf.zip';
 assert.equal(archiveRetentionDisposition(sixYearsOld,asOf),'Superseded','the built-in five years');
 assert.equal(archiveRetentionDisposition(sixYearsOld,asOf,7),'Archive');
 assert.equal(archiveRetentionDisposition(sixYearsOld,asOf,6),'Superseded');
});

test('every view, draft, and archive move reads the system’s own window and retention',()=>{
 const launcher=read('../portable-launcher/PortableStorage.cs'),validation=read('../portable-launcher/PortableManifestValidation.cs'),browser=read('../app/evidence-storage.ts'),page=read('../app/page.tsx'),header=read('../app/components/DirectoryHeader.tsx'),messages=read('../app/components/MessageAutomation.tsx'),rules=read('../app/compliance-rules.ts');
 assert.doesNotMatch(launcher,/AddYears\(-5\)|EvidenceOlderThanYears\(filename, 5\)/,'no archive move keeps a fixed five years');
 assert.equal(launcher.match(/EvidenceOlderThanYears\(filename, RetentionYearsFor\(systemId\)\)/g)?.length,2);
 assert.match(launcher,/int retentionYears = RetentionYearsFor\(systemId\);/);
 assert.equal(launcher.match(/AddYears\(-retentionYears\)/g)?.length,2);
 assert.match(validation,/internal const int MaxRenewalMonths = 120, MaxDueSoonDays = 180, DefaultRetentionYears = 5, MaxRetentionYears = 50;/);
 assert.match(validation,/cached\.Item1 == stamp\) return cached\.Item2;/,'the database is parsed again only after it changes');
 assert.equal(browser.match(/archiveRetentionDisposition\([^)]*,new Date\(\),activeRetentionYears\(\)\)/g)?.length,2);
 assert.match(rules,/days<=dueSoonDaysUnder\(policy\)\?days:undefined/);
 assert.match(page,/<span>Users \{dueSoonLabelFor\(\[effectiveSelected\]\)\}<\/span>/);
 assert.match(page,/individualNotificationBody\(issues,attemptNumber,notificationWordingFor\(\[requirementPolicyFor\(user\.systemId\)\]\)\)/);
 assert.match(header,/<option value="Due Within 30 Days">\{props\.dueSoonLabel\}<\/option>/,'the filter keeps its stored value while its text follows the system');
 assert.match(messages,/wording=notificationWordingFor\(systemIds\.map\(requirementPolicyFor\)\),subject=outlookDraftSubject\('Action Required',systemName,wording\.labels\?\.\[selectedKind\]\?\?selectedKind,notificationStateLabel\(state,wording\.dueSoonDays\)\),body=notificationBody\(state,selectedKind,wording\)/);
});
