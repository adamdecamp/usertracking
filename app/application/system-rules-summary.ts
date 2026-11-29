import {defaultRequirementPolicy,dueSoonDaysUnder,retentionYearsUnder,sameRequirementPolicy,type EvidenceRequirement} from '../domain/requirement-policy.ts';
import {kindLabelFor,requirementPolicyFor,roleLabelFor} from '../user-requirements.ts';

export type SystemRuleLine={kind:string;label:string;who:string;renewal:string};
export type SystemRulesSummary={
 /** False while the system follows the built-in rules exactly. */
 tailored:boolean;
 requirements:SystemRuleLine[];
 dueSoonDays:number;
 retentionYears:number;
 customTypes:{name:string;code:string}[];
};

const plural=(count:number,word:string)=>`${count} ${word}${count===1?'':'s'}`;
/** How often evidence is renewed, in the plainest unit: "Every year", "Every 6 months", "Never expires". */
export function renewalText(months:number|undefined){
 if(months===undefined)return'Never expires';
 if(months%12===0)return months===12?'Every year':`Every ${months/12} years`;
 return months===1?'Every month':`Every ${months} months`;
}

function whoText(requirement:EvidenceRequirement,systemId:string|undefined){
 if(requirement.audience==='All Users')return'All users';
 const role=`${roleLabelFor('Privileged',systemId)} users`;
 if(requirement.onlyForPrivilegedTypes?.length)return`${role} with type ${requirement.onlyForPrivilegedTypes.join(' or ')}`;
 if(requirement.exceptWhenOnlyPrivilegedTypes?.length)return`${role}, except ${requirement.exceptWhenOnlyPrivilegedTypes.join(' or ')} only`;
 return role;
}

/** What the selected system requires, in its own names, for the dashboard's rules summary. */
export function systemRulesSummary(systemId?:string):SystemRulesSummary{
 const policy=requirementPolicyFor(systemId);
 return{
  tailored:!sameRequirementPolicy(policy,defaultRequirementPolicy),
  requirements:policy.requirements.map(requirement=>({kind:requirement.kind,label:kindLabelFor(requirement.kind,systemId),who:whoText(requirement,systemId),renewal:renewalText(requirement.renewalMonths)})),
  dueSoonDays:dueSoonDaysUnder(policy),
  retentionYears:retentionYearsUnder(policy),
  customTypes:(policy.customTypes??[]).map(type=>({name:type.name,code:type.code})),
 };
}

/** One line under the heading: whose rules these are and the timing that applies to all of them. */
export function systemRulesHeadline(summary:SystemRulesSummary){
 return[summary.tailored?'Tailored for this system':'Built-in rules',`Due Soon ${plural(summary.dueSoonDays,'day')} ahead`,`Archive retention ${plural(summary.retentionYears,'year')}`,summary.customTypes.length?plural(summary.customTypes.length,'custom type'):'No custom types'].join(' · ');
}
