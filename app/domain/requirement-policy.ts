/**
 * Which evidence each information system requires, from whom, and how often it is renewed.
 *
 * A system with no policy of its own uses `defaultRequirementPolicy`, which is exactly the rule set every system
 * followed before policies existed. Evidence types are the built-in ones; the SAAR stays required for every user
 * and never expires, because account state, reactivation, and Sync matching are all read from it.
 */
import {artifactKinds,artifactStorageFolder,builtInArtifactKindFromFilename,builtInFilenameNames,builtInNameWordRuns,canonicalArtifactKind,customCodeTokens,type CustomEvidenceType} from '../filename-utils.ts';
import {normalizePrivilegedTypes,privilegedTypeMatches,validPrivilegedType} from '../privileged-type-utils.ts';

export type RequirementAudience='All Users'|'Privileged Users';
export const requirementAudiences:readonly RequirementAudience[]=['All Users','Privileged Users'];

export type EvidenceRequirement={
 kind:string;
 audience:RequirementAudience;
 /** Privileged Users only: required just for users who hold at least one of these privileged types. */
 onlyForPrivilegedTypes?:string[];
 /** Privileged Users only: not required when every privileged type the user holds is in this list. */
 exceptWhenOnlyPrivilegedTypes?:string[];
 /** Months from the evidence date until it is due again. Absent means it never expires. */
 renewalMonths?:number;
};

export type RequirementPolicy={
 requirements:EvidenceRequirement[];
 /** Days before the due date that evidence shows as Due Soon. Absent means the built-in 30. */
 dueSoonDays?:number;
 /** Years after its evidence date that archived evidence goes to Superseded. Absent means the built-in 5. */
 retentionYears?:number;
 /** Evidence types this system adds to the built-in six. Requirements may name them like any built-in type. */
 customTypes?:CustomEvidenceType[];
 /** How this system's Outlook notices read. Absent parts keep the built-in wording. */
 noticeWording?:NoticeWording;
 /**
  * What this system calls built-in evidence types on screen and in notices, such as Access Request (DD 2875) for the
  * SAAR. Records, filenames, folders, and the audit log keep the built-in names.
  */
 typeLabels?:{kind:string;label:string}[];
 /** What this system calls the General and Privileged roles on screen. Stored roles and the audit log keep the built-in names. */
 roleLabels?:{General?:string;Privileged?:string};
};

export const userRoles=['General','Privileged'] as const;
/** What a system shows for a role: its own name when it set one, otherwise the built-in role name. */
export function roleLabelUnder(policy:RequirementPolicy,role:string){return (role==='General'||role==='Privileged')&&policy.roleLabels?.[role]||role}

function decodeRoleLabels(value:unknown):{General?:string;Privileged?:string}|undefined|false{
 if(value===undefined)return undefined;
 if(!record(value)||!Object.keys(value).length||Object.keys(value).some(key=>key!=='General'&&key!=='Privileged'))return false;
 const labels:{General?:string;Privileged?:string}={};
 for(const role of userRoles){
  const label=value[role];if(label===undefined)continue;
  // A role may restate its own name in another case, but may not take the other role's name or display name.
  const other=role==='General'?'Privileged':'General',otherShown=typeof value[other]==='string'?value[other] as string:other;
  if(!typeLabelShape(label)||label.toUpperCase()===other.toUpperCase()||label.toUpperCase()===otherShown.toUpperCase())return false;
  labels[role]=label;
 }
 return labels;
}

