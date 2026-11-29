export type ReadOnlyRecoveryCategory='availability'|'exclusive-access'|'database-integrity'|'audit-integrity'|'compatibility'|'other-edition'|'local-workspace'|'unknown';

export type ReadOnlyRecovery={
 systemId:string;
 context:string;
 detail:string;
 category:ReadOnlyRecoveryCategory;
 title:string;
 guidance:string;
 retryLabel:string;
 backupRestoreAvailable:boolean;
};

/** The one-time notice when an older workstation had several system folders mapped; R.A.P.T.O.R. now keeps one. */
export function droppedMappingsNotice(folders:readonly string[]){
 const list=folders.length===1?folders[0]:`${folders.slice(0,-1).join(', ')} and ${folders[folders.length-1]}`;
 return`R.A.P.T.O.R. tracks one information system, so this computer now keeps only the system you used last. ${list} ${folders.length===1?'is':'are'} no longer mapped here; nothing in ${folders.length===1?'that shared folder':'those shared folders'} was changed. A.U.D.I.T. manages several systems.`;
}

/** The startup notice for mapped folders A.U.D.I.T. has converted, which R.A.P.T.O.R. no longer opens. */
export function convertedToAuditNotice(folders:readonly string[]){
 const list=folders.length===1?folders[0]:`${folders.slice(0,-1).join(', ')} and ${folders[folders.length-1]}`;
 return`${list} ${folders.length===1?'was':'were'} converted to A.U.D.I.T., the Multi-System Edition, which keeps per-system rules R.A.P.T.O.R. cannot read. R.A.P.T.O.R. does not open ${folders.length===1?'it':'them'}, so those rules are never lost. Open ${folders.length===1?'it':'them'} in A.U.D.I.T.`;
}

function recoveryDetail(error:unknown){return error instanceof Error?error.message:typeof error==='string'?error:'The original failure did not provide additional detail.'}

export function readOnlyRecoveryFor(systemId:string,context:string,error:unknown):ReadOnlyRecovery{
 const detail=recoveryDetail(error),combined=`${context} ${detail}`;
 // A system the Multi-System Edition has saved: no R.A.P.T.O.R. update can open it, so never advise updating.
 if(/converted to A\.U\.D\.I\.T\./.test(detail))return{systemId,context,detail,category:'other-edition',title:'Open This System in A.U.D.I.T.',guidance:'A.U.D.I.T., the Multi-System Edition, has saved this information system with per-system rules that R.A.P.T.O.R. cannot read. R.A.P.T.O.R. will not open it, so those rules are never lost. Open the system in A.U.D.I.T. instead, or choose another system.',retryLabel:'Retry',backupRestoreAvailable:false};
 if(/audit|hash chain|chain head|signature receipt/i.test(combined))return{systemId,context,detail,category:'audit-integrity',title:'Audit Integrity Requires Attention',guidance:'The audit chain must be repaired or independently reviewed before Full Access can reopen. A database backup cannot replace audit history.',retryLabel:'Verify Audit And Retry',backupRestoreAvailable:false};
 if(/schema|database version|client version|requires (?:a )?newer|unsupported version|incompatible/i.test(combined))return{systemId,context,detail,category:'compatibility',title:'Application Update Required',guidance:'Use the current approved R.A.P.T.O.R. release, then retry. This version will not overwrite records created by a newer client.',retryLabel:'Retry After Updating',backupRestoreAvailable:false};
 if(/another operator|exclusive|editor lease|lease.*(?:owned|held|acquire)|in use/i.test(combined))return{systemId,context,detail,category:'exclusive-access',title:'Another Editor Has Full Access',guidance:'Read-Only lookup can continue. Retry after the other operator commits or ends the Full Access session.',retryLabel:'Retry Full Access',backupRestoreAvailable:false};
 if(/protected local|local workspace|decrypt|windows account|dpapi|local working database/i.test(combined))return{systemId,context,detail,category:'local-workspace',title:'Protected Local Workspace Requires Attention',guidance:'Keep the workspace preserved. Retry after confirming the same Windows account is in use, or use the dedicated legacy-workspace recovery when it is offered.',retryLabel:'Retry Protected Workspace',backupRestoreAvailable:false};
 if(/network|vpn|shared folder|unavailable|offline|failed to fetch|timed? out|stopped responding|connection|path.*(?:missing|not found)|file system/i.test(combined))return{systemId,context,detail,category:'availability',title:'Shared Storage Is Unavailable',guidance:'Protected cached status remains available. Confirm the mapped drive or VPN is connected, then retry the verified Full Access check.',retryLabel:'Retry Shared Connection',backupRestoreAvailable:false};
 if(/database|manifest|checksum|sha-?256|snapshot|backup|content hash|integrity|malformed|invalid data/i.test(combined))return{systemId,context,detail,category:'database-integrity',title:'Database Integrity Requires Recovery',guidance:'Retry verification first. If it still fails, select and drill a verified snapshot before restoring it under an exclusive editor lease.',retryLabel:'Verify And Retry Full Access',backupRestoreAvailable:true};
 return{systemId,context,detail,category:'unknown',title:'Full Access Could Not Be Verified',guidance:'Read-Only lookup remains available. Retry the controlled verification; the failure will remain in the daily error report.',retryLabel:'Retry Full Access',backupRestoreAvailable:false};
}
