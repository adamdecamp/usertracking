import {
  newPendingEvidenceMove,
  updatePendingEvidenceQueue,
  withPendingMoves,
  type PendingEvidenceMove,
  type PendingEvidenceMoveWork
} from '../domain/pending-evidence-moves.ts';
import {createSaarRequest, saarRequestLabel, type NewSaarRequest, type SaarRequest} from '../domain/saar-requests.ts';
import type {ChangeRecord, SystemRecord, UserRecord} from '../domain/tracker-models.ts';
import {disableUserPatch, inProgressAccountStatus, isInProgressUser} from '../domain/user-account-status.ts';
import {existingOrganizationName} from '../organization-name.ts';
import {normalizePrivilegedTypes} from '../privileged-type-utils.ts';
import {clearComplianceNotificationHistory} from '../workflow-utils.ts';
import {recordComplianceHistory} from './compliance-trend.ts';
import {identityOrganizationKey} from './user-identity-duplicate.ts';
import {formatDeleteUserCompletionAudit} from './user-deletion-service.ts';

/**
 * Manifest v14 lifecycle of an In Progress user: the record is created (or an existing record with no Official Email
 * is linked) in the same save that starts its SAAR request, Close Out makes it Active, and cancelling the request
 * removes it, keeps it as Disabled, deletes it, or starts a new request for it. A record that existed before the request
 * ("Use This Record") is never removed, disabled or deleted by a cancel: it returns to Active. Every change is a local
 * save; file moves wait for Session Commit like any other user change.
 */

/** A change to the user records saved together with a SAAR request change, applied to the latest records. */
export type SaarUserPatch = {
  /** A new In Progress record, saved with the request that names it. */
  create?: UserRecord | undefined;
  /** A change to one record. It is applied to the records as they stand at save time, so nothing saved meanwhile is lost. */
  update?: {userId: string; apply: (user: UserRecord) => UserRecord} | undefined;
  /** A record removed with the change. */
  remove?: string | undefined;
  /** File moves queued for Session Commit with the change. */
  moves?: PendingEvidenceMove[] | undefined;
  /** Waiting moves of the opposite kind dropped with the change, as a status change drops them. */
  cancel?: {userId: string; work: PendingEvidenceMoveWork}[] | undefined;
  /** An audit line that must be recorded before anything is saved (a user deletion). */
  auditBefore?: string | undefined;
  /** An audit line recorded after the request's own line. */
  auditAfter?: string | undefined;
};

/** Why the patch cannot be applied to these records, or undefined when it can. */
export function saarUserPatchProblem(users: readonly UserRecord[], patch: SaarUserPatch): string | undefined {
  const has = (id: string) => users.some(user => user.id === id);
  if (patch.create && has(patch.create.id)) return 'A user record with the same id already exists. Try again.';
  const target = patch.update?.userId ?? patch.remove;
  if (target !== undefined && !has(target))
    return 'The user record for this SAAR request is no longer in this system. Reload the system and try again.';
  return undefined;
}

/** The records with the patch applied. A record already removed or already created is not touched twice. */
export function applySaarUserPatch(users: readonly UserRecord[], patch: SaarUserPatch): UserRecord[] {
  const update = patch.update;
  const next = users
    .filter(user => user.id !== patch.remove && user.id !== patch.create?.id)
    .map(user => (update && user.id === update.userId ? update.apply(user) : user));
  if (patch.create) next.push(patch.create);
  return next;
}

const personName = (user: Pick<UserRecord, 'last' | 'first' | 'organization'>) =>
  `${user.last}, ${user.first} (${user.organization})`;
const firstLast = (person: {first: string; last: string}) => `${person.first} ${person.last}`;
const lower = (value: string) => value.trim().toLowerCase();

const disabledRefusal = (user: UserRecord) =>
  `${personName(user)} has a Disabled user record in this system. A SAAR request cannot start for a Disabled user yet: open that user record and choose Re-enable User, or check the name, organization and email.`;
