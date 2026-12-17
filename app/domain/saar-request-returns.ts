import {openSaarRequestFor, type SaarRequest, type SaarRequestPerson} from './saar-requests.ts';

/**
 * Recognizes a file that belongs to an open SAAR request, so Sync never offers RAPTOR's own SAAR attachment for REWORK.
 * The copy name is rebuilt for each open request and compared, never parsed, because names with spaces, parentheses
 * or 40-character cuts do not split back into their parts. The same rules are kept as shared test vectors
 * (tests/fixtures/saar/copy-name-vectors.json) for the launcher.
 */

/** One part of a copy attachment name: symbols other than ( ) and - become spaces, spaces become _, 40 characters at most. */
export function saarCopyNamePart(value: string): string {
  return (
    value
      .replace(/[^A-Za-z0-9 ()-]+/g, ' ')
      .replace(/\s+/g, ' ')
      .trim()
      .replace(/ /g, '_')
      .slice(0, 40) || 'X'
  );
}

/** "Last_First_(ORG)_SAAR_copy_": the start of every copy attachment name for this person. */
export function saarCopyNamePrefix(person: Pick<SaarRequestPerson, 'last' | 'first' | 'organization'>): string {
  return `${saarCopyNamePart(person.last)}_${saarCopyNamePart(person.first)}_(${saarCopyNamePart(person.organization)})_SAAR_copy_`;
}

/**
 * What follows the prefix: the two-digit copy number, then optionally a second-copy suffix ("_2" from a batch draft, or
 * "(1)" / " (1)" when Outlook or Windows saves the file twice), then optionally a request token "_R…", then .pdf.
 * Nothing may follow the request token. Digits are ASCII only ([0-9], not \d), so the launcher's .NET rebuild, where \d
 * also matches other scripts' digits, follows the same rule.
 */
const copySuffix = /^[0-9]{2}(?:_[0-9]{1,3}| ?\([0-9]{1,3}\))?(?:_R[A-Za-z0-9]{1,16})?\.pdf$/i;
/** A second-copy suffix on any other name, such as a blank form saved twice. */
const savedTwice = /(?:_[0-9]{1,3}| ?\([0-9]{1,3}\))(\.pdf)$/i;
const reworkPrefix = /^(?:REWORK[_ -])+/i;

const basename = (value: string) => value.replaceAll('\\', '/').split('/').pop() ?? '';
const lower = (value: string) => value.trim().toLowerCase();

/** The file name without its folder or any leading REWORK_ marker. */
function bareName(filename: string) {
  return basename(filename).trim().replace(reworkPrefix, '');
}

/** True when the name is one of RAPTOR's copy attachment names for this request. */
export function matchesSaarCopyName(filename: string, request: SaarRequest): boolean {
  const name = bareName(filename),
    prefix = saarCopyNamePrefix(request.person);
  return (
    name.length > prefix.length &&
    name.slice(0, prefix.length).toLowerCase() === prefix.toLowerCase() &&
    copySuffix.test(name.slice(prefix.length))
  );
}

/** True when the name is one of the blank DD 2875 file names, also when saved twice or marked REWORK_. */
export function matchesSaarTemplateName(filename: string, templateNames: readonly string[]): boolean {
  const name = lower(bareName(filename)),
    unsuffixed = name.replace(savedTwice, '$1');
  return templateNames.some(template => {
    const blank = lower(basename(template));
    return !!blank && (blank === name || blank === unsuffixed);
  });
}

/** What Sync already learned about the file while it held its bytes; nothing here is read for the match. */
export type SaarReturnEvidence = {
  /** SHA-256 of the PDF, when this Sync's content check hashed it. */
  pdfSha256?: string | undefined;
  /** True when the fillable form's fields were read, and `email` is then the form's Official Email, if it has one. */
  formRead?: boolean | undefined;
  email?: string | undefined;
  /** True when the file could not be read: encrypted, damaged, or refused by the content check. */
  unreadable?: boolean | undefined;
};

/**
 * - `hash`: the bytes equal a copy already stored on the request.
 * - `copy-name`: RAPTOR's copy attachment name for the request.
 * - `blank-form`: the blank DD 2875's own file name (the first draft of a request started by hand), with a form email
 *   that belongs to the request.
 */
export type SaarReturnHow = 'hash' | 'copy-name' | 'blank-form';
/**
 * How the form's email compares with the request; `stored-copy` when the bytes are already on the request. A form that
 * was read but has no Official Email, or another person's, is not a match, so it never appears here.
 */
export type SaarReturnForm = 'stored-copy' | 'email-matches' | 'not-read' | 'unreadable';
export type SaarReturnMatch = {
  /** More than one id means the file matches several requests; it still belongs to SAAR Requests, not REWORK. */
  requestIds: string[];
  how: SaarReturnHow;
  form: SaarReturnForm;
  /**
   * True only when the file can safely be added to its one request: the bytes are already a copy on it, or the form's
   * email is present, equals the request's, and that email's open request is this one.
   */
  addable: boolean;
};

/** The form result for a copy-name match, or undefined when a read form's email is missing or belongs elsewhere. */
function formCheck(
  requests: readonly SaarRequest[],
  ids: readonly string[],
  evidence: SaarReturnEvidence
): SaarReturnForm | undefined {
  if (evidence.unreadable) return 'unreadable';
  if (!evidence.formRead) return 'not-read';
  const email = lower(evidence.email ?? '');
  if (!email) return;
  const owner = openSaarRequestFor(requests, email);
  return owner && ids.includes(owner.id) ? 'email-matches' : undefined;
}

/**
 * The open request(s) a file belongs to, or undefined. Only open requests count, so a copy name of a closed or
 * cancelled request is handled as any other file. `templateNames` are the blank DD 2875 file names this computer
 * already holds; when none are held, the blank-form match is skipped.
 */
export function saarRequestReturnMatch(
  filename: string,
  requests: readonly SaarRequest[],
  templateNames: readonly string[] = [],
  evidence: SaarReturnEvidence = {}
): SaarReturnMatch | undefined {
  const open = requests.filter(request => request.status === 'open');
  if (!open.length) return;
  const sha = lower(evidence.pdfSha256 ?? '');
  if (sha) {
    const ids = open.filter(request => request.copies.some(copy => copy.sha256 === sha)).map(request => request.id);
    if (ids.length) return {requestIds: ids, how: 'hash', form: 'stored-copy', addable: ids.length === 1};
  }
  const named = open.filter(request => matchesSaarCopyName(filename, request)).map(request => request.id);
  if (named.length) {
    // A readable form with no email, or another person's, is a mis-filled SAAR under a copy name: it stays REWORK.
    const form = formCheck(open, named, evidence);
    if (!form) return;
    return {requestIds: named, how: 'copy-name', form, addable: named.length === 1 && form === 'email-matches'};
  }
  if (!matchesSaarTemplateName(filename, templateNames)) return;
  const email = lower(evidence.email ?? '');
  if (evidence.unreadable || !evidence.formRead || !email) return;
  const owner = openSaarRequestFor(open, email);
  if (!owner) return;
  return {requestIds: [owner.id], how: 'blank-form', form: 'email-matches', addable: true};
}
