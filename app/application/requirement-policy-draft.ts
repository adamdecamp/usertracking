import {artifactKinds} from '../filename-utils.ts';
import {decodeRequirementPolicy,defaultRequirementPolicy,maxRenewalMonths,type EvidenceRequirement,type RequirementAudience,type RequirementPolicy} from '../domain/requirement-policy.ts';
import {parsePrivilegedTypes} from '../privileged-type-utils.ts';

export type RequirementChoice='Not Required'|RequirementAudience;
export const requirementChoices:readonly RequirementChoice[]=['Not Required','All Users','Privileged Users'];

/** One editable row per built-in evidence type. Text fields hold exactly what the operator typed. */
export type RequirementDraftRow={kind:string;choice:RequirementChoice;renewalMonths:string;onlyForTypes:string;exceptWhenOnlyTypes:string};

/** Rows for every built-in evidence type, filled from `policy` (the built-in rules when it is undefined). */
export function draftFromPolicy(policy:RequirementPolicy=defaultRequirementPolicy):RequirementDraftRow[]{
 return artifactKinds.map(kind=>{
  const requirement=policy.requirements.find(item=>item.kind===kind);
  return{kind,choice:requirement?.audience??'Not Required',renewalMonths:requirement?.renewalMonths===undefined?'':String(requirement.renewalMonths),onlyForTypes:requirement?.onlyForPrivilegedTypes?.join(', ')??'',exceptWhenOnlyTypes:requirement?.exceptWhenOnlyPrivilegedTypes?.join(', ')??''};
 });
}

/** The policy the rows describe, or the first problem an operator needs to fix. */
export function policyFromDraft(rows:readonly RequirementDraftRow[]):{policy:RequirementPolicy}|{error:string}{
 const requirements:EvidenceRequirement[]=[];
 for(const row of rows){
  if(row.choice==='Not Required')continue;
  const months=row.renewalMonths.trim();
  if(months&&(!/^\d+$/.test(months)||+months<1||+months>maxRenewalMonths))return{error:`${row.kind}: enter a renewal period from 1 to ${maxRenewalMonths} months, or leave it blank if it never expires.`};
  const privileged=row.choice==='Privileged Users',only=privileged?parsePrivilegedTypes(row.onlyForTypes):[],except=privileged?parsePrivilegedTypes(row.exceptWhenOnlyTypes):[];
  if(only.length>20||except.length>20)return{error:`${row.kind}: list at most 20 privileged types.`};
  if(only.some(type=>type.length>100)||except.some(type=>type.length>100))return{error:`${row.kind}: each privileged type must be 100 characters or fewer.`};
  requirements.push({kind:row.kind,audience:row.choice,...(only.length?{onlyForPrivilegedTypes:only}:{}),...(except.length?{exceptWhenOnlyPrivilegedTypes:except}:{}),...(months?{renewalMonths:+months}:{})});
 }
 const saar=requirements.find(item=>item.kind==='SAAR');
 if(!saar||saar.audience!=='All Users'||saar.renewalMonths!==undefined)return{error:'The SAAR must stay required for all users and never expire, because account status is read from it.'};
 const policy=decodeRequirementPolicy({requirements});
 return policy?{policy}:{error:'These evidence requirements could not be saved. Check each row and try again.'};
}
