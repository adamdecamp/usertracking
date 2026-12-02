'use client';

import {useState} from 'react';
import {accountCreationBatches,openAccountCreationDraft,withAccountCreationDraft} from '../application/saar-batch-send';
import type {SaarFormRequest} from '../application/saar-form-setup';
import type {OrganizationContact} from '../domain/organization-contacts';
import {saarRequestLabel,type SaarRequest} from '../domain/saar-requests';
import type {SaarFieldMap} from '../domain/saar-stages';

export type SaarAccountCreationDraftsProps={
 requests:readonly SaarRequest[];
 send:SaarFormRequest;
 map:SaarFieldMap;
 contacts:readonly OrganizationContact[];
 systemName:string;
 systemOrganization:string;
 actor:string;
 now:()=>Date;
 onSave:(requests:SaarRequest[],audit:string)=>Promise<void>;
};

/**
 * Send for Account Creation: every request with its approvals that has not been sent yet, grouped by who creates the
 * account. Each group is one Outlook draft with all of its SAARs attached; the operator reviews and sends it from Outlook.
 */
export function SaarAccountCreationDrafts({requests,send,map,contacts,systemName,systemOrganization,actor,now,onSave}:SaarAccountCreationDraftsProps){
 const batches=accountCreationBatches(requests,contacts,systemOrganization);
 const[to,setTo]=useState<Record<string,string>>({}),[busy,setBusy]=useState(''),[error,setError]=useState(''),[message,setMessage]=useState('');
 if(!batches.length)return message?<p className="hint" role="status">{message}</p>:null;
 const prepare=async(key:string)=>{
  const batch=batches.find(item=>item.key===key);if(!batch)return;const address=(to[key]??batch.to).trim();
  setBusy(key);setError('');setMessage('');
  try{
   const{receipt,attachments}=await openAccountCreationDraft(send,batch.requests,address,systemName,map.accountCreated);
   const result=withAccountCreationDraft(requests,batch.requests,address,{at:now().toISOString(),actor,organization:batch.organization,operationId:receipt.operationId,attachments});
   await onSave(result.requests,result.audit);
   setMessage(`Outlook draft queued to ${address} with ${batch.requests.length} SAAR${batch.requests.length===1?'':'s'} attached. Review and send it from Outlook.`);
  }catch(caught){setError(caught instanceof Error?caught.message:'The Outlook draft could not be prepared.')}
  finally{setBusy('')}
 };
 return <section className="saar-account-creation" aria-label="Send for Account Creation">
  <h4>Send for Account Creation</h4>
  <p className="hint">These SAARs have every approval and have not been sent yet. Each organization gets one draft with all of its SAARs attached.</p>
  {message&&<p className="hint" role="status">{message}</p>}
  {error&&<p className="restore-warning" role="alert">{error}</p>}
  <ul className="saar-account-creation-list">{batches.map(batch=><li key={batch.key}>
   <b>{batch.delegated?batch.organization:`${batch.organization||'System owner'} (system owner)`}</b>: {batch.requests.map(saarRequestLabel).join('; ')}
   <span className="directory-actions"><label><span>To</span><input type="email" aria-label={`Account creator email for ${batch.organization}`} placeholder="Who creates these accounts" value={to[batch.key]??batch.to} maxLength={254} disabled={!!busy} onChange={event=>{const value=event.target.value;setTo(current=>({...current,[batch.key]:value}))}}/></label><button type="button" className="primary" disabled={!!busy||!(to[batch.key]??batch.to).trim()} onClick={()=>void prepare(batch.key)}>{busy===batch.key?'Preparing…':`Prepare Draft (${batch.requests.length} SAAR${batch.requests.length===1?'':'s'})`}</button></span>
  </li>)}</ul>
 </section>;
}
