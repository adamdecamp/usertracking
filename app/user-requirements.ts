import {normalizePrivilegedTypes,privilegedTypeMatches} from './privileged-type-utils.ts';
import {allUserKindsUnder,defaultRequirementPolicy,dueSoonDaysUnder,dueSoonLabel,evidenceKindsUnder,kindLabelUnder,roleLabelUnder,requiredKindsUnder,retentionYearsUnder,sameRequirementPolicy,type RequirementPolicy} from './domain/requirement-policy.ts';
import {registerSystemCustomEvidenceTypes} from './filename-utils.ts';

/** The evidence every user needs under the built-in rules. A system's own policy may differ: see `allUserKindsFor`. */
export const baseRequirementKinds=['SAAR','DoD Cyber Cert','User Agreement'] as const;

export type RequirementUser={systemId?:string;roles:Iterable<string>;privilegedTypes:Iterable<string>};

const systemPolicies=new Map<string,RequirementPolicy>();

/** Refresh the system-to-policy lookup used by every requirement and status helper. */
export function registerSystemRequirementPolicies(systems:readonly{id:string;requirementPolicy?:RequirementPolicy}[]):void{
 systemPolicies.clear();
 for(const system of systems)if(system.requirementPolicy)systemPolicies.set(system.id,system.requirementPolicy);
 // Each system's own codes decide its filenames; every system's are recognized for files whose system is not known yet.
 registerSystemCustomEvidenceTypes(systems.map(system=>({id:system.id,types:system.requirementPolicy?.customTypes??[]})));
}

/** What `systemId` shows for an evidence type: its display name when it set one, otherwise the type's own name. */
export function kindLabelFor(kind:string,systemId?:string){return kindLabelUnder(requirementPolicyFor(systemId),kind)}

/** What `systemId` shows for a role: its own name when it set one, otherwise the built-in role name. */
export function roleLabelFor(role:string,systemId?:string){return roleLabelUnder(requirementPolicyFor(systemId),role)}

/** The display name every listed system shares for a type, or the type's own name when they differ. */
export function kindLabelForSystems(kind:string,systemIds:Iterable<string>){
 const labels=new Set(Array.from(systemIds,systemId=>kindLabelFor(kind,systemId)));
 return labels.size===1?[...labels][0]:kind;
}

/** The name every listed system shares for a role, or the built-in role name when they differ. */
export function roleLabelForSystems(role:string,systemIds:Iterable<string>){
 const labels=new Set(Array.from(systemIds,systemId=>roleLabelFor(role,systemId)));
 return labels.size===1?[...labels][0]:role;
}

/** The type and role names every listed system shares, for a report that covers them all. */
export function sharedLabelsFor(systemIds:Iterable<string>,kinds:Iterable<string>){
 const ids=[...new Set(systemIds)];
 return{typeLabels:Object.fromEntries([...new Set(kinds)].map(kind=>[kind,kindLabelForSystems(kind,ids)])),roleLabels:{General:roleLabelForSystems('General',ids),Privileged:roleLabelForSystems('Privileged',ids)}};
}

/** Display names keyed by type for one system, for lists that keep the type as their value. */
export function kindLabelsFor(systemId?:string):Readonly<Record<string,string>>{
 return Object.fromEntries(evidenceKindsFor(systemId).map(kind=>[kind,kindLabelFor(kind,systemId)]));
}

/** The evidence types `systemId` knows: the built-in six, then its own custom types. */
export function evidenceKindsFor(systemId?:string){return evidenceKindsUnder(requirementPolicyFor(systemId))}

/** The evidence types any of these systems knows, built-in first, each once. */
export function evidenceKindsForSystems(systemIds:Iterable<string>){
 const kinds:string[]=[...evidenceKindsFor()];
 for(const systemId of systemIds)for(const kind of evidenceKindsFor(systemId))if(!kinds.includes(kind))kinds.push(kind);
 return kinds;
}

/** The policy that decides what users in `systemId` must hold; the built-in rules when the system has none. */
export function requirementPolicyFor(systemId?:string):RequirementPolicy{
 return (systemId&&systemPolicies.get(systemId))||defaultRequirementPolicy;
}

/** Days before the due date that evidence in `systemId` shows as Due Soon. */
export function dueSoonDaysFor(systemId?:string){return dueSoonDaysUnder(requirementPolicyFor(systemId))}

/** Years after its evidence date that archived evidence in `systemId` goes to Superseded. */
export function retentionYearsFor(systemId?:string){return retentionYearsUnder(requirementPolicyFor(systemId))}

/**
 * The Due Soon window shared by every listed system, or undefined when they differ (shown as plain "Due Soon").
 * No systems means the built-in window.
 */
export function sharedDueSoonDays(systemIds:Iterable<string>){
 const days=new Set(Array.from(systemIds,dueSoonDaysFor));
 return days.size===0?dueSoonDaysUnder(defaultRequirementPolicy):days.size===1?[...days][0]:undefined;
}

/** The Due Soon label for the listed systems: "Due Within N Days" when they agree, "Due Soon" when they do not. */
export function dueSoonLabelFor(systemIds:Iterable<string>){return dueSoonLabel(sharedDueSoonDays(systemIds))}

/** The policy every listed system follows, or undefined when they differ. */
export function sharedRequirementPolicy(systemIds:Iterable<string>):RequirementPolicy|undefined{
 const policies=Array.from(systemIds,requirementPolicyFor);
 if(!policies.length)return defaultRequirementPolicy;
 return policies.every(policy=>sameRequirementPolicy(policy,policies[0]))?policies[0]:undefined;
}

export function isDtaOnlyPrivilegedUser(user:RequirementUser){
 const roles=Array.from(user.roles),types=normalizePrivilegedTypes(user.privilegedTypes);
 return roles.includes('Privileged')&&types.length>0&&types.every(type=>privilegedTypeMatches(type,'DTA'));
}

export function requiredKindsForUser(user:RequirementUser){
 return requiredKindsUnder(requirementPolicyFor(user.systemId),user);
}

/** Evidence every user of the system needs whatever their role, so a role change never adds or removes it. */
export function allUserKindsFor(systemId?:string){
 return allUserKindsUnder(requirementPolicyFor(systemId));
}

export function requirementAppliesToUser(user:RequirementUser,kind:string){
 return requiredKindsForUser(user).includes(kind);
}

export function requirementStatusLabel(kind:string,status:string){
 return kind==='SAAR'&&status==='Current'?'Present':status;
}
