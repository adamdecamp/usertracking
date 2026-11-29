import {artifactKinds,type CustomEvidenceType} from '../filename-utils.ts';
import {customCodeInsideBuiltInName,customTypeProblem,decodeRequirementPolicy,defaultDueSoonDays,defaultNoticeClosing,defaultNoticeGreeting,maxClosingLength,maxGreetingLength,maxInstructionLength,noticeTextShape,typeLabelShape,type NoticeWording,defaultRequirementPolicy,defaultRetentionYears,dueSoonDaysUnder,maxCustomTypes,maxDueSoonDays,maxRenewalMonths,maxRetentionYears,retentionYearsUnder,type EvidenceRequirement,type RequirementAudience,type RequirementPolicy} from '../domain/requirement-policy.ts';
import {parsePrivilegedTypes} from '../privileged-type-utils.ts';

export type RequirementChoice='Not Required'|RequirementAudience;
export const requirementChoices:readonly RequirementChoice[]=['Not Required','All Users','Privileged Users'];

/**
 * One editable row per evidence type. Text fields hold exactly what the operator typed. A custom row's `kind` is the
 * name being typed and `code` its filename code; built-in rows have neither flag nor code.
 */
export type RequirementDraftRow={kind:string;choice:RequirementChoice;renewalMonths:string;onlyForTypes:string;exceptWhenOnlyTypes:string;custom?:true;code?:string;
 /** A custom type the system already saved. Its name and code are fixed: stored evidence and exceptions are filed under them. */
 saved?:true;
 /** What this type's notices say in place of the built-in instruction. Blank keeps the built-in text. */
 instruction:string;
 /** Built-in rows: what the system shows for this type. Blank keeps the type's own name. */
 label:string};
/** The whole editor: the rows, the system's Due Soon window and archive retention, and its notice greeting and closing, as typed. Blank keeps the built-in text. */
export type RequirementDraft={rows:RequirementDraftRow[];dueSoonDays:string;retentionYears:string;greeting:string;closing:string;
 /** Role names as typed; blank keeps the built-in role names. */
 generalRole:string;privilegedRole:string};

const rowFor=(kind:string,policy:RequirementPolicy):RequirementDraftRow=>{
 const requirement=policy.requirements.find(item=>item.kind===kind);
 return{kind,choice:requirement?.audience??'Not Required',renewalMonths:requirement?.renewalMonths===undefined?'':String(requirement.renewalMonths),onlyForTypes:requirement?.onlyForPrivilegedTypes?.join(', ')??'',exceptWhenOnlyTypes:requirement?.exceptWhenOnlyPrivilegedTypes?.join(', ')??'',instruction:policy.noticeWording?.instructions?.find(item=>item.kind===kind)?.text??'',label:policy.typeLabels?.find(item=>item.kind===kind)?.label??''};
};

/** The editor filled from `policy` (the built-in rules when it is undefined). */
export function draftFromPolicy(policy:RequirementPolicy=defaultRequirementPolicy):RequirementDraft{
 const rows=[...artifactKinds.map(kind=>rowFor(kind,policy)),...(policy.customTypes??[]).map(type=>({...rowFor(type.name,policy),custom:true as const,code:type.code,saved:true as const}))];
 return{rows,dueSoonDays:String(dueSoonDaysUnder(policy)),retentionYears:String(retentionYearsUnder(policy)),greeting:policy.noticeWording?.greeting??'',closing:policy.noticeWording?.closing??'',generalRole:policy.roleLabels?.General??'',privilegedRole:policy.roleLabels?.Privileged??''};
}

/**
 * The built-in rules for the built-in types, timing, notice wording, and names, keeping the system's custom types as
 * they are. A custom type is the system's own addition, and removing it would stop its stored evidence from counting.
 */
export function builtInRulesKeepingCustomTypes(draft:RequirementDraft):RequirementDraft{
 const builtIn=draftFromPolicy();
 return{...builtIn,rows:[...builtIn.rows,...draft.rows.filter(row=>row.custom)]};
}
/** A new custom row: required for all users and renewed yearly until the operator says otherwise. */
export function newCustomRow():RequirementDraftRow{return{kind:'',code:'',custom:true,choice:'All Users',renewalMonths:'12',onlyForTypes:'',exceptWhenOnlyTypes:'',instruction:'',label:''}}
export const canAddCustomRow=(draft:RequirementDraft)=>draft.rows.filter(row=>row.custom).length<maxCustomTypes;

/** The code a blank code field stands for: the name's words joined by underscores, as in Badge_Training. */
export function suggestedCode(name:string){return name.trim().split(/[^A-Za-z0-9]+/).filter(Boolean).join('_')}

const wholeNumber=(value:string,max:number)=>/^\d+$/.test(value)&&+value>=1&&+value<=max;

