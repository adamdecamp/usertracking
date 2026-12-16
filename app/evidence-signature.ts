import {artifactKindFromFilename, canonicalArtifactKind} from './filename-utils.ts';
import {withoutReworkMarker} from './rework-marker.ts';

/**
 * R.A.P.T.O.R. accepts a User Agreement or an 8140 Cert Memo only when its PDF carries a completed digital
 * signature. The rule applies to new evidence: uploads, and files Sync checks that are not already recorded
 * for a user. Evidence recorded before the rule stays accepted.
 */
export const signatureRequiredKinds: readonly string[] = ['User Agreement', '8140 Cert Memo'];

export function requiresDigitalSignature(kind: string | undefined): boolean {
  return !!kind && signatureRequiredKinds.includes(canonicalArtifactKind(kind));
}

export function unsignedEvidenceMessage(filename: string, kind: string) {
  return `${filename} is not digitally signed. A ${canonicalArtifactKind(kind)} must carry a digital signature. Ask the user for a digitally signed copy.`;
}

const latin1 = new TextDecoder('latin1');

/**
 * True when the raw PDF holds a completed signature: a numeric /ByteRange whose two ranges describe this file.
 * The first range starts at the beginning, both lie inside the file, and the gap between them is exactly the
 * hex /Contents string, `<` to `>`. An unfilled signature field has no /ByteRange, a signature being prepared has
 * placeholder text instead of numbers, and ranges copied as text from another file do not frame a hex string
 * here. Encryption never covers these numbers or that string, so this also works for an encrypted PDF.
 */
export function rawPdfHasSignature(bytes: Uint8Array): boolean {
  const text = latin1.decode(bytes),
    byteRange = /\/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]/g;
  for (const match of text.matchAll(byteRange)) {
    // All four groups always take part in a match.
    const [, firstText, firstLengthText, secondText, secondLengthText] = match;
    if (
      firstText === undefined ||
      firstLengthText === undefined ||
      secondText === undefined ||
      secondLengthText === undefined
    )
      continue;
    const first = Number(firstText),
      firstLength = Number(firstLengthText),
      second = Number(secondText),
      secondLength = Number(secondLengthText);
    if (
      first !== 0 ||
      firstLength <= 0 ||
      secondLength <= 0 ||
      second < firstLength + 2 ||
      second + secondLength > bytes.length
    )
      continue;
    if (/^<[0-9A-Fa-f\s]*>$/.test(text.slice(firstLength, second))) return true;
  }
  return false;
}

type RecordedUser = {systemId: string; artifacts: readonly {filename: string; path?: string | undefined}[]};
// Sync reads a marked file under its unmarked name, so the key drops every REWORK marker the same way.
const nameKey = (systemId: string, filename: string) =>
  `${systemId}|name:${withoutReworkMarker(filename).toUpperCase()}`;
const pathKey = (systemId: string, path: string) => `${systemId}|path:${path.replaceAll('\\', '/').toUpperCase()}`;

/**
 * Filenames and paths of evidence already recorded for users, per information system. Sync does not apply the
 * signature rule to them. A file is matched only within its own system, so evidence recorded in one system never
 * excuses a new file with the same name in another.
 */
export function recordedEvidenceKeys(users: readonly RecordedUser[]): ReadonlySet<string> {
  const keys = new Set<string>();
  for (const user of users)
    for (const artifact of user.artifacts) {
      keys.add(nameKey(user.systemId, artifact.filename));
      if (artifact.path) keys.add(pathKey(user.systemId, artifact.path));
    }
  return keys;
}

export function isRecordedEvidence(keys: ReadonlySet<string>, systemId: string, filename: string, path: string) {
  return keys.has(nameKey(systemId, filename)) || (!!path && keys.has(pathKey(systemId, path)));
}

/**
 * True when Sync must check this file's signature even though the launcher reports it unchanged. The launcher's
 * index records only its own checks, so a file this page refused for a missing signature is listed as accepted
 * and unchanged on the next Sync. Re-checking every unrecorded file of a signed type keeps it refused until a
 * signed copy replaces it; once recorded, the file is skipped again.
 */
export function signatureCheckDue(keys: ReadonlySet<string>, systemId: string, filename: string, path: string) {
  return (
    requiresDigitalSignature(artifactKindFromFilename(withoutReworkMarker(filename))) &&
    !isRecordedEvidence(keys, systemId, filename, path)
  );
}
