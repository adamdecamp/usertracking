import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {artifactKindFromFilename,artifactStorageFolder,canonicalArtifactKind,canonicalEvidenceFilename,canonicalManualEvidenceFilename,organizationArtifactStorageFolder,registerCustomEvidenceTypes} from '../app/filename-utils.ts';
import {addedCustomTypes,customCodeInsideBuiltInName,customTypeClashes,customTypeConflict,customTypeProblem,decodeRequirementPolicy,removedCustomTypes,defaultRequirementPolicy,describeRequirementPolicyChange,otherSystemCustomTypes,type RequirementPolicy} from '../app/domain/requirement-policy.ts';
import {builtInRulesKeepingCustomTypes,draftFromPolicy,newCustomRow,policyFromDraft,suggestedCode} from '../app/application/requirement-policy-draft.ts';
import {evidenceKindsFor,evidenceKindsForSystems,registerSystemRequirementPolicies,requiredKindsForUser} from '../app/user-requirements.ts';
import {registerSystemTimeZones} from '../app/compliance-time-zone.ts';
import {statusFor} from '../app/user-status-utils.ts';
import {notificationFilenameStandard} from '../app/notification-utils.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';

// Synthetic records only; no operational data.
const read=(path:string)=>readFileSync(new URL(path,import.meta.url),'utf8');
const badge={name:'Badge Training',code:'Badge_Training'},saar={kind:'SAAR',audience:'All Users'} as const;
const badgePolicy:RequirementPolicy={requirements:[saar,{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:12},{kind:'Badge Training',audience:'All Users',renewalMonths:6}],customTypes:[badge]};
const user=(systemId:string,artifacts:UserRecord['artifacts']):UserRecord=>({id:`u-${systemId}`,systemId,organization:'GOV',affiliatedOrganizations:[],last:'Ames',first:'Test',middle:'',email:'ames@example.test',disabled:false,roles:['General'],privilegedUsernames:[],privilegedTypes:[],artifacts});

test('a custom type needs a plain name and a filename code the built-in rules cannot read as another type',()=>{
 assert.equal(customTypeProblem(badge),undefined);
 assert.equal(customTypeProblem({name:'Insider Threat-2',code:'Insider_Threat_2'}),undefined);
 for(const name of ['B','9 Lives','Badge  Training','Badge_Training','Ends With Space ','x'.repeat(41)])assert.match(customTypeProblem({name,code:'Badge_Training'})!,/3 to 40 letters/,name);
 for(const name of ['User Agreement','dod cyber cert','Gen User Agreement','Privileged User Training','DTA Training Cert','Archive','Superseded','Incoming'])assert.match(customTypeProblem({name,code:'Badge_Training'})!,/already a built-in/,name);
 for(const code of ['B','Badge Training','Badge__Training','_Badge','1234'])assert.match(customTypeProblem({name:'Badge Training',code})!,/filename code of 2 to 40/,code);
 assert.match(customTypeProblem({name:'Awareness Course',code:'Cyber_Awareness'})!,/would be read as DoD Cyber Cert/);
 assert.match(customTypeProblem({name:'Signed Form',code:'Signed_Agreement'})!,/would be read as User Agreement/);
 assert.match(customTypeProblem({name:'badge training',code:'Other_Code'},[badge])!,/listed twice/);
 assert.match(customTypeProblem({name:'Other Name',code:'BADGE_training'},[badge])!,/used twice/);
});

test('a stored policy may define custom types and require them; anything else about them is refused',()=>{
 assert.deepEqual(decodeRequirementPolicy(badgePolicy),badgePolicy);
 assert.equal(decodeRequirementPolicy({...badgePolicy,customTypes:undefined}),undefined,'a requirement for an undefined type');
 assert.equal(decodeRequirementPolicy({...badgePolicy,customTypes:[]}),undefined);
 assert.equal(decodeRequirementPolicy({...badgePolicy,customTypes:[badge,badge]}),undefined);
 assert.equal(decodeRequirementPolicy({...badgePolicy,customTypes:[{...badge,folder:'x'}]}),undefined);
 assert.equal(decodeRequirementPolicy({requirements:[saar],customTypes:Array.from({length:11},(_,index)=>({name:`Type ${String.fromCharCode(65+index)}`,code:`Type_${String.fromCharCode(65+index)}`}))}),undefined,'at most 10');
 assert.deepEqual(decodeRequirementPolicy({requirements:[{kind:'Badge Training',audience:'All Users'},saar],customTypes:[badge]})!.requirements.map(item=>item.kind),['SAAR','Badge Training'],'built-in types first, then custom types');
 assert.equal(describeRequirementPolicyChange(undefined,badgePolicy),'added evidence type Badge Training (filename code Badge_Training); User Agreement no longer required; 8140 Cert Memo no longer required; Privileged User Training Cert no longer required; DTA Training no longer required; Badge Training: all users, renewed every 6 months');
 assert.equal(describeRequirementPolicyChange(badgePolicy,{requirements:[saar,{kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:12}]}),'removed evidence type Badge Training; Badge Training no longer required');
});

