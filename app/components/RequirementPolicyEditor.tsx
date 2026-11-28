'use client';

import {draftFromPolicy,requirementChoices,type RequirementChoice,type RequirementDraft,type RequirementDraftRow} from '../application/requirement-policy-draft';
import {maxDueSoonDays,maxRetentionYears} from '../domain/requirement-policy';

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
   const saar=row.kind==='SAAR',privileged=row.choice==='Privileged Users';
   return <fieldset key={row.kind} className="requirement-row">
    <legend>{row.kind}</legend>
    <label>Required For<select aria-label={`${row.kind} Required For`} value={row.choice} disabled={saar} onChange={event=>update(index,{choice:event.target.value as RequirementChoice})}>{requirementChoices.map(choice=><option key={choice}>{choice}</option>)}</select></label>
    <label>Renew Every (months)<input aria-label={`${row.kind} Renew Every (months)`} inputMode="numeric" maxLength={3} placeholder={saar?'Never expires':'Never'} value={row.renewalMonths} disabled={saar||row.choice==='Not Required'} onChange={event=>update(index,{renewalMonths:event.target.value})}/></label>
    {privileged&&<>
     <label>Only for Privileged Types<input aria-label={`${row.kind} Only for Privileged Types`} maxLength={500} placeholder="Any type" value={row.onlyForTypes} onChange={event=>update(index,{onlyForTypes:event.target.value})}/></label>
     <label>Not When Their Only Types Are<input aria-label={`${row.kind} Not When Their Only Types Are`} maxLength={500} placeholder="None" value={row.exceptWhenOnlyTypes} onChange={event=>update(index,{exceptWhenOnlyTypes:event.target.value})}/></label>
    </>}
    {saar&&<small>Always required for all users and never expires, because account status is read from it.</small>}
   </fieldset>;
  })}
  <fieldset className="requirement-row">
   <legend>Timing</legend>
   <label>Due Soon Starts (days before due)<input aria-label="Due Soon Starts (days before due)" inputMode="numeric" maxLength={3} value={draft.dueSoonDays} onChange={event=>onChange({...draft,dueSoonDays:event.target.value})}/></label>
   <label>Keep Archived Evidence (years)<input aria-label="Keep Archived Evidence (years)" inputMode="numeric" maxLength={2} value={draft.retentionYears} onChange={event=>onChange({...draft,retentionYears:event.target.value})}/></label>
   <small>Due Soon: 1 to {maxDueSoonDays} days, 30 built in. Archived evidence older than the retention period moves to Superseded: 1 to {maxRetentionYears} years, 5 built in.</small>
  </fieldset>
  <div className="system-actions"><button type="button" onClick={()=>onChange(draftFromPolicy())}>Use Built-in Rules</button></div>
 </fieldset>;
}
