/**
 * Which evidence each information system requires, from whom, and how often it is renewed.
 *
 * A system with no policy of its own uses `defaultRequirementPolicy`, which is exactly the rule set every system
 * followed before policies existed. Evidence types are the built-in ones; the SAAR stays required for every user
 * and never expires, because account state, reactivation, and Sync matching are all read from it.
 */
import {artifactKinds,canonicalArtifactKind} from '../filename-utils.ts';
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

export type RequirementPolicy={requirements:EvidenceRequirement[]};

export const maxRenewalMonths=120;
const maxTypeConditions=20;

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
 if(!record(value)||Object.keys(value).some(key=>key!=='requirements')||!Array.isArray(value.requirements))return;
 const requirements:EvidenceRequirement[]=[],seen=new Set<string>();
 if(value.requirements.length<1||value.requirements.length>artifactKinds.length)return;
 for(const item of value.requirements){
  if(!record(item)||Object.keys(item).some(key=>!requirementKeys.has(key)))return;
  const kind=item.kind,audience=item.audience,renewal=item.renewalMonths;
  if(typeof kind!=='string'||!artifactKinds.includes(kind)||seen.has(kind))return;
  if(!requirementAudiences.includes(audience as RequirementAudience))return;
  if(renewal!==undefined&&(!Number.isInteger(renewal)||(renewal as number)<1||(renewal as number)>maxRenewalMonths))return;
  const only=decodeTypeList(item.onlyForPrivilegedTypes),except=decodeTypeList(item.exceptWhenOnlyPrivilegedTypes);
  if(only===false||except===false||(audience==='All Users'&&(only||except)))return;
  seen.add(kind);
  requirements.push({kind,audience:audience as RequirementAudience,...(only?{onlyForPrivilegedTypes:only}:{}),...(except?{exceptWhenOnlyPrivilegedTypes:except}:{}),...(renewal!==undefined?{renewalMonths:renewal as number}:{})});
 }
 const saar=requirements.find(requirement=>requirement.kind==='SAAR');
 if(!saar||saar.audience!=='All Users'||saar.renewalMonths!==undefined)return;
 // Keep the built-in order so columns, reports, and exports read the same for every system.
 return{requirements:requirements.sort((left,right)=>artifactKinds.indexOf(left.kind)-artifactKinds.indexOf(right.kind))};
}

const sameList=(left?:readonly string[],right?:readonly string[])=>(left??[]).join('\u0000')===(right??[]).join('\u0000');
function sameRequirement(left:EvidenceRequirement,right:EvidenceRequirement){
 return left.kind===right.kind&&left.audience===right.audience&&left.renewalMonths===right.renewalMonths&&sameList(left.onlyForPrivilegedTypes,right.onlyForPrivilegedTypes)&&sameList(left.exceptWhenOnlyPrivilegedTypes,right.exceptWhenOnlyPrivilegedTypes);
}

/** True when two policies require the same thing; a missing policy means the default. */
export function sameRequirementPolicy(left:RequirementPolicy|undefined,right:RequirementPolicy|undefined){
 const first=(left??defaultRequirementPolicy).requirements,second=(right??defaultRequirementPolicy).requirements;
 return first.length===second.length&&first.every((requirement,index)=>sameRequirement(requirement,second[index]));
}

/** One readable line for a requirement, as used in the audit log and Manage Systems. */
export function describeRequirement(requirement:EvidenceRequirement){
 const who=requirement.audience==='All Users'?'all users':'privileged users',
  only=requirement.onlyForPrivilegedTypes?.length?` with type ${requirement.onlyForPrivilegedTypes.join(' or ')}`:'',
  except=requirement.exceptWhenOnlyPrivilegedTypes?.length?` (not when their only type is ${requirement.exceptWhenOnlyPrivilegedTypes.join(' or ')})`:'',
  renewal=requirement.renewalMonths===undefined?'never expires':`renewed every ${requirement.renewalMonths} month${requirement.renewalMonths===1?'':'s'}`;
 return `${requirement.kind}: ${who}${only}${except}, ${renewal}`;
}

/** Audit text for a policy change, naming only the evidence types that changed. Empty when nothing changed. */
export function describeRequirementPolicyChange(previous:RequirementPolicy|undefined,next:RequirementPolicy|undefined){
 const before=(previous??defaultRequirementPolicy).requirements,after=(next??defaultRequirementPolicy).requirements,changes:string[]=[];
 for(const kind of artifactKinds){
  const old=before.find(requirement=>requirement.kind===kind),now=after.find(requirement=>requirement.kind===kind);
  if(old&&!now)changes.push(`${kind} no longer required`);
  else if(now&&(!old||!sameRequirement(old,now)))changes.push(describeRequirement(now));
 }
 return changes.join('; ');
}