test('a registered custom code is recognized in filenames, named in new filenames, and gets its own folder',()=>{
 const file='Ames_Test_(GOV)_Badge_Training_01JAN2026.pdf';
 assert.equal(artifactKindFromFilename(file),undefined,'unknown before any system defines it');
 registerCustomEvidenceTypes([badge]);
 assert.equal(artifactKindFromFilename(file),'Badge Training','the recognition cache was cleared');
 assert.equal(artifactKindFromFilename('Ames_Test_(GOV)_badge-training_completion_01JAN2026.pdf'),'Badge Training','code words in a row, any case or separator');
 assert.equal(artifactKindFromFilename('Ames_Test_(GOV)_Training_Badge_01JAN2026.pdf'),undefined,'not the words out of order');
 assert.equal(artifactKindFromFilename('Ames_Test_(GOV)_GEN_SAAR_01JAN2026.pdf'),'SAAR');
 assert.equal(artifactKindFromFilename('Ames_Test_(GOV)_DoD_Cyber_Cert_01JAN2026.pdf'),'DoD Cyber Cert');
 assert.equal(canonicalArtifactKind('badge training'),'Badge Training');
 assert.equal(artifactStorageFolder('Badge Training'),'Badge Training');
 assert.equal(organizationArtifactStorageFolder('Badge Training','GOV'),'GOV Badge Training');
 assert.equal(canonicalManualEvidenceFilename({filename:'upload_01JAN2026.pdf',kind:'Badge Training',last:'Ames',first:'Test',organization:'GOV'}),'Ames_Test_(GOV)_Badge_Training_01JAN2026.pdf.zip');
 assert.equal(canonicalEvidenceFilename('Ames_Test_(GOV)_badge_training_01JAN2026.pdf'),'Ames_Test_(GOV)_Badge_Training_01JAN2026.pdf');
 assert.equal(notificationFilenameStandard('Badge Training').format,'Last_First_(ORG)_Badge_Training_DDMMMYYYY.pdf');
 registerCustomEvidenceTypes([]);
 assert.equal(artifactKindFromFilename(file),undefined,'forgotten once no system defines it');
});

test('each system lists, requires, and renews its own custom types, and every system’s types are recognized',()=>{
 registerSystemTimeZones([{id:'badges',timeZone:'UTC'},{id:'standard',timeZone:'UTC'}]);
 registerSystemRequirementPolicies([{id:'badges',requirementPolicy:badgePolicy},{id:'standard'},{id:'late',requirementPolicy:{requirements:[saar],customTypes:[{name:'Badge Course',code:'Badge_Training'}]}}]);
 assert.deepEqual(evidenceKindsFor('badges').slice(6),['Badge Training']);
 assert.deepEqual(evidenceKindsFor('standard').length,6);
 assert.deepEqual(evidenceKindsForSystems(['standard','badges','late']).slice(6),['Badge Training','Badge Course']);
 assert.equal(artifactKindFromFilename('Ames_Test_(GOV)_Badge_Training_01JAN2026.pdf'),'Badge Training','a code another system registered first keeps its first owner');
 assert.deepEqual(requiredKindsForUser({systemId:'badges',roles:['General'],privilegedTypes:[]}),['SAAR','DoD Cyber Cert','Badge Training']);
 const asOf=new Date('2026-11-27T12:00:00Z'),held=user('badges',[{kind:'Badge Training',filename:'Ames_Test_(GOV)_Badge_Training_01MAR2026.pdf.zip'}]);
 assert.equal(statusFor(held,'Badge Training',asOf),'Overdue','renewed every 6 months');
 assert.equal(statusFor(user('badges',[]),'Badge Training',asOf),'Missing');
 registerSystemRequirementPolicies([]);
});

