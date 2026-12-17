import {sha256Bytes} from '../backup-utils.ts';
import {matchesSaarCopyName, saarRequestReturnMatch} from '../domain/saar-request-returns.ts';
import {
  openSaarRequestFor,
  saarCopyByteLimit,
  type SaarRequest,
  type SaarRequestPerson
} from '../domain/saar-requests.ts';
import {nextSaarStage, saarStageLabels, signedSaarStages, type SaarStageKey} from '../domain/saar-stages.ts';
import type {SaarTemplateSet} from '../domain/saar-templates.ts';
import type {UserRecord} from '../domain/tracker-models.ts';
import {inspectEvidenceBytes} from '../evidence-validation.ts';
import {disabledSaarFilename} from '../filename-utils.ts';
import {readSaarFormFields, readSaarSignatureFields} from '../saar-form-utils.ts';
import {receivedSaarFromForm} from './saar-received.ts';
import {newerSaarCopy, readSaarCopyForm, SaarFormMismatchError, type ReturnedSaarCopy} from './saar-routing.ts';

/**
 * Recognizes one SAAR waiting in an organization's local "New SAARs" folder and names the one next step for it. Pure:
 * it reads only the bytes it is given and the records passed in, never the launcher or the share. The first class
 * that matches wins:
 *  1. already stored (the PDF's hash is a copy on any request, or the PDF inside a SAAR filed on a user);
 *  2. a returned copy for one open request (2a older than its latest copy; 2b several requests, or the email differs);
 *  3. a fully signed SAAR with no open request;
 *  4. a disable SAAR;
 *  5. a new request;
 *  6. a file RAPTOR cannot read, with the reason.
 * A disable SAAR is usually signed in every request stage too, so it is checked before the fully signed class;
 * otherwise class 4 could never be reached.
 */

export type NewSaarButtonId =
  | 'clear-from-folder'
  | 'add-to-request'
  | 'choose-request'
  | 'file-on-user-record'
  | 'add-user-with-saar'
  | 'disable-user'
  | 'start-request'
  | 'open-pdf'
  | 'move-to-organization-folder';
export type NewSaarButton = {id: NewSaarButtonId; label: string};

export type NewSaarClass = '1' | '2' | '2a' | '2b' | '3' | '4' | '5' | '6';
export type NewSaarUnreadableReason =
  | 'not-pdf'
  | 'too-large'
  | 'encrypted'
  | 'flattened'
  | 'unknown-form'
  | 'ambiguous-form'
  | 'no-templates'
  | 'no-email'
  | 'damaged';

export type NewSaarClassification = {
  class: NewSaarClass;
  /** The one sentence the operator reads for this file. */
  text: string;
  primary: NewSaarButton;
  secondary: NewSaarButton[];
  /** SHA-256 of the file's bytes. */
  sha256: string;
  /** The form's organization when RAPTOR knows it, else the folder's. Empty only for a file that cannot be read. */
  organization: string;
  /** The organization the form names when RAPTOR does not know it. */
  formOrganization?: string;
  /** The request this file belongs to (classes 1, 2 and 2a). */
  requestId?: string;
  /** Every open request a class 2b file could belong to. */
  requestIds?: string[];
  /** The active user this file is for (classes 1, 3, 4 and 5), or the user it is filed on. */
  userId?: string;
  /** What the form says about the person, for Start Request and Add User. */
  person?: SaarRequestPerson;
  signedStages: SaarStageKey[];
  next?: SaarStageKey | 'complete';
  /** The form as read, so the chosen action stores and applies it without reading the PDF again. */
  read?: ReturnedSaarCopy;
  /** Why a class 6 file cannot be read. */
  reason?: NewSaarUnreadableReason;
};

export type NewSaarFile = {
  filename: string;
  bytes: Uint8Array;
  /** The organization whose New SAARs folder holds the file. */
  folderOrganization: string;
};

/** A SAAR filed on a user, with the hash of the PDF inside it (the local receipt's pdfSha256). */
export type FiledSaarPdf = {pdfSha256: string; userId: string; filename: string};

export type NewSaarContext = {
  requests: readonly SaarRequest[];
  users: readonly UserRecord[];
  systemId: string;
  organizations: readonly string[];
  templates: SaarTemplateSet;
  /** Blank DD 2875 file names this computer already holds, for the REWORK matcher's blank-form rule. */
  templateNames?: readonly string[];
  filedSaars?: readonly FiledSaarPdf[];
};

const clear: NewSaarButton = {id: 'clear-from-folder', label: 'Clear from folder'},
  openPdf: NewSaarButton = {id: 'open-pdf', label: 'Open PDF'},
  moveToOrganization: NewSaarButton = {id: 'move-to-organization-folder', label: 'Move to organization folder'};

const lower = (value: string) => value.trim().toLowerCase();
const listName = (person: {last: string; first: string}) => `${person.last}, ${person.first}`;
const copyNumber = (filename: string) => filename.replace(/\.pdf$/i, '');
const stageList = (stages: readonly SaarStageKey[]) => stages.map(stage => saarStageLabels[stage]).join(', ');

