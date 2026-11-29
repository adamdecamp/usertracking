import {defaultNoticeClosing,defaultNoticeGreeting,defaultRequirementPolicy,dueSoonDaysUnder,dueSoonLabel,kindLabelUnder,sameRequirementPolicy,type RequirementPolicy} from './domain/requirement-policy.ts';
import {artifactKinds,evidenceFilenameCode} from './filename-utils.ts';

/** 'Due Within 30 Days' is the stored key of the Due Soon state; its text follows each system's window. */
export type NotificationState='Missing'|'Due Within 30 Days'|'Overdue';

export const dodCyberTrainingUrl='https://www.cyber.mil/cyber-awareness-challenge';
export const privilegedUserTrainingUrl='https://www.cdse.edu/Training/eLearning/DS-IA112/';
export const userAgreementTemplateFilename='Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf';
export const qualificationMemoTemplatePattern='Last_First_(Org)_8140_Qualification_Memo_DDMMMYYYY.pdf';
export const annualRevalidationNotice='DoD Cyber Certifications, 8140 Certification Memos, DTA Training, Privileged User Training, and User Agreements must be revalidated annually.';
export const digitalSignatureNotice='If the requested document requires a digital signature, complete all fields before signing. A digital signature cannot be applied until all fields on the form are filled out.';
export const qualificationMemoNotice='Please complete and return only the attached 8140 Qualification Memo. DoD 8570 has been superseded by DoD 8140. We no longer require copies of your certifications, so do not attach certification documents. Enter the supporting certification information on the memo. You cannot self-certify; the memo must be reviewed and certified by the appropriate authorized official.';

export type NotificationTemplate='user-agreement'|'8140-qualification-memo'|null;
export type NotificationIssue={state:NotificationState;requirement:string};

/**
 * What a draft says about timing for the recipients' system: the Due Soon window, and which documents are renewed
 * how often. Undefined values mean the recipients' systems differ, so the draft uses wording true for all of them.
 */
export type NotificationWording={dueSoonDays?:number;revalidationNotice:string;
 /** The system's own greeting, closing, and per-type instructions. Absent means the built-in text. */
 greeting?:string;closing?:string;instructions?:Readonly<Record<string,string>>;
 /** Display names the recipients' systems share for built-in types. Filename formats keep the stored names. */
 labels?:Readonly<Record<string,string>>;
 /** Filename codes the recipients' systems share for custom types, so a notice names each system's own code. */
 codes?:Readonly<Record<string,string>>};
const shownName=(wording:NotificationWording,requirement:string)=>wording.labels?.[requirement]??requirement;
export const mixedRevalidationNotice='Each document must be revalidated on the schedule set for your information system.';

const pluralKind:Record<string,string>={'DoD Cyber Cert':'DoD Cyber Certifications','User Agreement':'User Agreements','8140 Cert Memo':'8140 Certification Memos','Privileged User Training Cert':'Privileged User Training','DTA Training':'DTA Training'};
const listed=(items:string[])=>items.length<3?items.join(' and '):`${items.slice(0,-1).join(', ')}, and ${items.at(-1)}`;

/** The renewal sentence for one policy. The built-in rules keep the original sentence word for word. */
export function revalidationNoticeFor(policy:RequirementPolicy){
 if(policy.requirements.every(item=>defaultRequirementPolicy.requirements.find(base=>base.kind===item.kind)?.renewalMonths===item.renewalMonths)&&policy.requirements.filter(item=>item.renewalMonths!==undefined).length===5)return annualRevalidationNotice;
 const byMonths=new Map<number,string[]>();
 for(const item of policy.requirements)if(item.renewalMonths!==undefined)byMonths.set(item.renewalMonths,[...(byMonths.get(item.renewalMonths)??[]),pluralKind[item.kind]??item.kind]);
 if(!byMonths.size)return '';
 return [...byMonths.entries()].sort(([left],[right])=>left-right).map(([months,kinds])=>`${listed(kinds)} must be revalidated ${months===12?'annually':months%12===0?`every ${months/12} years`:`every ${months} month${months===1?'':'s'}`}.`).join(' ');
}