test('the editor adds, names, and removes custom types and explains what to fix',()=>{
 const draft=draftFromPolicy(badgePolicy);
 assert.deepEqual(draft.rows.at(-1),{kind:'Badge Training',choice:'All Users',renewalMonths:'6',onlyForTypes:'',exceptWhenOnlyTypes:'',custom:true,code:'Badge_Training',saved:true,instruction:'',label:''});
 const round=policyFromDraft(draft);assert.ok('policy'in round);assert.deepEqual(round.policy,badgePolicy);
 assert.equal(suggestedCode(' Insider Threat - Annual '),'Insider_Threat_Annual');
 const added=policyFromDraft({...draft,rows:[...draft.rows,{...newCustomRow(),kind:'Insider Threat'}]});
 assert.ok('policy'in added);assert.deepEqual(added.policy.customTypes?.at(-1),{name:'Insider Threat',code:'Insider_Threat'},'a blank code is made from the name');
 assert.deepEqual(added.policy.requirements.at(-1),{kind:'Insider Threat',audience:'All Users',renewalMonths:12},'a new type starts required for all users, renewed yearly');
 assert.match((policyFromDraft({...draft,rows:[...draft.rows,newCustomRow()]}) as {error:string}).error,/^New evidence type: Use 3 to 40 letters/);
 assert.match((policyFromDraft({...draft,rows:[...draft.rows,{...newCustomRow(),kind:'Cyber Course',code:'Cyber_Awareness'}]}) as {error:string}).error,/^Cyber Course: Files named with Cyber_Awareness would be read as DoD Cyber Cert/);
 const removed=policyFromDraft({...draft,rows:draft.rows.filter(row=>!row.custom)});
 assert.ok('policy'in removed);assert.equal(removed.policy.customTypes,undefined);assert.ok(!removed.policy.requirements.some(item=>item.kind==='Badge Training'),'removing a type drops its requirement');
});

test('removing a custom type never deletes an exception filed under it',()=>{
 const service=read('../app/application/manifest-service.ts');
 assert.match(service,/const kindsBySystem=new Map\(systems\.map\(system=>\[system\.id,new Set\(evidenceKindsUnder\(system\.requirementPolicy\?\?defaultRequirementPolicy\)\)\]\)\);/);
 assert.match(service,/const exceptionKindKept=\(systemKinds:Set<string>\|undefined,kind:string\)=>!!systemKinds\?\.has\(kind\)\|\|customTypeNameShape\(kind\);/);
 assert.match(service,/exceptionKindKept\(systemKinds,canonicalArtifactKind\(\(exception as ComplianceException\)\.artifact\)\)/);
 assert.doesNotMatch(service,/artifactKinds\.includes/,'no exception is checked against the built-in list alone');
});

test('a saved custom type keeps its name and code, because its evidence is filed under them',()=>{
 const draft=draftFromPolicy(badgePolicy);
 assert.equal(draft.rows.at(-1)!.saved,true);
 assert.equal(newCustomRow().saved,undefined,'a new type can still be named');
 const editor=read('../app/components/RequirementPolicyEditor.tsx');
 assert.match(editor,/value=\{row\.kind\} readOnly=\{row\.saved\}/);
 assert.match(editor,/aria-label=\{`\$\{label\} Filename Code`\} maxLength=\{40\} readOnly=\{row\.saved\}/);
});

test('Use Built-in Rules resets the built-in rules and keeps the system’s custom types',()=>{
 const customised:RequirementPolicy={...badgePolicy,dueSoonDays:45,typeLabels:[{kind:'SAAR',label:'Access Request'}],noticeWording:{greeting:'Hello,',instructions:[{kind:'Badge Training',text:'Bring your badge.'}]}};
 const reset=builtInRulesKeepingCustomTypes(draftFromPolicy(customised)),result=policyFromDraft(reset);
 assert.ok('policy'in result);
 assert.deepEqual(result.policy.customTypes,[badge],'the custom type stays');
 assert.deepEqual(result.policy.requirements.find(item=>item.kind==='Badge Training'),{kind:'Badge Training',audience:'All Users',renewalMonths:6},'with its own requirement');
 assert.deepEqual(result.policy.noticeWording,{instructions:[{kind:'Badge Training',text:'Bring your badge.'}]},'and its own instruction, while the greeting returns to the built-in text');
 assert.equal(result.policy.dueSoonDays,undefined);assert.equal(result.policy.typeLabels,undefined);
 assert.deepEqual(result.policy.requirements.filter(item=>item.kind!=='Badge Training'),defaultRequirementPolicy.requirements,'the built-in types follow the built-in rules');
 assert.match(read('../app/components/RequirementPolicyEditor.tsx'),/onClick=\{\(\)=>onChange\(builtInRulesKeepingCustomTypes\(draft\)\)\}>Use Built-in Rules</);
});

