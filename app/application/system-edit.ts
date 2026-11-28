import type {SystemRecord} from '../domain/tracker-models.ts';
import {describeOrganizationContactChanges} from '../domain/organization-contacts.ts';
import {describeRequirementPolicyChanges} from '../domain/requirement-policy.ts';

/** Each change in an information-system edit as its own phrase, listing only the fields that changed. */
function systemEditParts(previous:SystemRecord,next:SystemRecord):string[]{
 const contactChanges=describeOrganizationContactChanges(previous.organizationContacts,next.organizationContacts);
 return [
  previous.name!==next.name?`name ${previous.name} to ${next.name}`:'',
  previous.type!==next.type?`type ${previous.type} to ${next.type}`:'',
  previous.organization!==next.organization?`organization ${previous.organization||'not specified'} to ${next.organization||'not specified'}`:'',
  previous.archived!==next.archived?`${next.archived?'archived':'unarchived'} system and linked user records`:'',
  previous.timeZone!==next.timeZone?`time zone ${previous.timeZone||'not set'} to ${next.timeZone||'not set'}`:'',
  contactChanges?`organization contacts ${contactChanges}`:'',
  ...describeRequirementPolicyChanges(previous.requirementPolicy,next.requirementPolicy).map(change=>`evidence requirements ${change}`),
 ].filter(Boolean);
}

/** Audit description of an information-system edit, listing only the fields that changed. */
export function describeSystemEdit(previous:SystemRecord,next:SystemRecord):string{return systemEditParts(previous,next).join('; ')}

/**
 * The launcher keeps at most 500 characters of an audit entry, so a long system edit is written as several entries,
 * each under `limit`, with no change split across two. The first entry reads EDIT SYSTEM; the rest say they continue it.
 */
export function systemEditAuditEntries(previous:SystemRecord,next:SystemRecord,limit=480):string[]{
 const entries:string[]=[];let current='';
 for(const part of systemEditParts(previous,next)){
  const prefix=entries.length||current?'':'EDIT SYSTEM: ',candidate=current?`${current}; ${part}`:`${entries.length?'EDIT SYSTEM (continued): ':prefix}${part}`;
  if(current&&candidate.length>limit){entries.push(current);current=`EDIT SYSTEM (continued): ${part}`}else current=candidate;
 }
 if(current)entries.push(current);
 return entries.map(entry=>entry.length>limit?`${entry.slice(0,limit-1)}…`:entry);
}

/** True when nothing an operator can edit on the system has changed. */
export function systemEditIsUnchanged(previous:SystemRecord,next:SystemRecord):boolean{
 return describeSystemEdit(previous,next)==='';
}

/**
 * Whether to ask for this system's time zone now. `editorReady` means an active
 * Full Access session holds this mapped system with no other dialog open.
 */
export function needsTimeZonePrompt(input:{editorReady:boolean;system?:SystemRecord;deferred:readonly string[]}):boolean{
 const {system}=input;
 return !!system&&input.editorReady&&!system.archived&&!system.timeZone&&!input.deferred.includes(system.id);
}