/** Wording for a draft to users of these policies: exact when they agree, general when they differ. */
export function notificationWordingFor(policies:readonly RequirementPolicy[]):NotificationWording{
 const all=policies.length?policies:[defaultRequirementPolicy],same=all.every(policy=>sameRequirementPolicy(policy,all[0]));
 const days=new Set(all.map(dueSoonDaysUnder)),notice=same?all[0].noticeWording:undefined;
 // A draft to systems whose wording differs uses the built-in greeting, closing, and instructions, which suit every system.
 return{dueSoonDays:days.size===1?[...days][0]:undefined,revalidationNotice:same?revalidationNoticeFor(all[0]):mixedRevalidationNotice,
  ...(notice?.greeting?{greeting:notice.greeting}:{}),...(notice?.closing?{closing:notice.closing}:{}),
  ...(notice?.instructions?.length?{instructions:Object.fromEntries(notice.instructions.map(item=>[item.kind,item.text]))}:{}),
  ...sharedLabels(all),...sharedCodes(all)};
}

/** Custom-type codes every policy that defines the type agrees on. */
function sharedCodes(policies:readonly RequirementPolicy[]){
 const byName=new Map<string,Set<string>>();
 for(const policy of policies)for(const type of policy.customTypes??[])byName.set(type.name,(byName.get(type.name)??new Set<string>()).add(type.code));
 const codes=[...byName].filter(([,values])=>values.size===1).map(([name,values])=>[name,[...values][0]]);
 return codes.length?{codes:Object.fromEntries(codes) as Record<string,string>}:{};
}


/** Display names every policy agrees on; a type whose name differs between them keeps its own name. */
function sharedLabels(policies:readonly RequirementPolicy[]){
 const labels=artifactKinds.flatMap(kind=>{const names=new Set(policies.map(policy=>kindLabelUnder(policy,kind)));const name=[...names][0];return names.size===1&&name!==kind?[[kind,name] as const]:[]});
 return labels.length?{labels:Object.fromEntries(labels)}:{};
}

const builtInWording:NotificationWording={dueSoonDays:30,revalidationNotice:annualRevalidationNotice};

/** The text shown for a state: the Due Soon key reads as the recipients' window. */
export function notificationStateLabel(state:NotificationState,dueSoonDays:number|undefined=30){return state==='Due Within 30 Days'?dueSoonLabel(dueSoonDays):state}

const filenameByRequirement:Record<string,{format:string;example:string}>={
 SAAR:{format:'Last_First_(ORG)_GEN_SAAR_DDMMMYYYY.pdf or Last_First_(ORG)_PRIV_TYPE_SAAR_DDMMMYYYY.pdf',example:'Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf or Brown_Jacob_(LM)_PRIV_DTA_SAAR_26AUG2026.pdf'},
 'DoD Cyber Cert':{format:'Last_First_(ORG)_DoD_Cyber_Cert_DDMMMYYYY.pdf',example:'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf'},
 'User Agreement':{format:'Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf',example:'Brown_Jacob_(LM)_User_Agreement_26AUG2026.pdf'},
 '8140 Cert Memo':{format:'Last_First_(ORG)_8140_Cert_Memo_DDMMMYYYY.pdf',example:'Brown_Jacob_(LM)_8140_Cert_Memo_26AUG2026.pdf'},
 'Privileged User Training Cert':{format:'Last_First_(ORG)_Privileged_User_Training_Cert_DDMMMYYYY.pdf',example:'Brown_Jacob_(LM)_Privileged_User_Training_Cert_26AUG2026.pdf'},
 'DTA Training':{format:'Last_First_(ORG)_DTA_Training_DDMMMYYYY.pdf',example:'Brown_Jacob_(LM)_DTA_Training_26AUG2026.pdf'},
};

