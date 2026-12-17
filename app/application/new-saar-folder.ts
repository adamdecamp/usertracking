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
import {isInProgressUser} from '../domain/user-account-status.ts';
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
 *  2. a returned copy for one open request (2a older than a copy on it; 2b several requests, or the email differs);
 *  3. a fully signed SAAR with no open request;
 *  4. a disable SAAR;
 *  5. a new request;
 *  6. a file RAPTOR cannot read, with the reason.
 * A disable SAAR is usually signed in every request stage too, so it is detected before classes 2 and 3. One that
 * matches an open request is class 4 and offers no add: stored as the request's copy, it would complete the request and
 * set the person up instead of disabling them.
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
  /**
   * The form's organization when RAPTOR knows it, else the folder's: the organization RAPTOR knows that matches the
   * folder's name, else that name trimmed. A file that cannot be read always has the folder's.
   */
  organization: string;
  /** The organization the form names when RAPTOR does not know it. */
  formOrganization?: string;
  /** The request this file belongs to (classes 1, 2 and 2a). */
  requestId?: string;
  /** Every open request a class 2b file could belong to, or that a class 4 disable SAAR matches. */
  requestIds?: string[];
  /** The one active user with the form's email (classes 3, 4 and 5), or the user a class 1 file is filed on. */
  userId?: string;
  /** Every active user with the form's email when there is more than one (classes 3, 4 and 5); RAPTOR never picks. */
  userIds?: string[];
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
  organization: string,
  extra: Partial<NewSaarClassification> = {}
): NewSaarClassification {
  return {
    class: '6',
    text: unreadableText[reason],
    primary: openPdf,
    secondary: [clear, moveToOrganization],
    sha256,
    organization,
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

/**
 * Who the official email belongs to in this system: the one active user, several active users (never a guess between
 * them), records whose account is not created yet (In Progress) or disabled, or no one. An In Progress user is not an
 * account holder (isInProgressUser): its account is still being created through a SAAR request, so a SAAR is never
 * filed on it, used to disable it, or treated as a modification of its account from here.
 */
type UserMatch =
  {user: UserRecord} | {several: UserRecord[]} | {inProgress: UserRecord[]} | {disabled: UserRecord[]} | undefined;
function userMatchFor(users: readonly UserRecord[], systemId: string, email: string): UserMatch {
  const same = users.filter(user => user.systemId === systemId && lower(user.email) === email),
    active = same.filter(user => !user.disabled && !isInProgressUser(user)),
    [only] = active;
  if (only && active.length === 1) return {user: only};
  if (active.length > 1) return {several: active};
  if (same.some(isInProgressUser)) return {inProgress: same};
  return same.length ? {disabled: same} : undefined;
}

/** "the user record for Doe, Jane is disabled", or for several disabled records "every user record … is disabled". */
const disabledRecordText = (records: readonly UserRecord[]) => {
  const [only] = records;
  return only && records.length === 1
    ? `the user record for ${listName(only)} is disabled`
    : 'every user record with this email is disabled';
};
/** "the user record for Doe, Jane is In Progress", or with several records "every user record … is In Progress or disabled". */
const inProgressRecordText = (records: readonly UserRecord[]) => {
  const [only] = records;
  return only && records.length === 1
    ? `the user record for ${listName(only)} is In Progress`
    : 'every user record with this email is In Progress or disabled';
};
const severalActiveText = 'more than one active user has this email';
const fileOnUser: NewSaarButton = {id: 'file-on-user-record', label: 'File on User Record…'};

/** Classifies one file in a New SAARs folder. */
export async function classifyNewSaar(file: NewSaarFile, context: NewSaarContext): Promise<NewSaarClassification> {
  const {bytes} = file,
    sha256 = await sha256Bytes(bytes),
    folderOrganization =
      context.organizations.find(item => lower(item) === lower(file.folderOrganization)) ??
      file.folderOrganization.trim(),
    cannotRead = (reason: NewSaarUnreadableReason, extra: Partial<NewSaarClassification> = {}) =>
      unreadable(reason, sha256, folderOrganization, extra);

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
  if (!/\.pdf$/i.test(file.filename) || !bytes.length) return cannotRead('not-pdf');
  if (bytes.length > saarCopyByteLimit) return cannotRead('too-large');
  let encryptedMarker: boolean;
  try {
    encryptedMarker = inspectEvidenceBytes(file.filename, bytes).encryptedPdf;
  } catch {
    return cannotRead('not-pdf');
  }
  if (!context.templates.templates.length) return cannotRead('no-templates');
  let formRead: Awaited<ReturnType<typeof readSaarCopyForm>>;
  try {
    formRead = await readSaarCopyForm(bytes, context.templates);
  } catch (caught) {
    return cannotRead(await readFailure(caught, bytes, encryptedMarker));
  }
  const {copy, form} = formRead,
    open = context.requests.filter(request => request.status === 'open'),
    stages = {
      signedStages: signedSaarStages(copy.map, copy.signedFieldNames, copy.formFieldOrder),
      next: nextSaarStage(copy.map, copy.signedFieldNames, copy.formFieldOrder)
    },
    // 4. A disable SAAR: the Part IV Disabled By signature (its printed label read only here), or the DISABLED name.
    // Worked out before class 2, so a disable SAAR is never offered as an open request's copy.
    disabled =
      !!form?.disabledBySigned ||
      disabledSaarFilename(file.filename) ||
      !!(await readSaarFormFields(bytes, {partIvLabels: true}).catch(() => undefined))?.disabledBySigned,
    disableWithRequest = (requestIds: string[]): NewSaarClassification => ({
      class: '4',
      text: 'Disable SAAR; it matches an open SAAR request',
      primary: openPdf,
      secondary: [clear],
      sha256,
      organization: folderOrganization,
      requestIds,
      ...stages,
      read: copy
    }),
    choose = (text: '2b-several' | '2b-email', requestIds: string[]): NewSaarClassification =>
      disabled
        ? disableWithRequest(requestIds)
        : {
            class: '2b',
            text: text === '2b-several' ? 'Matches more than one request' : 'Email differs from the request',
            primary: {id: 'choose-request', label: 'Choose Request…'},
            secondary: [openPdf, clear],
            sha256,
            organization: folderOrganization,
            requestIds,
            ...stages,
            read: copy
          };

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
  if (!copy.email) return cannotRead('no-email', {...stages, read: copy});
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
    if (disabled) return {...disableWithRequest([request.id]), ...known};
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

  const users = userMatchFor(context.users, context.systemId, copy.email),
    user = users && 'user' in users ? users.user : undefined,
    several = users && 'several' in users ? {userIds: users.several.map(item => item.id)} : undefined,
    disabledRecords = users && 'disabled' in users ? users.disabled : undefined,
    inProgressRecords = users && 'inProgress' in users ? users.inProgress : undefined,
    // Why no account holder matches, when records with the email exist.
    notHolderText = inProgressRecords
      ? inProgressRecordText(inProgressRecords)
      : disabledRecords && disabledRecordText(disabledRecords),
    userFields = user ? {userId: user.id} : (several ?? {});
  // 4. A disable SAAR.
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
          ...userFields,
          class: '4',
          text: several
            ? `Disable SAAR; ${severalActiveText}`
            : notHolderText
              ? `Disable SAAR; ${notHolderText}`
              : 'Disable SAAR; no active user matches this email',
          primary: openPdf,
          secondary: [clear]
        };
  // 3. Fully signed, Part IV Created By included, with no open request.
  if (received.next === 'complete') {
    if (user)
      return {
        ...known,
        ...userFields,
        class: '3',
        text: `Completed SAAR for ${listName(user)}`,
        primary: fileOnUser,
        secondary: [openPdf, clear]
      };
    // Add User is offered only when no record has this email, so it never makes a second record for the person.
    if (several)
      return {
        ...known,
        ...userFields,
        class: '3',
        text: `Completed SAAR; ${severalActiveText}`,
        primary: openPdf,
        secondary: [fileOnUser, clear]
      };
    if (notHolderText)
      return {
        ...known,
        class: '3',
        text: `Completed SAAR; ${notHolderText}`,
        primary: openPdf,
        secondary: [clear]
      };
    return {
      ...known,
      class: '3',
      text: 'Completed SAAR, no user record yet',
      primary: {id: 'add-user-with-saar', label: 'Add User with this SAAR'},
      secondary: [openPdf, clear]
    };
  }
  // 5. A new request. The account type is always asked when it starts; it cannot be read from the form.
  const signed = signedText(received.signedStages, received.next);
  // Starting refuses a Disabled or In Progress record with this email, so Start Request is not offered then.
  if (notHolderText && !user && !several)
    return {
      ...known,
      class: '5',
      text: `New request. ${signed} ${notHolderText.replace(/^./, letter => letter.toUpperCase())}. ${
        inProgressRecords ? 'Continue the open request for that record instead.' : 'Re-enable the user first.'
      }`,
      primary: openPdf,
      secondary: [clear]
    };
  const note = user
    ? ' This person already has an account; if this is a modification, file it on the user record.'
    : several
      ? ' More than one active user has this email; if this is a modification, file it on the right user record.'
      : '';
  return {
    ...known,
    ...userFields,
    class: '5',
    text: `New request. ${signed}${note}`,
    primary: {id: 'start-request', label: 'Start Request'},
    secondary: user || several ? [fileOnUser, openPdf, clear] : [openPdf, clear]
  };
}

/** The label for starting every startable class 5 file at once: "Start Request" for one, "Start 3 Requests" for several. */
export function startNewSaarRequestsLabel(classified: readonly NewSaarClassification[]): string {
  const count = classified.filter(item => item.primary.id === 'start-request').length;
  return count > 1 ? `Start ${count} Requests` : 'Start Request';
}