test('a short custom type name never makes an organization folder look like a type folder',()=>{
 const storage=read('../portable-launcher/PortableStorage.cs'),systemStorage=read('../app/system-storage.ts'),evidence=read('../app/evidence-storage.ts');
 assert.match(storage,/AllArtifactDirectoryNames\(\)\.Except\(ArtifactDirectoryNames\)\.Any\(item => String\.Equals\(value, item, StringComparison\.OrdinalIgnoreCase\) \|\| parent\.Length > 0 && String\.Equals\(value, parent \+ " " \+ item, StringComparison\.OrdinalIgnoreCase\)\)/,'custom folders match exactly');
 assert.match(storage,/artifactStorage = IsArtifactStorageDirectory\(directory\)/);
 assert.match(storage,/if \(IsManagedStorageDirectory\(name\) \|\| IsArtifactStorageDirectory\(directory\) \|\| reparsePoint\) continue;/);
 assert.match(systemStorage,/if\(artifactKinds\.includes\(kind\)\)return value===folder\|\|value\.endsWith\(` \$\{folder\}`\);return value===folder\|\|!!parentName\.trim\(\)&&value===organizationArtifactStorageFolder\(kind,parentName\.trim\(\)\)\?\.toLowerCase\(\)/);
 assert.match(evidence,/isArtifact=organizationArtifactDirectory\(name,current\.path\.split\('\/'\)\.at\(-1\)\?\?''\)/);
});