/** "Signed by: Requester, Supervisor / Sponsor. Next: ISSO / ISSM / IAO." or, once Part IV is signed, "… Account created." */
function signedText(signed: readonly SaarStageKey[], next: SaarStageKey | 'complete') {
  const by = signed.length ? `Signed by: ${stageList(signed)}.` : 'Nothing is signed yet.';
  return next === 'complete' ? `${by} Account created.` : `${by} Next: ${saarStageLabels[next]}.`;
}

const unreadableText: Record<NewSaarUnreadableReason, string> = {
  'not-pdf': 'Not a PDF',
  'too-large': 'Larger than 25 MB, the most a SAAR copy may be',
  encrypted: 'Password-protected; ask for an unlocked copy',
  flattened: 'RAPTOR cannot read signatures; ask for the digitally signed fillable PDF',
  'unknown-form': 'Add its blank form in System Tools > DD 2875 Form',
  'ambiguous-form': 'Matches more than one DD 2875 template; RAPTOR will not guess',
  'no-templates': "Set up this system's DD 2875 form in System Tools > DD 2875 Form first",
  'no-email': 'No official email on the form',
  damaged: 'The PDF could not be opened'
};

function unreadable(
  reason: NewSaarUnreadableReason,
  sha256: string,
  extra: Partial<NewSaarClassification> = {}
): NewSaarClassification {
  return {
    class: '6',
    text: unreadableText[reason],
    primary: openPdf,
    secondary: [clear, moveToOrganization],
    sha256,
    organization: '',
    signedStages: [],
    reason,
    ...extra
  };
}

/** Why the form could not be read, from the error the read gave. */
async function readFailure(caught: unknown, bytes: Uint8Array, encryptedMarker: boolean) {
  const message = caught instanceof Error ? caught.message : '';
  if (encryptedMarker || /encrypt/i.test(message)) return 'encrypted' as const;
  if (caught instanceof SaarFormMismatchError) {
    const fields = await readSaarSignatureFields(bytes).catch(() => []);
    return fields.length ? ('unknown-form' as const) : ('flattened' as const);
  }
  if (/more than one DD 2875 template/i.test(message)) return 'ambiguous-form' as const;
  return 'damaged' as const;
}

/** The active users in this system with the official email; one only, never a guess between two. */
function activeUserFor(users: readonly UserRecord[], systemId: string, email: string) {
  const matches = users.filter(user => user.systemId === systemId && !user.disabled && lower(user.email) === email);
  return matches.length === 1 ? matches[0] : undefined;
}