/** Every Outlook draft uses one subject format: Tag — System — Topic — Detail. */
export type OutlookDraftSubjectTag='Action Required'|'For Review'|'Notice';
export function outlookDraftSubject(tag:OutlookDraftSubjectTag,system:string,topic:string,detail:string){
 const part=(value:string)=>value.replace(/[\r\n]+/g,' ').replace(/\s+/g,' ').trim();
 return [tag,part(system)||'Information System',part(topic),part(detail)].filter(Boolean).join(' — ');
}

export function notificationFilenameStandard(requirement:string,code?:string){
 const fallback=`Last_First_(ORG)_${(code??evidenceFilenameCode(requirement)).replace(/[^A-Za-z0-9]+/g,'_')}_DDMMMYYYY.pdf`;
 return filenameByRequirement[requirement]??{format:fallback,example:fallback.replace('Last_First_(ORG)','Brown_Jacob_(LM)').replace('DDMMMYYYY','26AUG2026')};
}

export function notificationUsesUserAgreementTemplate(state:NotificationState,requirement:string){
 return requirement==='User Agreement'&&['Missing','Due Within 30 Days','Overdue'].includes(state);
}

export function notificationTemplateFor(state:NotificationState,requirement:string):NotificationTemplate{
 if(notificationUsesUserAgreementTemplate(state,requirement))return'user-agreement';
 if(requirement==='8140 Cert Memo'&&['Missing','Due Within 30 Days','Overdue'].includes(state))return'8140-qualification-memo';
 return null;
}

export function availableNotificationKinds(state:NotificationState,kinds:readonly string[]){
 return state==='Missing'?[...kinds]:kinds.filter(kind=>kind!=='SAAR');
}

export function notificationKindForState(state:NotificationState,current:string,kinds:readonly string[]){
 const available=availableNotificationKinds(state,kinds);
 return available.includes(current)?current:available[0]??'';
}

export function notificationBody(state:NotificationState,requirement:string,wording:NotificationWording=builtInWording){
 const dueSoon=wording.dueSoonDays===undefined?'is due soon':`is due within ${wording.dueSoonDays} day${wording.dueSoonDays===1?'':'s'}`;
 const issue=state==='Missing'?`Our records show that we do not have a current ${shownName(wording,requirement)} for your account.`:state==='Due Within 30 Days'?`Our records show that your ${shownName(wording,requirement)} ${dueSoon}.`:`Our records show that your ${shownName(wording,requirement)} is overdue.`;
 const filenameStandard=notificationFilenameStandard(requirement,wording.codes?.[requirement]);
 const customInstruction=wording.instructions?.[requirement];
 const trainingInstruction=customInstruction?`\n\n${customInstruction}`:requirement==='DoD Cyber Cert'?`\n\nPlease complete the DoD Cyber Awareness Challenge at the official DoD Cyber Exchange website:\n${dodCyberTrainingUrl}`:requirement==='Privileged User Training Cert'?`\n\nPlease complete the CDSE Privileged User Cybersecurity Responsibilities training at the official CDSE website:\n${privilegedUserTrainingUrl}\n\nA free account is required to complete the training.`:requirement==='8140 Cert Memo'?`\n\n${qualificationMemoNotice}`:'';
 const trainingRequirement=['DoD Cyber Cert','Privileged User Training Cert','DTA Training'].includes(requirement),responseRequest=trainingRequirement?'Once complete, please send us a copy of your certificate using the filename format below.':requirement==='User Agreement'?`Please complete and return the ${shownName(wording,requirement)} using the filename format below.`:requirement==='SAAR'?`Please complete and return the ${shownName(wording,requirement)} using the filename format below.`:requirement==='8140 Cert Memo'?'Use the filename format below when returning the completed memo.':`Please send us a current copy of your ${shownName(wording,requirement)} using the filename format below.`;
 const filenameInstruction=`\n\nUsing this format helps us associate the document with the correct account and accurately track its due date.\n\nIMPORTANT — REQUIRED FILE NAME\n\nFormat: ${filenameStandard.format}\nExample: ${filenameStandard.example}\n\nFiles that do not follow this naming standard may be returned for correction.`;
 const renewal=wording.revalidationNotice?`\n\n${wording.revalidationNotice}`:'';
 return `${wording.greeting??defaultNoticeGreeting}\n\n${issue}${renewal}${trainingInstruction}\n\n${digitalSignatureNotice}\n\n${responseRequest}${filenameInstruction}\n\nIf you have already submitted this document, please let us know so we can verify that it was received and properly recorded. Keeping this requirement current helps prevent an interruption to your system access.\n\nFor security, this message will never ask you to provide a password or other login credentials by email.\n\n${wording.closing??defaultNoticeClosing}`;
}

