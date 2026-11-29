'use client';

import {builtInRulesKeepingCustomTypes,canAddCustomRow,newCustomRow,requirementChoices,suggestedCode,type RequirementChoice,type RequirementDraft,type RequirementDraftRow} from '../application/requirement-policy-draft';
import {defaultNoticeClosing,defaultNoticeGreeting,maxClosingLength,maxDueSoonDays,maxGreetingLength,maxInstructionLength,maxRetentionYears} from '../domain/requirement-policy';

// Evidence types whose notices carry a built-in instruction, such as a training link or the attached form.
const builtInInstructionKinds=['DoD Cyber Cert','Privileged User Training Cert','8140 Cert Memo','User Agreement'];

/**
 * Manage Systems editor for one system's evidence requirements: one row per built-in evidence type, saying who must
 * hold it and how often it is renewed, then when evidence shows as Due Soon and how long archived evidence is kept.
 * The SAAR row is fixed, because account status is read from the SAAR.
 */
export function RequirementPolicyEditor({draft,onChange,disabled=false}:{draft:RequirementDraft;onChange:(draft:RequirementDraft)=>void;disabled?:boolean}){
 const update=(index:number,patch:Partial<RequirementDraftRow>)=>onChange({...draft,rows:draft.rows.map((row,position)=>position===index?{...row,...patch}:row)});
 return <fieldset className="requirement-editor span2" disabled={disabled}>
  <legend>Evidence Requirements</legend>
  <p className="hint">Choose which evidence this system requires and how often it is renewed. Leave Renew Every blank for evidence that never expires. Changes apply to every user in this system once you save.</p>
  {draft.rows.map((row,index)=>{
   const saar=row.kind==='SAAR',privileged=row.choice==='Privileged Users',label=row.kind.trim()||'New Evidence Type';
   // A custom row's name changes as it is typed, so it is keyed by position to keep focus in the field.
   return <fieldset key={row.custom?`custom-${index}`:row.kind} className="requirement-row">
    <legend>{label}</legend>
    {!row.custom&&<label>Shown As<input aria-label={`${label} Shown As`} maxLength={40} placeholder={row.kind} value={row.label} onChange={event=>update(index,{label:event.target.value})}/></label>}
    {row.custom&&<>
     <label>Evidence Type Name<input aria-label={`${label} Evidence Type Name`} maxLength={40} placeholder="Badge Training" value={row.kind} readOnly={row.saved} onChange={event=>update(index,{kind:event.target.value})}/></label>
     <label>Filename Code<input aria-label={`${label} Filename Code`} maxLength={40} readOnly={row.saved} placeholder={suggestedCode(row.kind)||'Badge_Training'} value={row.code??''} onChange={event=>update(index,{code:event.target.value})}/></label>
    </>}
    <label>Required For<select aria-label={`${label} Required For`} value={row.choice} disabled={saar} onChange={event=>update(index,{choice:event.target.value as RequirementChoice})}>{requirementChoices.map(choice=><option key={choice}>{choice}</option>)}</select></label>
    <label>Renew Every (months)<input aria-label={`${label} Renew Every (months)`} inputMode="numeric" maxLength={3} placeholder={saar?'Never expires':'Never'} value={row.renewalMonths} disabled={saar||row.choice==='Not Required'} onChange={event=>update(index,{renewalMonths:event.target.value})}/></label>
    {privileged&&<>
     <label>Only for Privileged Types<input aria-label={`${label} Only for Privileged Types`} maxLength={500} placeholder="Any type" value={row.onlyForTypes} onChange={event=>update(index,{onlyForTypes:event.target.value})}/></label>
     <label>Not When Their Only Types Are<input aria-label={`${label} Not When Their Only Types Are`} maxLength={500} placeholder="None" value={row.exceptWhenOnlyTypes} onChange={event=>update(index,{exceptWhenOnlyTypes:event.target.value})}/></label>
    </>}
    <label className="wide">Notice Instruction<input aria-label={`${label} Notice Instruction`} maxLength={maxInstructionLength} placeholder={builtInInstructionKinds.includes(row.kind)?'Built-in instruction':'None'} value={row.instruction} onChange={event=>update(index,{instruction:event.target.value})}/></label>
    {saar&&<small>Always required for all users and never expires, because account status is read from it.</small>}
    {row.custom&&<small>Files are recognized by the code, as in Last_First_(ORG)_{row.code?.trim()||suggestedCode(row.kind)||'Code'}_01JAN2026.pdf, and stored in the organization&apos;s {row.kind.trim()||'type'} folder.{row.saved&&' Its name and code stay fixed, because stored evidence is filed under them. Removing it stops that evidence from counting until the type is added back with the same name and code; a new type with another code does not read files already named with this one.'} <button type="button" className="link-button" onClick={()=>onChange({...draft,rows:draft.rows.filter((_,position)=>position!==index)})}>Remove {label}</button></small>}
   </fieldset>;
  })}
  {canAddCustomRow(draft)&&<div className="system-actions"><button type="button" onClick={()=>onChange({...draft,rows:[...draft.rows,newCustomRow()]})}>Add Evidence Type</button></div>}
  <fieldset className="requirement-row">
   <legend>Role Names</legend>
   <label>General Shown As<input aria-label="General Shown As" maxLength={40} placeholder="General" value={draft.generalRole} onChange={event=>onChange({...draft,generalRole:event.target.value})}/></label>
   <label>Privileged Shown As<input aria-label="Privileged Shown As" maxLength={40} placeholder="Privileged" value={draft.privilegedRole} onChange={event=>onChange({...draft,privilegedRole:event.target.value})}/></label>
   <small>What this system calls each role on screen and in exports. Stored records, SAAR filenames (GEN and PRIV), and the audit log keep the built-in names. Blank keeps the built-in name.</small>
  </fieldset>
  <fieldset className="requirement-row">
   <legend>Notices</legend>
   <label>Greeting<input aria-label="Notice Greeting" maxLength={maxGreetingLength} placeholder={defaultNoticeGreeting} value={draft.greeting} onChange={event=>onChange({...draft,greeting:event.target.value})}/></label>
   <label className="wide">Closing<input aria-label="Notice Closing" maxLength={maxClosingLength} placeholder={defaultNoticeClosing} value={draft.closing} onChange={event=>onChange({...draft,closing:event.target.value})}/></label>
   <small>Blank keeps the built-in text. A Notice Instruction above replaces that type&apos;s built-in instruction, such as the training link. Outlook shows notice text as plain text, so a web address is not made into a link.</small>
  </fieldset>
  <fieldset className="requirement-row">
   <legend>Timing</legend>
   <label>Due Soon Starts (days before due)<input aria-label="Due Soon Starts (days before due)" inputMode="numeric" maxLength={3} value={draft.dueSoonDays} onChange={event=>onChange({...draft,dueSoonDays:event.target.value})}/></label>
   <label>Keep Archived Evidence (years)<input aria-label="Keep Archived Evidence (years)" inputMode="numeric" maxLength={2} value={draft.retentionYears} onChange={event=>onChange({...draft,retentionYears:event.target.value})}/></label>
   <small>Due Soon: 1 to {maxDueSoonDays} days, 30 built in. Archived evidence older than the retention period moves to Superseded: 1 to {maxRetentionYears} years, 5 built in.</small>
  </fieldset>
  <div className="system-actions"><button type="button" onClick={()=>onChange(builtInRulesKeepingCustomTypes(draft))}>Use Built-in Rules</button></div>
 </fieldset>;
}