/** Classifies one file in a New SAARs folder. */
export async function classifyNewSaar(file: NewSaarFile, context: NewSaarContext): Promise<NewSaarClassification> {
  const {bytes} = file,
    sha256 = await sha256Bytes(bytes);

  // 1. Already stored: the same PDF is a copy on a request, open or not, or the PDF inside a SAAR filed on a user.
  for (const request of context.requests) {
    const copy = request.copies.find(item => item.sha256 === sha256);
    if (copy)
      return {
        class: '1',
        text: `Already stored as copy ${copyNumber(copy.filename)} of ${listName(request.person)}'s request`,
        primary: clear,
        secondary: [openPdf],
        sha256,
        organization: request.person.organization,
        requestId: request.id,
        signedStages: copy.signedStages
      };
  }
  const filed = context.filedSaars?.find(item => lower(item.pdfSha256) === sha256),
    filedUser = filed && context.users.find(user => user.id === filed.userId && user.systemId === context.systemId);
  if (filed && filedUser)
    return {
      class: '1',
      text: `Already filed on ${listName(filedUser)}'s user record as ${filed.filename}`,
      primary: clear,
      secondary: [openPdf],
      sha256,
      organization: filedUser.organization,
      userId: filedUser.id,
      signedStages: []
    };

  // 6. Pre-checks, before the form is read.
  if (!/\.pdf$/i.test(file.filename) || !bytes.length) return unreadable('not-pdf', sha256);
  if (bytes.length > saarCopyByteLimit) return unreadable('too-large', sha256);
  let encryptedMarker: boolean;
  try {
    encryptedMarker = inspectEvidenceBytes(file.filename, bytes).encryptedPdf;
  } catch {
    return unreadable('not-pdf', sha256);
  }
  if (!context.templates.templates.length) return unreadable('no-templates', sha256);
  let formRead: Awaited<ReturnType<typeof readSaarCopyForm>>;
  try {
    formRead = await readSaarCopyForm(bytes, context.templates);
  } catch (caught) {
    return unreadable(await readFailure(caught, bytes, encryptedMarker), sha256);
  }
  const {copy, form} = formRead,
    open = context.requests.filter(request => request.status === 'open'),
    folderOrganization =
      context.organizations.find(item => lower(item) === lower(file.folderOrganization)) ??
      file.folderOrganization.trim(),
    stages = {
      signedStages: signedSaarStages(copy.map, copy.signedFieldNames, copy.formFieldOrder),
      next: nextSaarStage(copy.map, copy.signedFieldNames, copy.formFieldOrder)
    },
    choose = (text: '2b-several' | '2b-email', requestIds: string[]): NewSaarClassification => ({
      class: '2b',
      text: text === '2b-several' ? 'Matches more than one request' : 'Email differs from the request',
      primary: {id: 'choose-request', label: 'Choose Request…'},
      secondary: [openPdf, clear],
      sha256,
      organization: folderOrganization,
      requestIds,
      ...stages,
      read: copy
    });

  // 2. A returned copy for one open request: the REWORK matcher first (hash, copy name, blank-form name), then email.
  const match = saarRequestReturnMatch(file.filename, open, context.templateNames ?? [], {
    pdfSha256: sha256,
    formRead: !!form,
    email: copy.email
  });
  if (match && match.requestIds.length > 1) return choose('2b-several', match.requestIds);
  let request = match?.addable ? open.find(item => item.id === match.requestIds[0]) : undefined;
  if (!request && !match) {
    // A copy name of an open request whose form names another email is not that request's copy.
    const named = open.filter(item => matchesSaarCopyName(file.filename, item)).map(item => item.id);
    if (named.length > 1) return choose('2b-several', named);
    if (named.length === 1 && copy.email) return choose('2b-email', named);
    if (copy.email) request = openSaarRequestFor(open, copy.email);
  }
  if (!copy.email) return unreadable('no-email', sha256, {...stages, organization: folderOrganization, read: copy});
  const received = receivedSaarFromForm(formRead, context),
    organization = received.person.organization || folderOrganization,
    person: SaarRequestPerson = {...received.person, organization},
    known = {
      sha256,
      organization,
      ...(received.formOrganization ? {formOrganization: received.formOrganization} : {}),
      person,
      signedStages: received.signedStages,
      next: received.next,
      read: copy
    };
  if (request) {
    const newer = newerSaarCopy(request, copy);
    if (newer)
      return {
        ...known,
        class: '2a',
        text: `Older than copy ${copyNumber(newer.copy.filename)} (missing ${stageList(newer.missing)})`,
        primary: clear,
        secondary: [openPdf],
        requestId: request.id
      };
    return {
      ...known,
      class: '2',
      text: signedText(received.signedStages, received.next),
      primary: {id: 'add-to-request', label: `Add to ${request.person.first} ${request.person.last}'s request`},
      secondary: [openPdf, clear],
      requestId: request.id
    };
  }
  // 2b. The same person and organization as an open request, under another email.
  const samePerson = open.filter(
    item =>
      lower(item.person.last) === lower(person.last) &&
      lower(item.person.first) === lower(person.first) &&
      lower(item.person.organization) === lower(organization) &&
      lower(item.person.email) !== copy.email
  );
  if (person.last && person.first && samePerson.length)
    return {
      ...choose(
        '2b-email',
        samePerson.map(item => item.id)
      ),
      ...known
    };

  const user = activeUserFor(context.users, context.systemId, copy.email),
    userFields = user ? {userId: user.id} : {};
  // 4. A disable SAAR: the Part IV Disabled By signature (its printed label read only here), or the DISABLED name.
  const disabled =
    !!form?.disabledBySigned ||
    disabledSaarFilename(file.filename) ||
    !!(await readSaarFormFields(bytes, {partIvLabels: true}).catch(() => undefined))?.disabledBySigned;
  if (disabled)
    return user
      ? {
          ...known,
          ...userFields,
          class: '4',
          text: `Disable SAAR for ${listName(user)}`,
          primary: {id: 'disable-user', label: 'Disable User…'},
          secondary: [openPdf, clear]
        }
      : {
          ...known,
          class: '4',
          text: 'Disable SAAR; no active user matches this email',
          primary: openPdf,
          secondary: [clear]
        };
  // 3. Fully signed, Part IV Created By included, with no open request.
  if (received.next === 'complete')
    return user
      ? {
          ...known,
          ...userFields,
          class: '3',
          text: `Completed SAAR for ${listName(user)}`,
          primary: {id: 'file-on-user-record', label: 'File on User Record…'},
          secondary: [openPdf, clear]
        }
      : {
          ...known,
          class: '3',
          text: 'Completed SAAR, no user record yet',
          primary: {id: 'add-user-with-saar', label: 'Add User with this SAAR'},
          secondary: [openPdf, clear]
        };
  // 5. A new request. The account type is always asked when it starts; it cannot be read from the form.
  return {
    ...known,
    ...userFields,
    class: '5',
    text: `New request. ${signedText(received.signedStages, received.next)}${user ? ' This person already has an account; if this is a modification, file it on the user record.' : ''}`,
    primary: {id: 'start-request', label: 'Start Request'},
    secondary: user ? [{id: 'file-on-user-record', label: 'File on User Record…'}, openPdf, clear] : [openPdf, clear]
  };
}

/** The label for starting every class 5 file at once: "Start Request" for one, "Start 3 Requests" for several. */
export function startNewSaarRequestsLabel(classified: readonly NewSaarClassification[]): string {
  const count = classified.filter(item => item.class === '5').length;
  return count > 1 ? `Start ${count} Requests` : 'Start Request';
}