const inProgressRefusal = (user: UserRecord) =>
  `${personName(user)} already has an In Progress user record from an open SAAR request. Continue that request instead of starting another.`;

/** Who a new SAAR request is for: an existing Active user, an Active record with no Official Email to link, or a new person. */
export type SaarStartIdentity =
  {kind: 'existing'; user: UserRecord} | {kind: 'adopt'; user: UserRecord} | {kind: 'new'};

/**
 * The identity check every Start path runs before anything is stored. An Active user with the request's Official Email
 * (or the one chosen as its User Record) takes the request. An Active record with the same name and organization and no
 * Official Email is offered as "Use this record". A Disabled or In Progress match, or an Active record with the same
 * name and organization and another email, is refused, so Sync never sees two records for one person.
 */
export function saarStartIdentity(
  input: Pick<NewSaarRequest, 'userId' | 'person'>,
  users: readonly UserRecord[],
  systemId: string
): SaarStartIdentity {
  const inSystem = users.filter(user => user.systemId === systemId);
  if (input.userId) {
    const chosen = inSystem.find(user => user.id === input.userId);
    if (!chosen)
      throw new Error('The chosen user record is no longer in this system. Choose it under User Record again.');
    if (chosen.disabled) throw new Error(disabledRefusal(chosen));
    if (isInProgressUser(chosen)) throw new Error(inProgressRefusal(chosen));
    return {kind: 'existing', user: chosen};
  }
  const email = lower(input.person.email),
    byEmail = email ? inSystem.filter(user => lower(user.email) === email) : [];
  const disabledByEmail = byEmail.find(user => user.disabled),
    inProgressByEmail = byEmail.find(isInProgressUser);
  if (disabledByEmail) throw new Error(disabledRefusal(disabledByEmail));
  if (inProgressByEmail) throw new Error(inProgressRefusal(inProgressByEmail));
  if (byEmail.length > 1)
    throw new Error(`More than one user record has the Official Email ${email}. Choose the user under User Record.`);
  if (byEmail[0]) return {kind: 'existing', user: byEmail[0]};
  const key = identityOrganizationKey(input.person.last, input.person.first, input.person.organization),
    byIdentity = inSystem.filter(user => identityOrganizationKey(user.last, user.first, user.organization) === key);
  const disabled = byIdentity.find(user => user.disabled),
    inProgress = byIdentity.find(isInProgressUser);
  if (disabled) throw new Error(disabledRefusal(disabled));
  if (inProgress) throw new Error(inProgressRefusal(inProgress));
  const blank = byIdentity.filter(user => !user.email.trim());
  if (byIdentity.length === 1 && blank[0]) return {kind: 'adopt', user: blank[0]};
  const other = byIdentity[0];
  if (other)
    throw new Error(
      `${personName(other)} already has an Active user record${other.email.trim() ? ` with the Official Email ${other.email.trim()}` : ''}. Choose that user under User Record, or check the name, organization and email.`
    );
  return {kind: 'new'};
}

const change = (
  user: Pick<UserRecord, 'roles'>,
  at: {now: string; actor: string},
  action: string,
  description: string,
  files: string[] = []
): ChangeRecord => ({
  timestamp: at.now,
  actor: at.actor,
  action,
  description,
  rolesBefore: [...user.roles],
  rolesAfter: [...user.roles],
  files
});

/** The In Progress record a new person's request creates, with the person and access the request asks for. */
export function inProgressUserFor(
  request: SaarRequest,
  systemId: string,
  context: {id: string; now: string; actor: string}
): UserRecord {
  const roles = [request.accountType],
    user: UserRecord = {
      id: context.id,
      systemId,
      organization: request.person.organization,
      affiliatedOrganizations: [],
      last: request.person.last,
      first: request.person.first,
      middle: request.person.middle,
      email: request.person.email,
      disabled: false,
      roles,
      privilegedUsernames: [],
      privilegedTypes: request.accountType === 'Privileged' ? normalizePrivilegedTypes(request.privilegedTypes) : [],
      artifacts: [],
      accountStatus: inProgressAccountStatus
    };
  return {
    ...user,
    changes: [
      change(
        user,
        context,
        createdAction,
        'Created when the SAAR request started; the account is being created through that request.'
      )
    ]
  };
}

