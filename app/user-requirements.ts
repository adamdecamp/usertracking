import {normalizePrivilegedTypes,privilegedTypeMatches} from './privileged-type-utils.ts';
import {allUserKindsUnder,defaultRequirementPolicy,requiredKindsUnder,type RequirementPolicy} from './domain/requirement-policy.ts';

/** The evidence every user needs under the built-in rules. A system's own policy may differ: see `allUserKindsFor`. */
export const baseRequirementKinds=['SAAR','DoD Cyber Cert','User Agreement'] as const;

export type RequirementUser={systemId?:string;roles:Iterable<string>;privilegedTypes:Iterable<string>};

const systemPolicies=new Map<string,RequirementPolicy>();

/** Refresh the system-to-policy lookup used by every requirement and status helper. */
export function registerSystemRequirementPolicies(systems:readonly{id:string;requirementPolicy?:RequirementPolicy}[]):void{
 systemPolicies.clear();
 for(const system of systems)if(system.requirementPolicy)systemPolicies.set(system.id,system.requirementPolicy);
}

/** The policy that decides what users in `systemId` must hold; the built-in rules when the system has none. */
export function requirementPolicyFor(systemId?:string):RequirementPolicy{
 return (systemId&&systemPolicies.get(systemId))||defaultRequirementPolicy;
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
