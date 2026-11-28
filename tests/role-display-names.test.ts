import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {decodeRequirementPolicy,defaultRequirementPolicy,describeRequirementPolicyChange,roleLabelUnder,sameRequirementPolicy,type RequirementPolicy} from '../app/domain/requirement-policy.ts';
import {draftFromPolicy,policyFromDraft} from '../app/application/requirement-policy-draft.ts';
import {registerSystemRequirementPolicies,roleLabelFor} from '../app/user-requirements.ts';

// Synthetic records only; no operational data.
const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
const saar={kind:'SAAR',audience:'All Users'} as const;
const renamed:RequirementPolicy={...structuredClone(defaultRequirementPolicy),roleLabels:{General:'Standard',Privileged:'Elevated'}};

test('role names are short plain names, and the two roles never read the same',()=>{
 assert.deepEqual(decodeRequirementPolicy(renamed)?.roleLabels,{General:'Standard',Privileged:'Elevated'});
 assert.equal(roleLabelUnder(renamed,'General'),'Standard');assert.equal(roleLabelUnder(defaultRequirementPolicy,'Privileged'),'Privileged');
 assert.equal(roleLabelUnder(renamed,'DTA'),'DTA','anything else keeps its own name');
 assert.ok(decodeRequirementPolicy({requirements:[saar],roleLabels:{Privileged:'Elevated'}}),'one role may be renamed alone');
 for(const[label,roleLabels]of [
  ['empty',{}],['unknown role',{Admin:'Administrator'}],['other role’s name',{General:'Privileged'}],['same display name',{General:'Standard',Privileged:'standard'}],
  ['bad character',{General:'Standard <1>'}],['too long',{General:'S'.repeat(41)}],['not text',{General:7}],
 ] as const)assert.equal(decodeRequirementPolicy({requirements:[saar],roleLabels}),undefined,label);
 assert.ok(!sameRequirementPolicy(renamed,undefined));
 assert.equal(describeRequirementPolicyChange(undefined,renamed),'General role shown as Standard; Privileged role shown as Elevated');
});

test('each system shows its own role names, and the editor stores only names that differ',()=>{
 registerSystemRequirementPolicies([{id:'renamed',requirementPolicy:renamed},{id:'standard'}]);
 assert.equal(roleLabelFor('Privileged','renamed'),'Elevated');assert.equal(roleLabelFor('Privileged','standard'),'Privileged');
 registerSystemRequirementPolicies([]);
 const draft=draftFromPolicy(renamed);assert.deepEqual([draft.generalRole,draft.privilegedRole],['Standard','Elevated']);
 const round=policyFromDraft(draft);assert.ok('policy'in round);assert.deepEqual(round.policy.roleLabels,renamed.roleLabels);
 const same=policyFromDraft({...draftFromPolicy(),generalRole:'General',privilegedRole:' '});
 assert.ok('policy'in same&&same.policy.roleLabels===undefined,'a role shown by its own name stores nothing');
 assert.match((policyFromDraft({...draftFromPolicy(),generalRole:'Privileged'}) as {error:string}).error,/^General role: Privileged is already the name of the Privileged role\./);
 assert.match((policyFromDraft({...draftFromPolicy(),generalRole:'Team',privilegedRole:'team'}) as {error:string}).error,/is already the name of the/);
});

test('screens show role names while stored roles, SAAR markers, and the audit log keep the built-in names',()=>{
 const page=read('../app/page.tsx'),header=read('../app/components/DirectoryHeader.tsx'),modal=read('../app/components/UserModal.tsx'),addUser=read('../app/components/AddUser.tsx'),csv=read('../app/csv-utils.ts'),validation=read('../portable-launcher/PortableManifestValidation.cs');
 assert.match(page,/\{u\.roles\.map\(r=><span key=\{r\}>\{roleLabelFor\(r,u\.systemId\)\}<\/span>\)\}/);
 assert.match(header,/<option value="General">\{props\.roleLabels\?\.General\?\?'General'\}<\/option><option value="Privileged">\{props\.roleLabels\?\.Privileged\?\?'Privileged'\}<\/option>/,'the filter value stays the stored role');
 assert.match(modal,/<option value="General">\{roleLabelFor\('General',draft\.systemId\)\}<\/option>/);
 assert.match(addUser,/<option value="Privileged">\{roleLabelFor\('Privileged',system\.id\)\}<\/option>/);
 assert.match(modal,/changed roles from \$\{user\.roles\.join\(', '\)\|\|'none'\} to \$\{draft\.roles\.join\(', '\)\|\|'none'\}/,'the audit log keeps the stored roles');
 assert.match(csv,/user\.roles\.map\(role=>roleLabelFor\(role,system\.id\)\)\.join\('; '\)/);
 assert.match(validation,/private static void ValidateRoleLabels\(object raw\)/);
});