const createdAction = 'In Progress user created',
  linkedAction = 'In Progress user linked';

/**
 * True when the record was an existing one linked through "Use This Record" rather than created by the request: its
 * latest In Progress entry is the link, not the creation.
 */
export function isAdoptedInProgressUser(user: Pick<UserRecord, 'changes'>): boolean {
  const changes = user.changes ?? [];
  for (let index = changes.length - 1; index >= 0; index--) {
    const action = changes[index]?.action;
    if (action === linkedAction) return true;
    if (action === createdAction) return false;
  }
  return false;
}

/** The request linked to its user, the user change saved with it, and the words the audit line and message add. */
export type LinkedSaarStart = {request: SaarRequest; patch?: SaarUserPatch | undefined; audit: string; message: string};

/**
 * Links a request that is being started to its user. An existing user only gets the link. A new person gets an In
 * Progress record, with the organization spelled as the existing folder spells it. "Use this record" gives an Active
 * record with no Official Email the request's email and makes it In Progress.
 */
export function linkStartedSaarRequest(
  request: SaarRequest,
  identity: SaarStartIdentity,
  users: readonly UserRecord[],
  systemId: string,
  context: {userId: string; now: string; actor: string}
): LinkedSaarStart {
  if (identity.kind === 'existing') return {request: {...request, userId: identity.user.id}, audit: '', message: ''};
  if (identity.kind === 'adopt') {
    const linked = {...request, userId: identity.user.id};
    return {
      request: linked,
      patch: {
        update: {
          userId: identity.user.id,
          apply: user => ({
            ...user,
            email: request.person.email,
            accountStatus: inProgressAccountStatus,
            changes: [
              ...(user.changes ?? []),
              change(
                user,
                context,
                linkedAction,
                `Linked to the SAAR request for ${saarRequestLabel(request)}; Official Email set to ${request.person.email}. The account is being created through that request.`
              )
            ]
          })
        }
      },
      audit: '; new person; In Progress user linked to the existing record with no Official Email',
      message: ` ${firstLast(identity.user)}'s existing user record is now In Progress.`
    };
  }
  const organization = existingOrganizationName(
      request.person.organization,
      users.filter(user => user.systemId === systemId).map(user => user.organization)
    ),
    spelled = {...request, person: {...request.person, organization}},
    user = inProgressUserFor(spelled, systemId, {id: context.userId, now: context.now, actor: context.actor});
  return {
    request: {...spelled, userId: user.id},
    patch: {create: user},
    audit: '; new person; In Progress user created',
    message: ` ${firstLast(user)} was added as an In Progress user.`
  };
}

/**
 * The one-time action for an open request started before In Progress users existed, when no user record resolves:
 * "Create In Progress User", "Use This Record", or the reason neither is possible.
 */
export function saarRequestAdoption(
  request: SaarRequest,
  users: readonly UserRecord[],
  systemId: string
): {identity: SaarStartIdentity; label: string} | {problem: string} | undefined {
  if (request.status !== 'open' || request.userId) return undefined;
  try {
    const identity = saarStartIdentity({person: request.person}, users, systemId);
    if (identity.kind === 'existing') return undefined;
    return {identity, label: identity.kind === 'adopt' ? 'Use This Record' : 'Create In Progress User'};
  } catch (caught) {
    return {problem: caught instanceof Error ? caught.message : 'No user record can be linked.'};
  }
}

/** The record Active again, with its compliance history continued (or started) from today. */
function activeAgain(user: UserRecord, entry: ChangeRecord, now: string): UserRecord {
  const next: UserRecord = {...user, changes: [...(user.changes ?? []), entry]};
  delete next.accountStatus;
  return recordComplianceHistory([next], new Set([next.systemId]), new Date(now))[0] ?? next;
}