// The built-in instruction for each type in a multi-item draft, in the order they appear.
const individualInstructionOrder=['DoD Cyber Cert','Privileged User Training Cert','8140 Cert Memo','User Agreement'];
const builtInIndividualInstruction:Record<string,string>={
 'DoD Cyber Cert':`DoD Cyber Awareness Challenge:\n${dodCyberTrainingUrl}`,
 'Privileged User Training Cert':`CDSE Privileged User Cybersecurity Responsibilities training (a free account is required):\n${privilegedUserTrainingUrl}`,
 '8140 Cert Memo':qualificationMemoNotice,
 'User Agreement':'Please complete and return the attached User Agreement.',
};

export function individualNotificationBody(issues:readonly NotificationIssue[],attemptNumber=1,wording:NotificationWording=builtInWording){
 const unique=Array.from(new Map(issues.map(issue=>[`${issue.state}:${issue.requirement}`,issue])).values());
 if(!unique.length)throw new Error('At least one compliance requirement is needed to prepare an Outlook draft.');
 if(!Number.isSafeInteger(attemptNumber)||attemptNumber<1)throw new Error('The notification attempt number must be a positive whole number.');
 const issueLines=unique.map(issue=>`• ${shownName(wording,issue.requirement)} — ${notificationStateLabel(issue.state,wording.dueSoonDays)}`).join('\n');
 const requirements=new Set(unique.map(issue=>issue.requirement));
 // A system's own instruction replaces the built-in one for its type; types with no instruction add nothing.
 const instructions=[...individualInstructionOrder.filter(kind=>requirements.has(kind)),...[...requirements].filter(kind=>!individualInstructionOrder.includes(kind))].map(kind=>wording.instructions?.[kind]??builtInIndividualInstruction[kind]).filter((text):text is string=>!!text);
 const standards=unique.map(issue=>{const standard=notificationFilenameStandard(issue.requirement,wording.codes?.[issue.requirement]);return `${shownName(wording,issue.requirement)}\nFormat: ${standard.format}\nExample: ${standard.example}`}).join('\n\n');
 const supplemental=instructions.length?`\n\n${instructions.join('\n\n')}`:'';
 const priorDrafts=attemptNumber-1,attemptStatement=priorDrafts===0?'Contact Attempt 1: This is our first documented outreach regarding these requirements.':`Contact Attempt ${attemptNumber}: Our records show that ${priorDrafts} previous Outlook draft${priorDrafts===1?' was':'s were'} prepared regarding these outstanding requirements.`;
 return `${wording.greeting??defaultNoticeGreeting}\n\nOur records show that the following account documents need your attention:\n\n${issueLines}\n\n${attemptStatement}${wording.revalidationNotice?`\n\n${wording.revalidationNotice}`:''}${supplemental}\n\n${digitalSignatureNotice}\n\nPlease complete or provide the applicable documents using the filename standards below. Using these formats helps us associate each document with the correct account and accurately track its due date.\n\nIMPORTANT — REQUIRED FILE NAMES\n\n${standards}\n\nFiles that do not follow these naming standards may be returned for correction.\n\nIf you have already submitted any of these documents, please let us know so we can verify that they were received and properly recorded. Keeping these requirements current helps prevent an interruption to your system access.\n\nFor security, this message will never ask you to provide a password or other login credentials by email.\n\n${wording.closing??defaultNoticeClosing}`;
}