/** A display name: 2 to 40 letters, numbers, single spaces, and ( ) / . & ' - characters, starting with a letter or number. */
export function typeLabelShape(label:unknown):label is string{return typeof label==='string'&&/^[A-Za-z0-9][A-Za-z0-9 ()/.&'-]{1,39}$/.test(label)&&label===label.trim()&&!/ {2}/.test(label)}

/** What a system shows for an evidence type: its display name when it set one, otherwise the type's own name. */
export function kindLabelUnder(policy:RequirementPolicy,kind:string){return policy.typeLabels?.find(item=>item.kind===kind)?.label??kind}

function decodeTypeLabels(value:unknown,customNames:readonly string[]):{kind:string;label:string}[]|undefined|false{
 if(value===undefined)return undefined;
 if(!Array.isArray(value)||value.length<1||value.length>artifactKinds.length)return false;
 const labels:{kind:string;label:string}[]=[],taken=new Set([...artifactKinds,...customNames].map(name=>name.toUpperCase()));
 for(const item of value){
  if(!record(item)||Object.keys(item).some(key=>key!=='kind'&&key!=='label')||typeof item.kind!=='string'||!artifactKinds.includes(item.kind)||labels.some(other=>other.kind===item.kind)||!typeLabelShape(item.label))return false;
  // A display name may restate its own type, but never another type's name or display name, so no two types read the same.
  const upper=item.label.toUpperCase();
  if(upper!==item.kind.toUpperCase()&&taken.has(upper)||labels.some(other=>other.label.toUpperCase()===upper))return false;
  labels.push({kind:item.kind,label:item.label});
 }
 return labels.sort((left,right)=>artifactKinds.indexOf(left.kind)-artifactKinds.indexOf(right.kind));
}

/** A system's own notice text: a greeting, a closing, and instructions that replace the built-in ones for an evidence type. */
export type NoticeWording={greeting?:string;closing?:string;instructions?:{kind:string;text:string}[]};
export const defaultNoticeGreeting="Sir/Ma'am,",defaultNoticeClosing='Thank you for your assistance.';
export const maxGreetingLength=60,maxClosingLength=300,maxInstructionLength=600;
/** Notice text is one plain line: no control characters, and no leading or trailing space. */
export const noticeTextShape=(value:unknown,max:number):value is string=>typeof value==='string'&&value.length>=1&&value.length<=max&&value===value.trim()&&!/[\u0000-\u001f\u007f]/.test(value);

function decodeNoticeWording(value:unknown,known:readonly string[]):NoticeWording|undefined|false{
 if(value===undefined)return undefined;
 if(!record(value)||Object.keys(value).some(key=>!['greeting','closing','instructions'].includes(key))||!Object.keys(value).length)return false;
 if(value.greeting!==undefined&&!noticeTextShape(value.greeting,maxGreetingLength))return false;
 if(value.closing!==undefined&&!noticeTextShape(value.closing,maxClosingLength))return false;
 const instructions:{kind:string;text:string}[]=[];
 if(value.instructions!==undefined){
  if(!Array.isArray(value.instructions)||value.instructions.length<1||value.instructions.length>known.length)return false;
  for(const item of value.instructions){
   if(!record(item)||Object.keys(item).some(key=>key!=='kind'&&key!=='text')||typeof item.kind!=='string'||!known.includes(item.kind)||instructions.some(other=>other.kind===item.kind)||!noticeTextShape(item.text,maxInstructionLength))return false;
   instructions.push({kind:item.kind,text:item.text});
  }
 }
 return{...(value.greeting!==undefined?{greeting:value.greeting as string}:{}),...(value.closing!==undefined?{closing:value.closing as string}:{}),...(instructions.length?{instructions:instructions.sort((left,right)=>known.indexOf(left.kind)-known.indexOf(right.kind))}:{})};
}

export const maxCustomTypes=10;
// Organization folders end in these words, so a custom type named after one would be mistaken for that folder.
const reservedTypeNames=['INCOMING','COMPLETE','ARCHIVE','SAAR ARCHIVE','REWORK','SUPERSEDED','ARCHIVE REVIEW','PENDING UPLOAD'];

/**
 * Why a custom type cannot be used, or undefined when it can. `others` are the system's other custom types. A code is
 * refused when the built-in rules alone already read it as a built-in type, so no filename can mean two things.
 */
/** Whether a string has the shape of a custom type name: 3 to 40 letters, numbers, single spaces, or hyphens. */
export function customTypeNameShape(name:string){return /^[A-Za-z][A-Za-z0-9 -]{1,38}[A-Za-z0-9]$/.test(name)&&!/ {2}/.test(name)}

/**
 * Why these custom types clash with another system's, or undefined when they do not. Filenames are recognized before
 * their system is known, so one code must mean one type everywhere: the same name with another code, or the same code
 * with another name, would let one system's files be read as the other's type.
 */
export function customTypeConflict(types:readonly CustomEvidenceType[],otherSystems:readonly{name:string;types:readonly CustomEvidenceType[]}[]){
 const code=(value:string)=>customCodeTokens(value).join('_');
 for(const type of types)for(const other of otherSystems)for(const theirs of other.types){
  const sameName=theirs.name.toUpperCase()===type.name.toUpperCase(),sameCode=code(theirs.code)===code(type.code);
  if(sameCode&&!sameName)return `The filename code ${type.code} already means ${theirs.name} in ${other.name}. Use another code, or name this type ${theirs.name}.`;
  if(sameName&&!sameCode)return `${type.name} already uses the filename code ${theirs.code} in ${other.name}. Use that code, or another name.`;
 }
 return undefined;
}

/**
 * Every pair of systems on this workstation whose custom types clash: one filename code for two types, or one name with
 * two codes. Systems set up on different workstations can clash without either save seeing it. Each system still reads
 * its own files by its own codes; the clash is shown so one code can be changed.
 */
export function customTypeClashes(systems:readonly{id:string;name:string;requirementPolicy?:RequirementPolicy}[]){
 const code=(value:string)=>customCodeTokens(value).join('_'),clashes:string[]=[];
 for(const[index,system]of systems.entries())for(const other of systems.slice(index+1))for(const type of system.requirementPolicy?.customTypes??[])for(const theirs of other.requirementPolicy?.customTypes??[]){
  const sameName=theirs.name.toUpperCase()===type.name.toUpperCase(),sameCode=code(theirs.code)===code(type.code);
  if(sameCode&&!sameName)clashes.push(`The filename code ${type.code} means ${type.name} in ${system.name} and ${theirs.name} in ${other.name}.`);
  else if(sameName&&!sameCode)clashes.push(`${type.name} uses the filename code ${type.code} in ${system.name} and ${theirs.code} in ${other.name}.`);
 }
 return clashes;
}

/**
 * The custom types a save adds or changes. A saved type's name and code are fixed, so only these are checked against
 * other systems: a clash already saved (set up on two workstations) must not block every other edit to the system.
 */
export function addedCustomTypes(policy:RequirementPolicy|undefined,saved:RequirementPolicy|undefined){
 const kept=new Set((saved?.customTypes??[]).map(type=>`${type.name}\u0001${type.code}`));
 return (policy?.customTypes??[]).filter(type=>!kept.has(`${type.name}\u0001${type.code}`));
}

/** The saved custom types a save drops, by name and code. Their stored evidence stops counting until they are added back. */
export function removedCustomTypes(policy:RequirementPolicy|undefined,saved:RequirementPolicy|undefined){return addedCustomTypes(saved,policy)}

/** Every other system's custom types, for `customTypeConflict`. */
export function otherSystemCustomTypes(systems:readonly{id:string;name:string;requirementPolicy?:RequirementPolicy}[],systemId:string){
 return systems.filter(system=>system.id!==systemId&&system.requirementPolicy?.customTypes?.length).map(system=>({name:system.name,types:system.requirementPolicy!.customTypes!}));
}

export function customTypeProblem(type:CustomEvidenceType,others:readonly CustomEvidenceType[]=[]){
 const name=type.name,code=type.code,upper=name.toUpperCase();
 if(!customTypeNameShape(name))return 'Use 3 to 40 letters, numbers, single spaces, or hyphens, starting with a letter.';
 if(artifactKinds.some(kind=>kind.toUpperCase()===upper||artifactStorageFolder(kind)?.toUpperCase()===upper)||canonicalArtifactKind(name)!==name&&artifactKinds.includes(canonicalArtifactKind(name))||reservedTypeNames.includes(upper))return `${name} is already a built-in evidence type or folder name.`;
 if(!/^[A-Za-z0-9]+(?:_[A-Za-z0-9]+)*$/.test(code)||code.length<2||code.length>40||!/[A-Za-z]/.test(code))return 'Use a filename code of 2 to 40 letters or numbers, with words joined by underscores.';
 if(builtInArtifactKindFromFilename(`Sample_Person_(ORG)_${code}_01JAN2026.pdf`))return `Files named with ${code} would be read as ${builtInArtifactKindFromFilename(`Sample_Person_(ORG)_${code}_01JAN2026.pdf`)}. Choose a code without those words.`;
 if(others.some(other=>other.name.toUpperCase()===upper))return `${name} is listed twice.`;
 if(others.some(other=>customCodeTokens(other.code).join('_')===customCodeTokens(code).join('_')))return `The filename code ${code} is used twice.`;
 return undefined;
}

/**
 * Why a new or edited custom code cannot be saved because it is part of a built-in type's name, such as TRAINING in
 * DTA_Training, or undefined when it can. Files that name the built-in type in full stay that type, but other files
 * with those words would be read as the custom type. Only the editor and the save step refuse such a code; a saved
 * database that already has one still loads.
 */
export function customCodeInsideBuiltInName(code:string){
 const tokens=customCodeTokens(code);
 const index=builtInNameWordRuns.findIndex(words=>tokens.length>0&&words.some((_,start)=>tokens.every((token,offset)=>words[start+offset]===token)));
 return index>=0?`The filename code ${code} is part of the built-in name ${builtInFilenameNames[index]}, so other files with those words would be read as this type. Add a word of your own, such as Badge_${code}.`:undefined;
}

/** Every evidence type a policy can require: the built-in six, then its custom types. */
export function evidenceKindsUnder(policy:RequirementPolicy){return [...artifactKinds,...(policy.customTypes??[]).map(type=>type.name)]}

export const maxRenewalMonths=120;
export const defaultDueSoonDays=30,maxDueSoonDays=180;
export const defaultRetentionYears=5,maxRetentionYears=50;
const maxTypeConditions=20;

export function dueSoonDaysUnder(policy:RequirementPolicy){return policy.dueSoonDays??defaultDueSoonDays}
export function retentionYearsUnder(policy:RequirementPolicy){return policy.retentionYears??defaultRetentionYears}

/**
 * What people see for the Due Soon status. Its stored key stays 'Due Within 30 Days' for filters and saved state;
 * the text follows the window, so the built-in 30 days reads exactly as before.
 */
export function dueSoonLabel(days:number|undefined){return days===undefined?'Due Soon':`Due Within ${days} Day${days===1?'':'s'}`}

export const defaultRequirementPolicy:RequirementPolicy=Object.freeze({requirements:Object.freeze([
 Object.freeze({kind:'SAAR',audience:'All Users'}),
 Object.freeze({kind:'DoD Cyber Cert',audience:'All Users',renewalMonths:12}),
 Object.freeze({kind:'User Agreement',audience:'All Users',renewalMonths:12}),
 Object.freeze({kind:'8140 Cert Memo',audience:'Privileged Users',exceptWhenOnlyPrivilegedTypes:Object.freeze(['DTA']),renewalMonths:12}),
 Object.freeze({kind:'Privileged User Training Cert',audience:'Privileged Users',renewalMonths:12}),
 Object.freeze({kind:'DTA Training',audience:'Privileged Users',onlyForPrivilegedTypes:Object.freeze(['DTA']),renewalMonths:12}),
]) as EvidenceRequirement[]}) as RequirementPolicy;

export type PolicyUser={roles:Iterable<string>;privilegedTypes:Iterable<string>};

/** Whether one requirement applies to this user. */
export function requirementApplies(requirement:EvidenceRequirement,user:PolicyUser){
 if(requirement.audience==='All Users')return true;
 if(!Array.from(user.roles).includes('Privileged'))return false;
 const types=normalizePrivilegedTypes(user.privilegedTypes),listed=(list:readonly string[]|undefined,type:string)=>!!list?.some(item=>privilegedTypeMatches(type,item));
 if(requirement.onlyForPrivilegedTypes?.length&&!types.some(type=>listed(requirement.onlyForPrivilegedTypes,type)))return false;
 if(requirement.exceptWhenOnlyPrivilegedTypes?.length&&types.length>0&&types.every(type=>listed(requirement.exceptWhenOnlyPrivilegedTypes,type)))return false;
 return true;
}

/** The evidence types this user must hold, in the policy's order. */
export function requiredKindsUnder(policy:RequirementPolicy,user:PolicyUser){
 return policy.requirements.filter(requirement=>requirementApplies(requirement,user)).map(requirement=>requirement.kind);
}

/** Evidence types every user of the system must hold, whatever their role. */
export function allUserKindsUnder(policy:RequirementPolicy){
 return policy.requirements.filter(requirement=>requirement.audience==='All Users').map(requirement=>requirement.kind);
}

/**
 * Months until evidence of `kind` is due again. A kind the policy does not list keeps its built-in period, so a
 * file a user still holds (for example after the system stopped requiring it) is not shown as never expiring.
 */
export function renewalMonthsUnder(policy:RequirementPolicy,kind:string){
 const canonical=canonicalArtifactKind(kind),find=(source:RequirementPolicy)=>source.requirements.find(requirement=>requirement.kind===canonical);
 const requirement=find(policy)??find(defaultRequirementPolicy);
 return requirement?.renewalMonths;
}

const record=(value:unknown):value is Record<string,unknown>=>!!value&&typeof value==='object'&&!Array.isArray(value);
const requirementKeys=new Set(['kind','audience','onlyForPrivilegedTypes','exceptWhenOnlyPrivilegedTypes','renewalMonths']);

function decodeTypeList(value:unknown):string[]|undefined|false{
 if(value===undefined)return undefined;
 if(!Array.isArray(value)||value.length<1||value.length>maxTypeConditions||!value.every(item=>typeof item==='string'&&validPrivilegedType(item.trim())))return false;
 const types=normalizePrivilegedTypes(value as string[]);
 return types.length===value.length?types:false;
}

/** Decode an untrusted stored policy; undefined when anything about it is invalid. */
export function decodeRequirementPolicy(value:unknown):RequirementPolicy|undefined{
 if(!record(value)||Object.keys(value).some(key=>!['requirements','dueSoonDays','retentionYears','customTypes','noticeWording','typeLabels','roleLabels'].includes(key))||!Array.isArray(value.requirements))return;
 const customTypes:CustomEvidenceType[]=[];
 if(value.customTypes!==undefined){
  if(!Array.isArray(value.customTypes)||value.customTypes.length<1||value.customTypes.length>maxCustomTypes)return;
  for(const item of value.customTypes){
   if(!record(item)||Object.keys(item).some(key=>key!=='name'&&key!=='code')||typeof item.name!=='string'||typeof item.code!=='string')return;
   const type={name:item.name,code:item.code};if(customTypeProblem(type,customTypes))return;
   customTypes.push(type);
  }
 }
 const known=[...artifactKinds,...customTypes.map(type=>type.name)];
 const noticeWording=decodeNoticeWording(value.noticeWording,known);if(noticeWording===false)return;
 const typeLabels=decodeTypeLabels(value.typeLabels,customTypes.map(type=>type.name));if(typeLabels===false)return;
 const roleLabels=decodeRoleLabels(value.roleLabels);if(roleLabels===false)return;
 const whole=(number:unknown,max:number)=>Number.isInteger(number)&&(number as number)>=1&&(number as number)<=max;
 if(value.dueSoonDays!==undefined&&!whole(value.dueSoonDays,maxDueSoonDays))return;
 if(value.retentionYears!==undefined&&!whole(value.retentionYears,maxRetentionYears))return;
 const windows={...(value.dueSoonDays!==undefined?{dueSoonDays:value.dueSoonDays as number}:{}),...(value.retentionYears!==undefined?{retentionYears:value.retentionYears as number}:{})};
 const requirements:EvidenceRequirement[]=[],seen=new Set<string>();
 if(value.requirements.length<1||value.requirements.length>known.length)return;
 for(const item of value.requirements){
  if(!record(item)||Object.keys(item).some(key=>!requirementKeys.has(key)))return;
  const kind=item.kind,audience=item.audience,renewal=item.renewalMonths;
  if(typeof kind!=='string'||!known.includes(kind)||seen.has(kind))return;
  if(!requirementAudiences.includes(audience as RequirementAudience))return;
  if(renewal!==undefined&&(!Number.isInteger(renewal)||(renewal as number)<1||(renewal as number)>maxRenewalMonths))return;
  const only=decodeTypeList(item.onlyForPrivilegedTypes),except=decodeTypeList(item.exceptWhenOnlyPrivilegedTypes);
  if(only===false||except===false||(audience==='All Users'&&(only||except)))return;
  seen.add(kind);
  requirements.push({kind,audience:audience as RequirementAudience,...(only?{onlyForPrivilegedTypes:only}:{}),...(except?{exceptWhenOnlyPrivilegedTypes:except}:{}),...(renewal!==undefined?{renewalMonths:renewal as number}:{})});
 }
 const saar=requirements.find(requirement=>requirement.kind==='SAAR');
 if(!saar||saar.audience!=='All Users'||saar.renewalMonths!==undefined)return;
 // Keep the built-in order, then the custom types in the order the system lists them, so columns and exports are stable.
 return{requirements:requirements.sort((left,right)=>known.indexOf(left.kind)-known.indexOf(right.kind)),...windows,...(customTypes.length?{customTypes}:{}),...(noticeWording?{noticeWording}:{}),...(typeLabels?{typeLabels}:{}),...(roleLabels?{roleLabels}:{})};
}

const sameList=(left?:readonly string[],right?:readonly string[])=>(left??[]).join('\u0000')===(right??[]).join('\u0000');
function sameRequirement(left:EvidenceRequirement,right:EvidenceRequirement){
 return left.kind===right.kind&&left.audience===right.audience&&left.renewalMonths===right.renewalMonths&&sameList(left.onlyForPrivilegedTypes,right.onlyForPrivilegedTypes)&&sameList(left.exceptWhenOnlyPrivilegedTypes,right.exceptWhenOnlyPrivilegedTypes);
}

/** True when two policies require the same thing; a missing policy means the default. */
export function sameRequirementPolicy(left:RequirementPolicy|undefined,right:RequirementPolicy|undefined){
 const one=left??defaultRequirementPolicy,two=right??defaultRequirementPolicy,first=one.requirements,second=two.requirements;
 const typesOf=(policy:RequirementPolicy)=>(policy.customTypes??[]).map(type=>`${type.name}\u0001${type.code}`);
 const wordingOf=(policy:RequirementPolicy)=>{const wording=policy.noticeWording;return[wording?.greeting??'',wording?.closing??'',...(wording?.instructions??[]).map(item=>`${item.kind}\u0001${item.text}`)]};
 const labelsOf=(policy:RequirementPolicy)=>(policy.typeLabels??[]).map(item=>`${item.kind}\u0001${item.label}`);
 const rolesOf=(policy:RequirementPolicy)=>userRoles.map(role=>roleLabelUnder(policy,role));
 return sameList(typesOf(one),typesOf(two))&&sameList(wordingOf(one),wordingOf(two))&&sameList(labelsOf(one),labelsOf(two))&&sameList(rolesOf(one),rolesOf(two))&&dueSoonDaysUnder(one)===dueSoonDaysUnder(two)&&retentionYearsUnder(one)===retentionYearsUnder(two)&&first.length===second.length&&first.every((requirement,index)=>sameRequirement(requirement,second[index]));
}

/** One readable line for a requirement, as used in the audit log and Manage Systems. */
export function describeRequirement(requirement:EvidenceRequirement){
 const who=requirement.audience==='All Users'?'all users':'privileged users',
  only=requirement.onlyForPrivilegedTypes?.length?` with type ${requirement.onlyForPrivilegedTypes.join(' or ')}`:'',
  except=requirement.exceptWhenOnlyPrivilegedTypes?.length?` (not when their only type is ${requirement.exceptWhenOnlyPrivilegedTypes.join(' or ')})`:'',
  renewal=requirement.renewalMonths===undefined?'never expires':`renewed every ${requirement.renewalMonths} month${requirement.renewalMonths===1?'':'s'}`;
 return `${requirement.kind}: ${who}${only}${except}, ${renewal}`;
}

/** Audit text for a policy change, naming only what changed. Empty when nothing changed. */
export function describeRequirementPolicyChange(previous:RequirementPolicy|undefined,next:RequirementPolicy|undefined){return describeRequirementPolicyChanges(previous,next).join('; ')}

/** Each change in a policy as its own phrase, so a long edit can be audited in several entries. */
export function describeRequirementPolicyChanges(previous:RequirementPolicy|undefined,next:RequirementPolicy|undefined):string[]{
 const oldPolicy=previous??defaultRequirementPolicy,newPolicy=next??defaultRequirementPolicy,before=oldPolicy.requirements,after=newPolicy.requirements,changes:string[]=[];
 if(dueSoonDaysUnder(oldPolicy)!==dueSoonDaysUnder(newPolicy))changes.push(`Due Soon window ${dueSoonDaysUnder(oldPolicy)} to ${dueSoonDaysUnder(newPolicy)} days`);
 if(retentionYearsUnder(oldPolicy)!==retentionYearsUnder(newPolicy))changes.push(`archive retention ${retentionYearsUnder(oldPolicy)} to ${retentionYearsUnder(newPolicy)} years`);
 for(const role of userRoles){const before=roleLabelUnder(oldPolicy,role),after=roleLabelUnder(newPolicy,role);if(before!==after)changes.push(after===role?`${role} role shown by its own name again`:`${role} role shown as ${after}`)}
 for(const kind of artifactKinds){const before=kindLabelUnder(oldPolicy,kind),after=kindLabelUnder(newPolicy,kind);if(before!==after)changes.push(after===kind?`${kind} shown by its own name again`:`${kind} shown as ${after}`)}
 const oldWording=oldPolicy.noticeWording,newWording=newPolicy.noticeWording;
 if((oldWording?.greeting??defaultNoticeGreeting)!==(newWording?.greeting??defaultNoticeGreeting))changes.push(`notice greeting to "${newWording?.greeting??defaultNoticeGreeting}"`);
 if((oldWording?.closing??defaultNoticeClosing)!==(newWording?.closing??defaultNoticeClosing))changes.push(`notice closing to "${newWording?.closing??defaultNoticeClosing}"`);
 for(const kind of new Set([...(oldWording?.instructions??[]),...(newWording?.instructions??[])].map(item=>item.kind))){
  const before=oldWording?.instructions?.find(item=>item.kind===kind)?.text,after=newWording?.instructions?.find(item=>item.kind===kind)?.text;
  if(before!==after)changes.push(after===undefined?`${kind} notice instruction back to the built-in text`:`${kind} notice instruction set`);
 }
 const oldTypes=oldPolicy.customTypes??[],newTypes=newPolicy.customTypes??[];
 for(const type of newTypes){const was=oldTypes.find(item=>item.name===type.name);if(!was)changes.push(`added evidence type ${type.name} (filename code ${type.code})`);else if(was.code!==type.code)changes.push(`${type.name} filename code ${was.code} to ${type.code}`)}
 for(const type of oldTypes)if(!newTypes.some(item=>item.name===type.name))changes.push(`removed evidence type ${type.name}`);
 for(const kind of [...artifactKinds,...newTypes.map(type=>type.name),...oldTypes.filter(type=>!newTypes.some(item=>item.name===type.name)).map(type=>type.name)]){
  const old=before.find(requirement=>requirement.kind===kind),now=after.find(requirement=>requirement.kind===kind);
  if(old&&!now)changes.push(`${kind} no longer required`);
  else if(now&&(!old||!sameRequirement(old,now)))changes.push(describeRequirement(now));
 }
 return changes;
}