/** The policy the editor describes, or the first problem an operator needs to fix. */
export function policyFromDraft(draft:RequirementDraft):{policy:RequirementPolicy}|{error:string}{
 const customTypes:CustomEvidenceType[]=[];
 for(const row of draft.rows.filter(item=>item.custom)){
  const name=row.kind.trim(),type={name,code:row.code?.trim()||suggestedCode(name)},problem=customTypeProblem(type,customTypes)??(row.saved?undefined:customCodeInsideBuiltInName(type.code));
  if(problem)return{error:`${name||'New evidence type'}: ${problem}`};
  customTypes.push(type);
 }
 const requirements:EvidenceRequirement[]=[];
 for(const row of draft.rows){
  if(row.choice==='Not Required')continue;
  const kind=row.kind.trim(),months=row.renewalMonths.trim();
  if(months&&!wholeNumber(months,maxRenewalMonths))return{error:`${kind}: enter a renewal period from 1 to ${maxRenewalMonths} months, or leave it blank if it never expires.`};
  const privileged=row.choice==='Privileged Users',only=privileged?parsePrivilegedTypes(row.onlyForTypes):[],except=privileged?parsePrivilegedTypes(row.exceptWhenOnlyTypes):[];
  if(only.length>20||except.length>20)return{error:`${kind}: list at most 20 privileged types.`};
  if(only.some(type=>type.length>100)||except.some(type=>type.length>100))return{error:`${kind}: each privileged type must be 100 characters or fewer.`};
  requirements.push({kind,audience:row.choice,...(only.length?{onlyForPrivilegedTypes:only}:{}),...(except.length?{exceptWhenOnlyPrivilegedTypes:except}:{}),...(months?{renewalMonths:+months}:{})});
 }
 const saar=requirements.find(item=>item.kind==='SAAR');
 if(!saar||saar.audience!=='All Users'||saar.renewalMonths!==undefined)return{error:'The SAAR must stay required for all users and never expire, because account status is read from it.'};
 const dueSoon=draft.dueSoonDays.trim(),retention=draft.retentionYears.trim();
 if(!wholeNumber(dueSoon,maxDueSoonDays))return{error:`Due Soon: enter how many days before the due date evidence shows as due soon, from 1 to ${maxDueSoonDays}.`};
 if(!wholeNumber(retention,maxRetentionYears))return{error:`Archive retention: enter how many years archived evidence is kept before it moves to Superseded, from 1 to ${maxRetentionYears}.`};
 // The built-in windows are not stored, so a policy that only matches the built-in rules stays equal to them.
 const windows={...(+dueSoon!==defaultDueSoonDays?{dueSoonDays:+dueSoon}:{}),...(+retention!==defaultRetentionYears?{retentionYears:+retention}:{})};
 const wording=noticeWordingFromDraft(draft);if('error'in wording)return wording;
 const roles=roleLabelsFromDraft(draft);if('error'in roles)return roles;const roleLabels=roles.roleLabels;
 const typeLabels:{kind:string;label:string}[]=[];
 for(const row of draft.rows.filter(item=>!item.custom)){
  const label=row.label.trim();if(!label||label===row.kind)continue;
  if(!typeLabelShape(label))return{error:`${row.kind}: use 2 to 40 letters, numbers, single spaces, or ( ) / . & ' - for the name it is shown as.`};
  if(typeLabels.some(other=>other.label.toUpperCase()===label.toUpperCase())||label.toUpperCase()!==row.kind.toUpperCase()&&draft.rows.some(other=>other!==row&&other.kind.trim().toUpperCase()===label.toUpperCase()))return{error:`${row.kind}: ${label} is already the name of another evidence type.`};
  typeLabels.push({kind:row.kind,label});
 }
 const policy=decodeRequirementPolicy({requirements,...windows,...(customTypes.length?{customTypes}:{}),...(wording.noticeWording?{noticeWording:wording.noticeWording}:{}),...(typeLabels.length?{typeLabels}:{}),...(roleLabels?{roleLabels}:{})});
 return policy?{policy}:{error:'These evidence requirements could not be saved. Check each row and try again.'};
}

/** The notice wording the editor describes. Text equal to the built-in greeting or closing, or blank, is not stored. */
function noticeWordingFromDraft(draft:RequirementDraft):{noticeWording?:NoticeWording}|{error:string}{
 const greeting=draft.greeting.trim(),closing=draft.closing.trim(),instructions:{kind:string;text:string}[]=[];
 if(greeting&&!noticeTextShape(greeting,maxGreetingLength))return{error:`Notice greeting: use one line of ${maxGreetingLength} characters or fewer.`};
 if(closing&&!noticeTextShape(closing,maxClosingLength))return{error:`Notice closing: use one line of ${maxClosingLength} characters or fewer.`};
 for(const row of draft.rows){
  const text=row.instruction.trim(),kind=row.kind.trim();if(!text)continue;
  if(!noticeTextShape(text,maxInstructionLength))return{error:`${kind}: use one line of ${maxInstructionLength} characters or fewer for its notice instruction.`};
  instructions.push({kind,text});
 }
 const wording:NoticeWording={...(greeting&&greeting!==defaultNoticeGreeting?{greeting}:{}),...(closing&&closing!==defaultNoticeClosing?{closing}:{}),...(instructions.length?{instructions}:{})};
 return Object.keys(wording).length?{noticeWording:wording}:{};
}
/** Role names from the draft. A name equal to the role's own name, or blank, is not stored. */
function roleLabelsFromDraft(draft:RequirementDraft):{roleLabels?:{General?:string;Privileged?:string}}|{error:string}{
 const typed={General:draft.generalRole.trim(),Privileged:draft.privilegedRole.trim()},labels:{General?:string;Privileged?:string}={};
 for(const role of ['General','Privileged'] as const){
  const label=typed[role];if(!label||label===role)continue;
  if(!typeLabelShape(label))return{error:`${role} role: use 2 to 40 letters, numbers, single spaces, or ( ) / . & ' - for the name it is shown as.`};
  const other=role==='General'?'Privileged':'General';
  if([other,typed[other]||other].some(name=>name.toUpperCase()===label.toUpperCase()))return{error:`${role} role: ${label} is already the name of the ${other} role.`};
  labels[role]=label;
 }
 return Object.keys(labels).length?{roleLabels:labels}:{};
}