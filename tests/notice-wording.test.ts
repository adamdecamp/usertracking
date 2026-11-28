import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {decodeRequirementPolicy,defaultRequirementPolicy,describeRequirementPolicyChange,sameRequirementPolicy,type RequirementPolicy} from '../app/domain/requirement-policy.ts';
import {draftFromPolicy,policyFromDraft} from '../app/application/requirement-policy-draft.ts';
import {dodCyberTrainingUrl,individualNotificationBody,notificationBody,notificationWordingFor} from '../app/notification-utils.ts';

// Synthetic records only; no operational data.
const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
const saar={kind:'SAAR',audience:'All Users'} as const;
const worded:RequirementPolicy={...structuredClone(defaultRequirementPolicy),noticeWording:{greeting:'Hello,',closing:'Questions? Contact the ALPHA help desk.',instructions:[{kind:'DoD Cyber Cert',text:'Complete the annual awareness course on the ALPHA training portal.'}]}};

test('a system’s notice wording is plain text of bounded length for evidence types it knows',()=>{
 assert.deepEqual(decodeRequirementPolicy(worded)?.noticeWording,worded.noticeWording);
 const base={requirements:[saar]};
 for(const[label,noticeWording]of [
  ['empty',{}],['unknown field',{signature:'x'}],
  ['multi-line greeting',{greeting:'Hello\nthere'}],['padded greeting',{greeting:' Hello,'}],['long greeting',{greeting:'x'.repeat(61)}],
  ['long closing',{closing:'x'.repeat(301)}],['empty closing',{closing:''}],
  ['unknown type',{instructions:[{kind:'Badge Training',text:'x'}]}],['repeated type',{instructions:[{kind:'SAAR',text:'a'},{kind:'SAAR',text:'b'}]}],
  ['long instruction',{instructions:[{kind:'SAAR',text:'x'.repeat(601)}]}],['no instructions',{instructions:[]}],
 ] as const)assert.equal(decodeRequirementPolicy({...base,noticeWording}),undefined,label);
 assert.ok(decodeRequirementPolicy({requirements:[saar],customTypes:[{name:'Badge Training',code:'Badge_Training'}],noticeWording:{instructions:[{kind:'Badge Training',text:'Bring your badge to the security office.'}]}}),'a custom type can have an instruction');
 assert.ok(!sameRequirementPolicy(worded,undefined));
 assert.equal(describeRequirementPolicyChange(undefined,worded),'notice greeting to "Hello,"; notice closing to "Questions? Contact the ALPHA help desk."; DoD Cyber Cert notice instruction set');
});

test('drafts use the system’s greeting, closing, and instructions, and keep the built-in text otherwise',()=>{
 const builtIn=notificationWordingFor([defaultRequirementPolicy]);
 assert.equal(notificationBody('Missing','DoD Cyber Cert',builtIn),notificationBody('Missing','DoD Cyber Cert'),'a system on the built-in wording sends the same draft as before');
 const wording=notificationWordingFor([worded]),body=notificationBody('Missing','DoD Cyber Cert',wording);
 assert.match(body,/^Hello,\n\n/);
 assert.match(body,/\n\nComplete the annual awareness course on the ALPHA training portal\.\n\n/);
 assert.doesNotMatch(body,new RegExp(dodCyberTrainingUrl.replaceAll('.','\\.')),'the instruction replaces the built-in link');
 assert.match(body,/\n\nQuestions\? Contact the ALPHA help desk\.$/);
 assert.match(notificationBody('Missing','User Agreement',wording),/^Hello,[\s\S]*Please complete and return the User Agreement/,'types without an instruction keep the built-in request');
 const individual=individualNotificationBody([{state:'Missing',requirement:'User Agreement'},{state:'Overdue',requirement:'DoD Cyber Cert'}],1,wording);
 assert.match(individual,/^Hello,\n\n/);
 assert.match(individual,/Complete the annual awareness course on the ALPHA training portal\.\n\nPlease complete and return the attached User Agreement\./,'built-in order: the Cyber instruction, then the User Agreement');
 assert.match(individual,/Questions\? Contact the ALPHA help desk\.$/);
 const mixed=notificationWordingFor([worded,defaultRequirementPolicy]);
 assert.equal(mixed.greeting,undefined);assert.equal(mixed.closing,undefined);assert.equal(mixed.instructions,undefined);
 assert.match(notificationBody('Missing','DoD Cyber Cert',mixed),/^Sir\/Ma'am,[\s\S]*Thank you for your assistance\.$/,'one draft to systems that disagree uses the built-in text');
});

test('the editor stores only wording that differs from the built-in text, and drops it with a removed type',()=>{
 const draft=draftFromPolicy(worded);
 assert.equal(draft.greeting,'Hello,');assert.equal(draft.rows.find(row=>row.kind==='DoD Cyber Cert')?.instruction,'Complete the annual awareness course on the ALPHA training portal.');
 const round=policyFromDraft(draft);assert.ok('policy'in round);assert.deepEqual(round.policy.noticeWording,worded.noticeWording);
 const plain=policyFromDraft({...draftFromPolicy(),greeting:" Sir/Ma'am, ",closing:''});
 assert.ok('policy'in plain&&plain.policy.noticeWording===undefined&&sameRequirementPolicy(plain.policy,undefined),'the built-in greeting typed back in is no change');
 assert.match((policyFromDraft({...draftFromPolicy(),greeting:'x'.repeat(61)}) as {error:string}).error,/^Notice greeting: use one line of 60/);
 const badge:RequirementPolicy={requirements:[saar,{kind:'Badge Training',audience:'All Users'}],customTypes:[{name:'Badge Training',code:'Badge_Training'}],noticeWording:{instructions:[{kind:'Badge Training',text:'Bring your badge.'}]}};
 const removed=policyFromDraft({...draftFromPolicy(badge),rows:draftFromPolicy(badge).rows.filter(row=>!row.custom)});
 assert.ok('policy'in removed);assert.equal(removed.policy.noticeWording,undefined,'a removed type takes its instruction with it');
});

test('the launcher validates notice wording, and the editor offers it for every type',()=>{
 const validation=read('../portable-launcher/PortableManifestValidation.cs'),editor=read('../app/components/RequirementPolicyEditor.tsx');
 assert.match(validation,/if \(policy\.ContainsKey\("noticeWording"\)\) ValidateNoticeWording\(policy\["noticeWording"\], customNames\);/);
 assert.match(validation,/internal const int MaxGreetingLength = 60, MaxClosingLength = 300, MaxInstructionLength = 600;/);
 assert.match(validation,/!text\.Any\(Char\.IsControl\)/,'one plain line');
 assert.match(editor,/aria-label=\{`\$\{label\} Notice Instruction`\}/);
 assert.match(editor,/aria-label="Notice Greeting"/);assert.match(editor,/aria-label="Notice Closing"/);
});