/**
 * Close Out's user change: an In Progress record becomes Active, with a change entry, and its compliance history
 * starts now (or, for a record that existed before the request, continues). Any other record is returned unchanged.
 */
export function endInProgress(user: UserRecord, context: {now: string; actor: string; filename: string}): UserRecord {
  if (!isInProgressUser(user)) return user;
  const adopted = isAdoptedInProgressUser(user);
  return activeAgain(
    user,
    change(
      user,
      context,
      adopted ? 'SAAR request closed' : 'Account created (SAAR request closed)',
      adopted
        ? `SAAR request closed; the completed SAAR is filed as ${context.filename}. The record, which existed before the request, is Active again.`
        : `SAAR request closed; the completed SAAR is filed as ${context.filename}. The account is Active.`,
      [context.filename]
    ),
    context.now
  );
}

/** The In Progress user a request's cancel acts on, how many documents it holds, and whether it existed before. */
export type SaarCancelTarget = {user: UserRecord; documents: number; adopted: boolean};

/** The In Progress user a request's cancel has to decide about, and how many documents the record holds. */
export function saarCancelUser(
  request: SaarRequest,
  users: readonly UserRecord[],
  systemId: string
): SaarCancelTarget | undefined {
  const user = request.userId
    ? users.find(item => item.id === request.userId && item.systemId === systemId)
    : undefined;
  return user && isInProgressUser(user)
    ? {user, documents: user.artifacts.length, adopted: isAdoptedInProgressUser(user)}
    : undefined;
}

/** What happens to an In Progress record that holds documents when its request is cancelled. */
export type SaarCancelChoice = 'disable' | 'delete' | 'restart';

export type SaarCancelUserResult = {
  /** The requests to save: the cancelled one, plus the new one for "restart". */
  requests: SaarRequest[];
  patch?: SaarUserPatch | undefined;
  audit: string;
  message: string;
};

const documents = (count: number) => `${count} document${count === 1 ? '' : 's'}`;

/**
 * The user side of a cancel. A record that existed before the request returns to Active, with the blank Official Email
 * it had before the link. A record the request created is removed when it holds no documents. Otherwise the operator's
 * choice: Keep as Disabled goes through the disable path (Disabled, dated change entry, files queued for the
 * organization Archive at the next Commit); Delete removes the record the way Delete User does; Keep and start a new
 * request leaves the record In Progress for a new request with the same person and access.
 */
