import {saarRequestLabel,type SaarRequest,type SaarRequestCopy} from '../domain/saar-requests.ts';
import type {Artifact,UserRecord} from '../domain/tracker-models.ts';
import {canonicalArtifactKind} from '../filename-utils.ts';
import {saarRequestUser} from './saar-ingest-link.ts';

/** The copy with Part IV "Created By" signed: the newest one, since a request is complete only once that stage is signed. */
export function completedSaarCopy(request:SaarRequest):SaarRequestCopy|undefined{
 return [...request.copies].reverse().find(copy=>copy.signedStages.includes('accountCreated'));
}

export type SaarCloseOutEvidence={user:UserRecord;artifact:Artifact};

const lower=(value:string)=>value.trim().toLowerCase();

/**
 * Where the completed SAAR is filed on the person's user record. An ingested SAAR is found by the evidence name the
 * link recorded; one the operator filed with Add User or the user's update is the newest SAAR stored after the
 * completed copy came in. Undefined until the SAAR is filed, so a request never closes on evidence that is not there.
 */
export function saarCloseOutEvidence(request:SaarRequest,users:readonly UserRecord[],systemId:string):SaarCloseOutEvidence|undefined{
 const copy=completedSaarCopy(request),user=saarRequestUser(request,users,systemId);
 if(request.status!=='open'||request.stage!=='complete'||!copy||!user)return;
 const saars=user.artifacts.filter(artifact=>canonicalArtifactKind(artifact.kind)==='SAAR');
 if(copy.evidence){const artifact=saars.find(item=>lower(item.filename)===lower(copy.evidence!));return artifact&&{user,artifact}}
 const received=Date.parse(copy.received),filed=saars.filter(item=>!!item.storedAt&&Date.parse(item.storedAt)>=received).sort((left,right)=>Date.parse(right.storedAt!)-Date.parse(left.storedAt!));
 return filed[0]&&{user,artifact:filed[0]};
}

export type SaarCloseOut={request:SaarRequest;audit:string;message:string};

/** Closes a complete request against the SAAR filed on the user, recording which file and which user. */
export function closeSaarRequest(request:SaarRequest,evidence:SaarCloseOutEvidence,context:{now:string;actor:string}):SaarCloseOut{
 if(request.status!=='open'||request.stage!=='complete')throw new Error('Only an open SAAR request with Part IV signed can be closed out.');
 const filename=evidence.artifact.filename.slice(0,260),next:SaarRequest={...request,userId:evidence.user.id,status:'closed',ended:context.now,endedBy:context.actor,closedArtifact:filename};
 return{
  request:next,
  audit:`SAAR REQUEST CLOSED: ${saarRequestLabel(next)}; filed as ${filename}${evidence.artifact.sha256?`; SHA-256 ${evidence.artifact.sha256}`:''}; user ${evidence.user.last}, ${evidence.user.first}; ${request.copies.length} cop${request.copies.length===1?'y':'ies'} kept in System\\SAAR In Progress\\${request.id}`,
  message:`The SAAR request for ${saarRequestLabel(next)} is closed. The completed SAAR is filed as ${filename}.`,
 };
}

/** The name the completed copy carries into Add User or the user's update, so the SAAR reader starts from the person's name. */
export function completedSaarHandoffName(request:SaarRequest):string{
 const part=(value:string)=>value.replace(/[^A-Za-z0-9-]+/g,' ').trim().replace(/\s+/g,'_').slice(0,40)||'X';
 return `${part(request.person.last)}_${part(request.person.first)}_SAAR.pdf`;
}
