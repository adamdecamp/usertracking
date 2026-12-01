import {canonicalArtifactKind} from './filename-utils.ts';

/**
 * R.A.P.T.O.R. accepts a User Agreement or an 8140 Cert Memo only when its PDF carries a completed digital
 * signature. The rule applies to new evidence: uploads, and files Sync checks that are not already recorded
 * for a user. Evidence recorded before the rule stays accepted.
 */
export const signatureRequiredKinds:readonly string[]=['User Agreement','8140 Cert Memo'];

export function requiresDigitalSignature(kind:string|undefined):boolean{
 return !!kind&&signatureRequiredKinds.includes(canonicalArtifactKind(kind));
}

export function unsignedEvidenceMessage(filename:string,kind:string){
 return `${filename} is not digitally signed. A ${canonicalArtifactKind(kind)} must carry a digital signature. Ask the user for a digitally signed copy.`;
}

const latin1=new TextDecoder('latin1');

/**
 * True when the raw PDF holds a completed signature dictionary: a numeric /ByteRange of two ranges with a gap
 * for the signature, and /Contents. An unfilled signature field has no /ByteRange, and a signature being
 * prepared has placeholder text instead of numbers. Encryption never covers these numbers, so this also works
 * for an encrypted PDF.
 */
export function rawPdfHasSignature(bytes:Uint8Array):boolean{
 const text=latin1.decode(bytes),byteRange=/\/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]/g;
 if(!text.includes('/Contents'))return false;
 for(const match of text.matchAll(byteRange)){
  const[first,firstLength,second,secondLength]=match.slice(1,5).map(Number);
  if(firstLength>0&&secondLength>0&&second>first+firstLength)return true;
 }
 return false;
}

type RecordedUser={artifacts:readonly {filename:string;path?:string}[]};
const nameKey=(filename:string)=>`name:${filename.replace(/^REWORK_/i,'').toUpperCase()}`;
const pathKey=(path:string)=>`path:${path.replaceAll('\\','/').toUpperCase()}`;

/** Filenames and paths of evidence already recorded for users. Sync does not apply the signature rule to them. */
export function recordedEvidenceKeys(users:readonly RecordedUser[]):ReadonlySet<string>{
 const keys=new Set<string>();
 for(const user of users)for(const artifact of user.artifacts){keys.add(nameKey(artifact.filename));if(artifact.path)keys.add(pathKey(artifact.path))}
 return keys;
}

export function isRecordedEvidence(keys:ReadonlySet<string>,filename:string,path:string){
 return keys.has(nameKey(filename))||(!!path&&keys.has(pathKey(path)));
}