export function cancelSaarRequestUser(
  requests: readonly SaarRequest[],
  cancelled: SaarRequest,
  target: SaarCancelTarget,
  choice: SaarCancelChoice,
  context: {now: string; actor: string; newRequestId: string}
): SaarCancelUserResult {
  const list = requests.map(item => (item.id === cancelled.id ? cancelled : item)),
    user = target.user,
    name = firstLast(user),
    reason = `SAAR request cancelled: ${cancelled.endReason ?? ''}`.trim();
  if (target.adopted) {
    const linkedEmail = lower(cancelled.person.email);
    return {
      requests: list,
      patch: {
        update: {
          userId: user.id,
          apply: current => {
            const cleared = !!linkedEmail && lower(current.email) === linkedEmail;
            return activeAgain(
              {...current, email: cleared ? '' : current.email},
              change(
                current,
                context,
                'Returned to Active',
                `${reason}; the record existed before the request, so it is Active again${cleared ? ' and its Official Email is blank again, as before the request' : ''}.`
              ),
              context.now
            );
          }
        }
      },
      audit: '; the user record existed before the request and is Active again',
      message: ` ${name}'s user record existed before the request and is Active again.`
    };
  }
  if (!target.documents)
    return {
      requests: list,
      patch: {remove: user.id},
      audit: '; In Progress user record removed (it held no documents)',
      message: ' The In Progress user record held no documents and was removed.'
    };
  if (choice === 'restart') {
    const next = createSaarRequest(
      {
        userId: user.id,
        person: cancelled.person,
        accountType: cancelled.accountType,
        privilegedTypes: cancelled.privilegedTypes,
        justification: cancelled.justification,
        delegatedTo: cancelled.delegatedTo
      },
      {id: context.newRequestId, now: context.now, actor: context.actor}
    );
    return {
      requests: [...list, next],
      audit: `; In Progress user kept; a new SAAR request was started for it, waiting on the requester`,
      message: ` A new request is started for ${name}'s In Progress user record. It waits on the requester's signature.`
    };
  }
  if (choice === 'disable')
    return {
      requests: list,
      patch: {
        update: {
          userId: user.id,
          apply: current =>
            clearComplianceNotificationHistory({
              ...disableUserPatch(current),
              changes: [...(current.changes ?? []), change(current, context, 'Disable User', reason)]
            })
        },
        moves: [newPendingEvidenceMove('archive-user', user, context.actor, {}, context.now)],
        cancel: [{userId: user.id, work: 'restore-saar'}]
      },
      audit: `; In Progress user kept as Disabled; ${documents(target.documents)} queued for the organization Archive at the next Commit`,
      message: ` ${name}'s user record is kept as Disabled. Its ${documents(target.documents)} move to the organization Archive at the next Commit.`
    };
  return {
    requests: list,
    patch: {
      remove: user.id,
      moves: [deletedUserMove(user, context.actor, context.now)],
      auditBefore: `DELETE USER REQUEST: ${user.last}, ${user.first}; organization ${user.organization}; roles ${user.roles.join(', ') || 'none'}; justification ${reason}`,
      auditAfter: formatDeleteUserCompletionAudit({
        last: user.last,
        first: user.first,
        justification: reason,
        moved: [],
        missingErrors: [],
        queued: user.artifacts.length
      })
    },
    audit: `; In Progress user record deleted; ${documents(target.documents)} queued for the organization Archive at the next Commit`,
    message: ` ${name}'s user record is deleted. SAARs are kept permanently; its other documents move to the organization Archive at the next Commit.`
  };
}

/** The Session Commit move that archives a deleted user's files, with the record as it was. */
export function deletedUserMove(user: UserRecord, actor: string, now?: string): PendingEvidenceMove {
  return newPendingEvidenceMove(
    'archive-deleted-user',
    user,
    actor,
    {
      user: {
        id: user.id,
        last: user.last,
        first: user.first,
        organization: user.organization,
        disabled: user.disabled,
        artifacts: user.artifacts.map(({kind, filename, path, sha256}) => ({
          kind,
          filename,
          ...(path ? {path} : {}),
          ...(sha256 ? {sha256} : {})
        }))
      }
    },
    now
  );
}

/** Delete User refuses an In Progress record while its request is open; cancelling the request can delete it. */
export function inProgressDeleteRefusal(user: UserRecord, requests: readonly SaarRequest[]): string | undefined {
  if (!isInProgressUser(user) || !requests.some(item => item.status === 'open' && item.userId === user.id)) return;
  return `${user.last}, ${user.first} is In Progress: the account is still being created through an open SAAR request. To delete the record, cancel that request in SAAR Requests and choose Delete the user record.`;
}

/** Name, Middle Initial, Official Email and Organization stay as the open request has them while the user is In Progress. */
export const inProgressIdentityLocked =
  'Last Name, First Name, Middle Initial, Official Email, and Organization are locked while the account is In Progress, because the open SAAR request uses them. Affiliated Organization(s) can still be edited.';

/** The system and records with a SAAR request's user change applied, ready for one local save. */
export function withSaarUserPatch(
  system: SystemRecord,
  users: readonly UserRecord[],
  patch: SaarUserPatch | undefined
): {system: SystemRecord; users: UserRecord[]} {
  if (!patch) return {system, users: [...users]};
  const problem = saarUserPatchProblem(users, patch);
  if (problem) throw new Error(problem);
  return {
    system:
      patch.moves?.length || patch.cancel?.length
        ? withPendingMoves(
            system,
            updatePendingEvidenceQueue(system.pendingEvidenceMoves, patch.moves ?? [], patch.cancel)
          )
        : system,
    users: applySaarUserPatch(users, patch)
  };
}