test('editor hints wrap anywhere, so a sample filename never widens a narrow window',()=>{
 // A custom type's hint shows a filename with no spaces; without this, the editor scrolled sideways at 360 px wide.
 assert.match(read('../app/globals.css'),/\.requirement-row small\{grid-column:1\/-1;color:var\(--rc-56675f,#56675f\);overflow-wrap:anywhere\}/);
});

test('one filename code means one type in every system',()=>{
 const other=[{name:'Bravo',types:[badge]}];
 assert.equal(customTypeConflict([badge],other),undefined,'the same type in two systems is fine');
 assert.equal(customTypeConflict([{name:'Badge Course',code:'badge_training'}],other),'The filename code badge_training already means Badge Training in Bravo. Use another code, or name this type Badge Training.');
 assert.equal(customTypeConflict([{name:'badge training',code:'Badge_Course'}],other),'badge training already uses the filename code Badge_Training in Bravo. Use that code, or another name.');
 assert.deepEqual(otherSystemCustomTypes([{id:'a',name:'Alpha',requirementPolicy:badgePolicy},{id:'b',name:'Bravo'},{id:'c',name:'Charlie',requirementPolicy:badgePolicy}],'a'),[{name:'Charlie',types:[badge]}]);
 const page=read('../app/page.tsx'),modal=read('../app/components/SystemsModal.tsx');
 assert.match(page,/const typeConflict=customTypeConflict\(addedCustomTypes\(requirementPolicy,previous\.requirementPolicy\),otherSystemCustomTypes\(systems,next\.id\)\);if\(typeConflict\)throw new Error\(typeConflict\);/);
 assert.match(modal,/const typeConflict=customTypeConflict\(addedCustomTypes\(requirements\.policy,system\.requirementPolicy\),otherSystemCustomTypes\(systems,system\.id\)\);if\(typeConflict\)\{setEditError\(typeConflict\);return\}/,'the reason shows beside Save Changes');
});

test('a clash already saved on two workstations never blocks other edits, but a new clashing type is still refused',()=>{
 const policy=(name:string):RequirementPolicy=>decodeRequirementPolicy({requirements:[saar,{kind:name,audience:'All Users',renewalMonths:12}],customTypes:[{name,code:'BADGE'}]})!;
 const alpha=policy('Building Badge'),others=[{name:'Bravo',types:[...policy('Badge Training').customTypes!,{name:'Badge Course',code:'BDG_CRS'}]}];
 const draft=draftFromPolicy(alpha);draft.dueSoonDays='45';
 const edited=policyFromDraft(draft);assert.ok('policy'in edited);
 assert.deepEqual(addedCustomTypes(edited.policy,alpha),[],'a saved type is not checked again');
 assert.equal(customTypeConflict(addedCustomTypes(edited.policy,alpha),others),undefined,'changing the Due Soon window is allowed');
 const added=policyFromDraft({...draft,rows:[...draft.rows,{...newCustomRow(),kind:'Gate Pass',code:'BDG_CRS'}]});assert.ok('policy'in added);
 assert.deepEqual(addedCustomTypes(added.policy,alpha),[{name:'Gate Pass',code:'BDG_CRS'}]);
 assert.match(customTypeConflict(addedCustomTypes(added.policy,alpha),others)??'',/^The filename code BDG_CRS already means Badge Course in Bravo/,'a new type that clashes is still refused');
 assert.deepEqual(addedCustomTypes(alpha,undefined),alpha.customTypes,'every type is new to a system that had none');
});

test('the launcher accepts each system’s custom folders, learns them on every read, and creates only built-in folders up front',()=>{
 const storage=read('../portable-launcher/PortableStorage.cs'),validation=read('../portable-launcher/PortableManifestValidation.cs'),page=read('../app/page.tsx');
 assert.equal(storage.match(/AllArtifactDirectoryNames\(\)\./g)?.length,3,'store, folder recognition, and canonical folder all know custom types');
 assert.match(storage,/string custom = KnownCustomTypeName\(kind\);if \(custom != null\) return custom;\s*throw new InvalidDataException\("The associated evidence document type is invalid\."\);/);
 assert.match(storage,/RememberCustomTypesFromCatalog\(path\);cacheHit = true;return cached\.Manifest;/);
 assert.match(storage,/foreach \(string folder in ArtifactDirectoryNames\) Directory\.CreateDirectory/,'organization folders are pre-created only for built-in types, so no system gets another system’s folders');
 assert.match(validation,/foreach \(string name in customNames\) KnownCustomTypeNames\[name\] = name;/);
 assert.match(validation,/internal const int MaxCustomTypes = 10;/);
 assert.match(page,/const customColumns=useMemo\(\(\)=>\(systemsById\.get\(effectiveSelected\)\?\.requirementPolicy\?\.customTypes\?\?\[\]\)/);
 assert.match(page,/directoryColumns=\{systemColumns\} visibleColumnKinds=\{shownColumnKinds\}/);
 assert.match(page,/setVisibleColumnKinds=\{chooseColumns\}/);
});

test('a custom code never takes over a file that names a built-in type in full',()=>{
 const builtIn=['User_Agreement','GEN_USER_AGREEMENT','DoD_Cyber_Cert','8140_Cert_Memo','Privileged_User_Training_Cert','DTA_Training'];
 for(const code of ['USER','CYBER','TRAINING','CERT','GEN','DOD','MEMO','DTA','USER_TRAINING']){
  registerCustomEvidenceTypes([{name:'Probe Type',code}]);
  for(const name of builtIn)assert.notEqual(artifactKindFromFilename(`Doe_Jane_(ORG)_${name}_01JAN2026.pdf.zip`),'Probe Type',`${code} must not take ${name}`);
 }
 registerCustomEvidenceTypes([{name:'Probe Type',code:'TRAINING'}]);
 assert.equal(artifactKindFromFilename('Doe_Jane_(ORG)_DTA_Training_01JAN2026.pdf.zip'),'DTA Training');
 assert.equal(artifactKindFromFilename('Doe_Jane_(ORG)_Privileged_User_Training_Cert_01JAN2026.pdf.zip'),'Privileged User Training Cert');
 registerCustomEvidenceTypes([]);
});

test('the longest custom code found in a filename wins',()=>{
 const badge={name:'Badge',code:'BADGE'},training={name:'Badge Training',code:'Badge_Training'};
 for(const order of [[badge,training],[training,badge]]){
  registerCustomEvidenceTypes(order);
  assert.equal(artifactKindFromFilename('Doe_Jane_(ORG)_Badge_Training_01JAN2026.pdf.zip'),'Badge Training');
  assert.equal(artifactKindFromFilename('Doe_Jane_(ORG)_Badge_01JAN2026.pdf.zip'),'Badge');
 }
 registerCustomEvidenceTypes([]);
});

test('a new custom code that is part of a built-in name is refused, but a saved one still loads and saves',()=>{
 for(const code of ['TRAINING','Cert','User','DTA','Cyber_Cert','USER_TRAINING'])assert.match(customCodeInsideBuiltInName(code)??'',/is part of the built-in name/,code);
 for(const code of ['Badge_Training','Insider_Threat','Badge','Training_Refresher'])assert.equal(customCodeInsideBuiltInName(code),undefined,code);
 const draft=draftFromPolicy(badgePolicy);
 assert.match((policyFromDraft({...draft,rows:[...draft.rows,{...newCustomRow(),kind:'Training'}]}) as {error:string}).error,/^Training: The filename code Training is part of the built-in name Privileged_User_Training_Cert, so other files with those words would be read as this type\. Add a word of your own, such as Badge_Training\.$/);
 const legacy={...badgePolicy,customTypes:[{name:'Annual Training',code:'TRAINING'}],requirements:[...badgePolicy.requirements.filter(item=>item.kind!=='Badge Training'),{kind:'Annual Training',audience:'All Users' as const}]};
 assert.ok(decodeRequirementPolicy(legacy),'a saved database with such a code still loads');
 assert.ok('policy'in policyFromDraft(draftFromPolicy(decodeRequirementPolicy(legacy)!)),'its saved type does not block other edits');
 const page=read('../app/page.tsx');
 assert.match(page,/filter\(type=>!savedCodes\.has\(`\$\{type\.name\}\\u0001\$\{type\.code\}`\)\)\.map\(type=>customCodeInsideBuiltInName\(type\.code\)\)\.find\(Boolean\);if\(codeProblem\)throw new Error\(codeProblem\)/);
});

test('Notices and Daily Sync use only the types the systems in scope know',()=>{
 registerSystemRequirementPolicies([{id:'sys-badge',requirementPolicy:badgePolicy},{id:'sys-plain'}]);
 assert.ok(!evidenceKindsForSystems(['sys-plain']).includes('Badge Training'),'a system without the type does not list it');
 assert.ok(evidenceKindsForSystems(['sys-plain','sys-badge']).includes('Badge Training'));
 registerSystemRequirementPolicies([]);
 const notices=read('../app/components/MessageAutomation.tsx');
 assert.match(notices,/scopeKinds=evidenceKindsForSystems\(sys==='all'\?systems\.filter\(s=>!s\.archived\)\.map\(s=>s\.id\):\[sys\]\),availableKinds=availableNotificationKinds\(state,scopeKinds\),selectedKind=notificationKindForState\(state,kind,scopeKinds\)/);
 assert.match(notices,/setKind\(current=>notificationKindForState\(next,current,scopeKinds\)\)/);
 const page=read('../app/page.tsx');
 assert.match(page,/const syncKinds=evidenceKindsUnder\(sourceSystem\?\.requirementPolicy\?\?defaultRequirementPolicy\);/);
 assert.match(page,/const kind=legacy8570\?'8140 Cert Memo':syncKinds\.find\(/,'the organize step files only this system’s types');
 assert.match(page,/kind=syncKinds\.find\(candidate=>candidate!=='SAAR'&&filenameMatchesKind/,'supporting evidence proposes users only for this system’s types');
 assert.match(page,/const group=groups\[0\],kinds=syncKinds\.filter\(/);
});

test('the Renamer and Outlook intake name custom-type files with the type’s code and offer only the system’s types',async()=>{
 const {buildTrackerFilename}=await import('../app/document-renamer-utils.ts');
 const {renamerProposalState}=await import('../app/application/renamer-review-service.ts');
 registerCustomEvidenceTypes([{name:'Insider Threat',code:'ITA_Annual'}]);
 const name=buildTrackerFilename({kind:'Insider Threat',first:'Jane',last:'Doe',organization:'ORG',date:'2026-01-01',role:'',privilegedType:''});
 assert.equal(name,'Doe_Jane_(ORG)_ITA_Annual_01JAN2026.pdf');
 assert.equal(artifactKindFromFilename(name!),'Insider Threat','the new name is read back as the same type');
 for(const[kind,code]of [['DoD Cyber Cert','DoD_Cyber_Cert'],['User Agreement','User_Agreement'],['8140 Cert Memo','8140_Cert_Memo'],['Privileged User Training Cert','Privileged_User_Training_Cert'],['DTA Training','DTA_Training']])
  assert.equal(buildTrackerFilename({kind,first:'Jane',last:'Doe',organization:'ORG',date:'2026-01-01',role:'',privilegedType:''}),`Doe_Jane_(ORG)_${code}_01JAN2026.pdf`,'built-in names are unchanged');
 const item={id:'one',kind:'Insider Threat',first:'Jane',last:'Doe',organization:'ORG',date:'2026-01-01',role:'',privilegedType:''} as unknown as Parameters<typeof renamerProposalState>[0][number];
 assert.ok(renamerProposalState([item]).targets.has('one'));
 assert.ok(!renamerProposalState([item],['SAAR','DoD Cyber Cert']).targets.has('one'),'another system’s type gets no new name');
 registerCustomEvidenceTypes([]);
 const modal=read('../app/components/DocumentRenamerModal.tsx'),card=read('../app/components/RenamerReview.tsx'),outlook=read('../app/components/OutlookNeedsAttention.tsx');
 assert.match(modal,/const systemKinds=evidenceKindsFor\(system\.id\),systemKindLabels=kindLabelsFor\(system\.id\),proposalState=\(source:RenamerItem\[\]\)=>renamerProposalState\(source,systemKinds,system\.id\);/);
 assert.match(card,/<select value=\{kinds\.includes\(item\.kind\)\?item\.kind:''\}[^>]*>.*\{kinds\.map\(kind=><option key=\{kind\} value=\{kind\}>\{kindLabels\[kind\]\?\?kind\}<\/option>\)\}/);
 assert.match(outlook,/const systemKinds=evidenceKindsFor\(systemId\),onlySystemKind=/);
 assert.match(outlook,/setDraft\(onlySystemKind\(outlookHeldDraft\(/);
 assert.match(outlook,/\{systemKinds\.map\(kind=><option key=\{kind\} value=\{kind\}>\{kindLabelFor\(kind,systemId\)\}<\/option>\)\}/);
 assert.doesNotMatch(outlook,/allEvidenceKinds/);
});

test('each system reads its own custom codes, even when another system gives the same code to another type',async()=>{
 const {buildTrackerFilename}=await import('../app/document-renamer-utils.ts');
 const {newestArtifactFor,statusFor}=await import('../app/user-status-utils.ts');
 const policy=(name:string,code:string):RequirementPolicy=>decodeRequirementPolicy({requirements:[saar,{kind:name,audience:'All Users',renewalMonths:12}],customTypes:[{name,code}]})!;
 registerSystemRequirementPolicies([{id:'sys-a',requirementPolicy:policy('Building Badge','BADGE')},{id:'sys-b',requirementPolicy:policy('Badge Training','BADGE')},{id:'sys-c',requirementPolicy:policy('Badge Training','BDG_TRN')}]);
 const file='Doe_Jane_(ORG)_BADGE_01JAN2026.pdf.zip';
 assert.equal(artifactKindFromFilename(file,'sys-a'),'Building Badge');
 assert.equal(artifactKindFromFilename(file,'sys-b'),'Badge Training','the second system reads its own type');
 assert.equal(artifactKindFromFilename(file,'sys-c'),undefined,'a system without the code does not read the file as a custom type');
 assert.equal(artifactKindFromFilename(file),'Building Badge','a file whose system is not known keeps the first owner');
 const today=new Date(),dated=`Doe_Jane_(ORG)_BADGE_${String(today.getUTCDate()).padStart(2,'0')}${['JAN','FEB','MAR','APR','MAY','JUN','JUL','AUG','SEP','OCT','NOV','DEC'][today.getUTCMonth()]}${today.getUTCFullYear()}.pdf.zip`;
 const user={id:'u-b',systemId:'sys-b',last:'Doe',first:'Jane',organization:'ORG',roles:['General'],privilegedTypes:[],disabled:false,artifacts:[{kind:'Badge Training',filename:dated}],exceptions:[]} as unknown as UserRecord;
 assert.equal(newestArtifactFor(user,'Badge Training')?.filename,dated,'stored evidence of the second system’s type counts');
 assert.equal(statusFor(user,'Badge Training',today),'Current');
 assert.equal(canonicalManualEvidenceFilename({filename:'x_01JAN2026.pdf',kind:'Badge Training',last:'Doe',first:'Jane',organization:'ORG',systemId:'sys-c'}),'Doe_Jane_(ORG)_BDG_TRN_01JAN2026.pdf.zip','uploads use the system’s own code');
 assert.equal(buildTrackerFilename({kind:'Badge Training',first:'Jane',last:'Doe',organization:'ORG',date:'2026-01-01',role:'',privilegedType:'',systemId:'sys-c'}),'Doe_Jane_(ORG)_BDG_TRN_01JAN2026.pdf');
 assert.deepEqual(customTypeClashes([{id:'sys-a',name:'Alpha',requirementPolicy:policy('Building Badge','BADGE')},{id:'sys-b',name:'Bravo',requirementPolicy:policy('Badge Training','BADGE')},{id:'sys-c',name:'Charlie',requirementPolicy:policy('Badge Training','BDG_TRN')}]),['The filename code BADGE means Building Badge in Alpha and Badge Training in Bravo.','Badge Training uses the filename code BADGE in Bravo and BDG_TRN in Charlie.']);
 registerSystemRequirementPolicies([]);
 const page=read('../app/page.tsx'),modal=read('../app/components/SystemsModal.tsx');
 assert.match(page,/const match=newestMatch\(possible,kind,item=>item\.filename,new Date\(\),systemId\)/);
 assert.doesNotMatch(page.slice(page.indexOf('async function syncMapped('),page.indexOf('async function syncMapped(')+60000),/filenameMatchesKind\(item\.filename,(kind|candidate)\)/,'Sync reads every file by the synced system');
 assert.match(modal,/\{customTypeClashes\(systems\)\.length>0&&<div className="restore-warning" role="alert">/);
});

test('Sync and the Document Renamer judge a loose PDF’s name by the system’s own custom codes',async()=>{
 const {documentNeedsFilenameNormalization}=await import('../app/document-renamer-utils.ts');
 const {looksLikeEvidenceFilename}=await import('../app/filename-utils.ts');
 const policy=(code:string):RequirementPolicy=>decodeRequirementPolicy({requirements:[saar,{kind:'Badge Training',audience:'All Users',renewalMonths:12}],customTypes:[{name:'Badge Training',code}]})!;
 // The same type name with a different code on each system: the shared list keeps the first system's code.
 registerSystemRequirementPolicies([{id:'sys-b',requirementPolicy:policy('BADGE')},{id:'sys-c',requirementPolicy:policy('BDG_TRN')}]);
 const file='Doe_Jane_(ORG)_BDG_TRN_01JAN2026.pdf',path=`ORG/${file}`;
 assert.equal(documentNeedsFilenameNormalization(file,path,'ORG'),true,'without the system, the second system’s code is not known');
 assert.equal(documentNeedsFilenameNormalization(file,path,'ORG','sys-c'),false,'its own system reads the name as already standard');
 assert.equal(documentNeedsFilenameNormalization(file,path,'ORG','sys-b'),true,'a system that uses another code still offers a rename');
 assert.equal(looksLikeEvidenceFilename(file),false);
 assert.equal(looksLikeEvidenceFilename(file,'sys-c'),true);
 registerSystemRequirementPolicies([]);
 const page=read('../app/page.tsx'),renamer=read('../app/renamer-analysis.ts'),modal=read('../app/components/DocumentRenamerModal.tsx');
 assert.match(page,/looksLikeEvidenceFilename\(rejected\.filename,systemId\)/);
 assert.match(page,/evidenceFiles=files\.filter\(filename=>looksLikeEvidenceFilename\(filename,systemId\)\)/,'new-user evidence is read by the system too');
 assert.match(page,/documentNeedsFilenameNormalization\(item\.filename,item\.path,h\.name,systemId\)/);
 assert.equal(renamer.match(/documentNeedsFilenameNormalization\([^)]*,systemId\)/g)?.length,2,'both Renamer folder walks pass the system');
 assert.doesNotMatch(modal,/discoverRenamerPdfs\(root,root\.name\)/,'every Renamer search names its system');
});

test('notices name each system’s own filename code for a custom type',async()=>{
 const {notificationBody,notificationWordingFor,individualNotificationBody}=await import('../app/notification-utils.ts');
 const policy=(code:string):RequirementPolicy=>decodeRequirementPolicy({requirements:[saar,{kind:'Badge Training',audience:'All Users',renewalMonths:12}],customTypes:[{name:'Badge Training',code}]})!;
 registerSystemRequirementPolicies([{id:'sys-b',requirementPolicy:policy('BADGE')},{id:'sys-c',requirementPolicy:policy('BDG_TRN')}]);
 const own=notificationWordingFor([policy('BDG_TRN')]);
 assert.match(notificationBody('Missing','Badge Training',own),/Last_First_\(ORG\)_BDG_TRN_DDMMMYYYY\.pdf/);
 assert.match(individualNotificationBody([{state:'Missing',requirement:'Badge Training'}],1,own),/Format: Last_First_\(ORG\)_BDG_TRN_DDMMMYYYY\.pdf/);
 assert.equal(notificationWordingFor([policy('BADGE'),policy('BDG_TRN')]).codes,undefined,'systems that differ share no code');
 registerSystemRequirementPolicies([]);
});

test('removing a saved custom type is confirmed first, with how many users have evidence filed under it',()=>{
 const kept={name:'Badge Training',code:'Badge_Training'},dropped={name:'Gate Pass',code:'GTE_PSS'};
 const saved:RequirementPolicy={...badgePolicy,customTypes:[kept,dropped]};
 assert.deepEqual(removedCustomTypes(badgePolicy,saved),[dropped]);
 assert.deepEqual(removedCustomTypes(saved,saved),[],'an unchanged save removes nothing');
 assert.deepEqual(removedCustomTypes(badgePolicy,undefined),[],'a system with no saved types removes nothing');
 const modal=read('../app/components/SystemsModal.tsx'),page=read('../app/page.tsx'),editor=read('../app/components/RequirementPolicyEditor.tsx');
 assert.match(modal,/if\(typeConflict\)\{setEditError\(typeConflict\);return\}if\(!\(await confirmRemovedTypes\(system,requirements\.policy\)\)\)return;setBusy\(system\.id\);/,'the confirmation comes before anything is saved');
 assert.match(modal,/user\.systemId===system\.id&&user\.artifacts\.some\(artifact=>artifact\.kind===name\)/);
 assert.match(modal,/Adding the type back with the same name and filename code makes that evidence count again\./);
 assert.match(page,/<SystemsModal systems=\{systems\} users=\{users\} setSystems=\{setSystems\}/);
 assert.doesNotMatch(editor,/remove it and add a new type/,'the hint no longer suggests remove-and-re-add to change a code');
});