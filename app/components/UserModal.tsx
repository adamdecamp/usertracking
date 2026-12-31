'use client';

import {Fragment, useEffect, useRef, useState} from 'react';
import {RoleChecks} from './RoleChecks';
import {
  identityEditPending,
  identityEditPendingNotice,
  requirementProgress,
  submitLabel
} from '../application/user-record-actions';
import {userComplianceDetail, userIsOnlyUnderException} from '../application/user-compliance';
import {useLeaveWindow, useMarkSaved} from './AccessibleModal';
import {ExtractionProvenancePanel} from './ExtractionProvenancePanel';
import {EvidenceFilePicker, EvidenceSelectionNotes, selectEvidenceFile} from './EvidenceFilePicker';
import {TrainingCompletionEntry} from './TrainingCompletionEntry';
import {isDateRecordedKind, withTrainingCompletion} from '../domain/training-completions';
import {privilegedTypeTextFor, withAccessOf} from '../application/user-access-pending';
import {manualEvidenceTarget, parseDate, saarStoredLabelChange, type ManualEvidenceSource} from '../filename-utils';
import {requestConfirmation} from './ConfirmationCenter';
import {notify} from './NotificationCenter';
import {InputError} from '../input-error';
import {Status} from './TrackerViewParts';
import {formatAffiliatedOrganizations, parseAffiliatedOrganizations} from '../affiliated-organization-utils';
import {existingOrganizationName} from '../organization-name';
import {noticePolicyFor} from '../domain/organization-notice-policy';
import {
  accountStateLabel,
  disableUserPatch,
  inProgressAccountTitle,
  isInProgressUser
} from '../domain/user-account-status';
import {inProgressSaarWaitingOn} from '../application/in-progress-users';
import {inProgressIdentityLocked, isAdoptedInProgressUser} from '../application/saar-in-progress-lifecycle';
import {oneLineText as oneLine} from '../error-utils';
import {changeActionText, privilegedTypeChangeText} from '../application/user-information-edit';
import {
  exceptionFor,
  gapExceptionFor,
  isDueWithin30Days,
  needsElevatedRole,
  newestArtifactFor,
  requiredKinds,
  statusFor
} from '../user-status-utils';
import {notificationTemplateFor, type NotificationIssue} from '../notification-utils';
import {parsePrivilegedTypes, validPrivilegedType} from '../privileged-type-utils';
import {
  accessChangeOverrideAllowed,
  missingOfficialEmailUpdate,
  reactivationEvidenceRequirementSatisfied,
  updatedSaarRequirementSatisfied
} from '../user-update-utils';
import {
  clearComplianceNotificationHistory,
  committedRecordWithExceptions,
  isComplianceNotificationChange
} from '../workflow-utils';
import type {Artifact, ChangeRecord, ComplianceException, SystemRecord, UserRecord} from '../domain/tracker-models';
import {
  calendarDateIn,
  calendarDateLabel,
  calendarDateYearsLater,
  complianceTimeZoneFor,
  exceptionMaximumYears
} from '../compliance-time-zone';
import {UserOrganizationContacts} from './UserOrganizationContacts';
import {UserNextStepsPanel} from './UserNextSteps';
import {isOfflineSnapshotSystem} from '../application/offline-snapshot';
import {operatorProvenance} from '../application/extraction-provenance';
import {falseEmailHistoryNote} from '../application/change-history-notes';
import {IndividualEmailCc} from './IndividualEmailCc';
import {newPendingEvidenceMove, type PendingEvidenceMove} from '../domain/pending-evidence-moves';
import {appendAudit, currentActor, rootFor, trackerWindow} from '../storage-session';
import {refusalAfterStoring} from '../application/commit-save-guard';
import {storeEvidenceArtifact, validateManualEvidenceSelection} from '../evidence-storage';
import {baseKinds, showOperationalError, uid, validEmail} from '../page-helpers';
import {baseRequirementKinds} from '../user-requirements';
import {StatusLine} from './StatusLine';
import {readSaarFile} from '../application/saar-reader';
import {
  userRecordSaarDifferenceNote,
  userRecordSaarDifferences,
  userRecordSaarRefusal,
  userRecordSubmitSaarRefusal
} from '../application/user-record-saar';

export function UserModal({
  user,
  system,
  organizations,
  beforeStore,
  onSave,
  onSaved,
  onEditInfo,
  onDelete,
  onPreview,
  onPrepareNotification,
  onOpenSaarRequests,
  initialSaar,
  onInitialSaarUsed
}: {
  user: UserRecord;
  /** Opens the SAAR Requests window; offered in place of Disable User while the account is In Progress. */
  onOpenSaarRequests?: (() => void) | undefined;
  /** A completed SAAR handed over from SAAR Requests > File on User Record / Add User and File SAAR. */ initialSaar?:
    File | undefined;
  onInitialSaarUsed?: (() => void) | undefined;
  /** Called after Submit or Save User Information has stored the record, so the window closes on a finished update. */
  onSaved: () => void;
  system: SystemRecord;
  organizations: string[];
  /** Throws while a Commit runs, which would refuse the update: called before each document is stored. */
  beforeStore: () => void;
  onSave: (u: UserRecord, action: string, uploaded?: Artifact[], moves?: PendingEvidenceMove[]) => Promise<void>;
  onEditInfo: (
    user: UserRecord,
    input: Pick<UserRecord, 'last' | 'first' | 'middle' | 'email' | 'organization' | 'affiliatedOrganizations'>
  ) => Promise<UserRecord>;
  onDelete: (user: UserRecord, justification: string) => Promise<void>;
  onPreview: (user: UserRecord, artifact: Artifact) => void;
  onPrepareNotification: (
    user: UserRecord,
    issues: NotificationIssue[],
    ccContactIds: string[]
  ) => Promise<{user: UserRecord; message: string}>;
}) {
  const defaultExpiry = (() => {
      const value = new Date();
      value.setUTCDate(value.getUTCDate() + 30);
      return calendarDateIn(value, complianceTimeZoneFor(user.systemId));
    })(),
    [draft, setDraft] = useState(user),
    [editingInfo, setEditingInfo] = useState(false),
    [identityDraft, setIdentityDraft] = useState({
      last: user.last,
      first: user.first,
      middle: user.middle,
      email: user.email,
      organization: user.organization,
      affiliatedOrganizations: user.affiliatedOrganizations
    }),
    [affiliatedOrganizationText, setAffiliatedOrganizationText] = useState(
      formatAffiliatedOrganizations(user.affiliatedOrganizations)
    ),
    [privilegedTypeText, setPrivilegedTypeText] = useState(privilegedTypeTextFor(user)),
    // The record as last stored. Edits to the access fields stay pending until Submit stores them with their
    // confirmation; the window's other saves store the record with the access fields as stored.
    [stored, setStored] = useState(user),
    [modify, setModify] = useState(false),
    [statusChange, setStatusChange] = useState(false),
    [saar, setSaar] = useState<File | null>(null),
    [saarSource, setSaarSource] = useState<ManualEvidenceSource | null>(null),
    // The change record note for a chosen SAAR whose form differs from the record and that the operator confirmed.
    [saarNotes, setSaarNotes] = useState<{row?: string; updated?: string}>({}),
    // Which SAAR picker is reading its SAAR, and how many files each picker has been given: a file that finishes
    // reading or validating after a newer file was chosen, or after its change form closed, is dropped.
    [saarReading, setSaarReading] = useState<{row?: boolean; updated?: boolean}>({}),
    selectionSequence = useRef<Record<string, number>>({}),
    [accessOverride, setAccessOverride] = useState(false),
    [accessOverrideComment, setAccessOverrideComment] = useState(''),
    [uploads, setUploads] = useState<Record<string, File>>({}),
    [uploadSources, setUploadSources] = useState<Record<string, ManualEvidenceSource>>({}),
    [description, setDescription] = useState(''),
    [saving, setSaving] = useState(false),
    [deleteRequested, setDeleteRequested] = useState(false),
    [deleteJustification, setDeleteJustification] = useState(''),
    [deleteStatus, setDeleteStatus] = useState(''),
    [exceptionArtifact, setExceptionArtifact] = useState<string>(baseRequirementKinds[0]),
    [exceptionReason, setExceptionReason] = useState(''),
    [exceptionApprover, setExceptionApprover] = useState(''),
    [exceptionExpires, setExceptionExpires] = useState(defaultExpiry),
    // The requirement row whose Record Exception form is open, and the row a file is being dragged over.
    [exceptionOpen, setExceptionOpen] = useState<string | null>(null),
    // After Record, Revoke or Cancel the pressed button is gone; focus moves to this item's row instead of the page.
    focusRow = useRef<{kind: string; action: string} | null>(null),
    requirementRows = useRef<Record<string, HTMLTableRowElement | null>>({}),
    [dragKind, setDragKind] = useState<string | null>(null),
    markSaved = useMarkSaved(),
    leaveWindow = useLeaveWindow(),
    identityRef = useRef<HTMLFormElement>(null),
    emailInput = useRef<HTMLInputElement>(null),
    // Set by Add Official Email; the email field is focused once the Edit User Information form is on screen.
    focusEmailInput = useRef(false),
    exceptionRef = useRef<HTMLFormElement>(null),
    systemArchived = system.archived || trackerWindow().__trackerAccessMode === 'read-only',
    originalRequired = requiredKinds(user),
    newRequired = requiredKinds(draft),
    exceptionKinds = newRequired.filter(kind => statusFor(draft, kind) !== 'Current' && !exceptionFor(draft, kind)),
    selectedExceptionArtifact = exceptionKinds.includes(exceptionArtifact)
      ? exceptionArtifact
      : (exceptionKinds[0] ?? ''),
    changeKinds = modify
      ? newRequired.filter(
          kind => !baseKinds.includes(kind) && !originalRequired.includes(kind) && !exceptionFor(draft, kind)
        )
      : [],
    // Training recorded by date has no file to select: it is satisfied once a current completion date is recorded.
    evidenceReady = (kind: string) =>
      isDateRecordedKind(kind) ? statusFor(draft, kind) === 'Current' : !!uploads[kind],
    missingChangeKinds = changeKinds.filter(kind => !evidenceReady(kind)),
    hasDirectUploads = Object.keys(uploads).length > 0,
    missingEmailUpdate = missingOfficialEmailUpdate(user.email, draft.email),
    // A safety net that normally stays false. Only Save User Information stores an Official Email, and the window then
    // shows the stored record, so the stored record and the draft agree on the email. If they ever differ, the button
    // reads Save Official Email only for a real new email on a record without one, never for a blank-to-blank "update".
    emailUpdateReady = !user.email.trim() && !!draft.email.trim() && missingEmailUpdate.allowed,
    // Name, email, or organization typed into Edit User Information and not yet stored by Save User Information.
    identityChangesPending =
      editingInfo && identityEditPending(draft, identityDraft, affiliatedOrganizationText, organizations),
    needsPrivilegedAccount = needsElevatedRole(draft.roles),
    reactivating = statusChange && user.disabled,
    // Stored names are worked out from the draft as it stands, the same way Submit stores the files, so a role,
    // privileged type, or status change made after choosing a file updates the "will be stored as" line.
    uploadTargets: Record<string, string | undefined> = Object.fromEntries(
      Object.entries(uploadSources).map(([kind, source]) => [kind, manualEvidenceTarget(draft, kind, source)])
    ),
    saarTarget = saarSource
      ? manualEvidenceTarget(draft, 'SAAR', saarSource, statusChange && !user.disabled)
      : undefined,
    directSaarLabelChange = uploadSources.SAAR
      ? saarStoredLabelChange(uploadSources.SAAR.filename, uploadTargets.SAAR)
      : undefined,
    updatedSaarLabelChange = saarSource ? saarStoredLabelChange(saarSource.filename, saarTarget) : undefined,
    everyUploadNameable =
      Object.keys(uploads).every(kind => !uploadSources[kind] || !!uploadTargets[kind]) &&
      (!saarSource || !!saarTarget),
    allReactivationEvidenceSelected = newRequired.every(evidenceReady),
    accessOverrideAvailable = accessChangeOverrideAllowed({statusChange, modifyingPrivileges: modify}),
    overrideNeeded = reactivating ? !allReactivationEvidenceSelected : !saar,
    workflowSaarSatisfied = updatedSaarRequirementSatisfied({
      statusChange,
      modifyingPrivileges: modify,
      hasUpdatedSaar: !!saar || (reactivating && !!uploads.SAAR),
      overrideSelected: accessOverride,
      overrideComment: accessOverrideComment
    }),
    reactivationEvidenceSatisfied = reactivationEvidenceRequirementSatisfied({
      reactivating,
      allRequiredEvidenceSelected: allReactivationEvidenceSelected,
      overrideAllowed: accessOverrideAvailable,
      overrideSelected: accessOverride,
      overrideComment: accessOverrideComment
    }),
    complete =
      (statusChange || modify || hasDirectUploads || emailUpdateReady) &&
      workflowSaarSatisfied &&
      reactivationEvidenceSatisfied &&
      (!modify || !!description.trim()) &&
      (!modify ||
        !needsPrivilegedAccount ||
        (draft.privilegedTypes.length > 0 && draft.privilegedTypes.every(validPrivilegedType))) &&
      everyUploadNameable;
  const [notificationBusy, setNotificationBusy] = useState(false),
    [notificationStatus, setNotificationStatus] = useState(''),
    [ccContactIds, setCcContactIds] = useState<string[]>([]),
    // An In Progress user's SAAR comes through the open SAAR request, so it is never drafted (manifest v14).
    inProgress = isInProgressUser(draft),
    notificationIssues: NotificationIssue[] = draft.disabled
      ? []
      : newRequired.flatMap((requirement): NotificationIssue[] => {
          if (inProgress && requirement === 'SAAR') return [];
          if (gapExceptionFor(draft, requirement)) return [];
          const state = statusFor(draft, requirement);
          if (state === 'Missing' || state === 'Overdue') return [{state, requirement}];
          return isDueWithin30Days(draft, requirement) ? [{state: 'Due Within 30 Days', requirement}] : [];
        }),
    notificationTemplateCount = new Set(
      notificationIssues.map(issue => notificationTemplateFor(issue.state, issue.requirement)).filter(Boolean)
    ).size;
  // The Updated SAAR belongs to the change form; once neither change is chosen the form is gone, and so is its file.
  function dropUpdatedSaarUnless(stillOpen: boolean) {
    if (stillOpen) return;
    nextSelection('Updated SAAR');
    setSaarReading(current => ({...current, updated: false}));
    setSaar(null);
    setSaarSource(null);
  }
  /** Starts a new pick for a picker; the returned check is false once a newer pick (or a reset) has started. */
  function nextSelection(picker: string) {
    const sequence = (selectionSequence.current[picker] ?? 0) + 1;
    selectionSequence.current[picker] = sequence;
    return () => selectionSequence.current[picker] === sequence;
  }
  function toggleStatusChange() {
    const next = !statusChange;
    setStatusChange(next);
    if (!next) {
      setAccessOverride(false);
      setAccessOverrideComment('');
    }
    dropUpdatedSaarUnless(next || modify);
  }
  function toggleModify() {
    const next = !modify;
    setModify(next);
    if (next) {
      setAccessOverride(false);
      setAccessOverrideComment('');
    } else {
      // Clearing Modify Privileges discards the access changes made under it.
      setDraft(current => withAccessOf(current, stored));
      setPrivilegedTypeText(privilegedTypeTextFor(stored));
    }
    dropUpdatedSaarUnless(next || statusChange);
  }
  function toggleDelete() {
    const next = !deleteRequested;
    setDeleteRequested(next);
    if (!next) {
      setDeleteJustification('');
      setDeleteStatus('');
    }
  }
  function setDraftRoles(roles: string[]) {
    if (!needsElevatedRole(roles)) setPrivilegedTypeText('');
    const base = needsElevatedRole(roles)
      ? {...draft, roles}
      : {...draft, roles, privilegedUsernames: [], privilegedTypes: []};
    setDraft({
      ...base,
      extractionProvenance: operatorProvenance(draft.extractionProvenance, {
        accountType: 'Access Role selected by the operator.'
      })
    });
  }
  function setDraftPrivilegedTypes(value: string) {
    setPrivilegedTypeText(value);
    setDraft({
      ...draft,
      privilegedTypes: parsePrivilegedTypes(value),
      extractionProvenance: operatorProvenance(draft.extractionProvenance, {
        accountType: 'Privileged User Type edited by the operator.'
      })
    });
  }
  /**
   * Reads a chosen SAAR the way Add User does and refuses one that cannot be used. A SAAR whose form names someone
   * other than the record is used only after the operator confirms it; the note for the change record is returned, or
   * undefined when the operator cancels or a newer pick has started (current() is false).
   */
  async function checkChosenSaar(file: File, disabling: boolean, picker: 'row' | 'updated', current: () => boolean) {
    setSaarReading(reading => ({...reading, [picker]: true}));
    let read: Awaited<ReturnType<typeof readSaarFile>>;
    try {
      read = await readSaarFile(file);
    } finally {
      if (current()) setSaarReading(reading => ({...reading, [picker]: false}));
    }
    if (!current()) return undefined;
    const refusal = userRecordSaarRefusal(file.name, read, disabling);
    if (refusal) throw new InputError(refusal);
    const differences = userRecordSaarDifferences(draft, read, file.name);
    if (
      differences.length &&
      !(await requestConfirmation({
        title: 'SAAR Differs from the User Record',
        summary: `The selected SAAR does not match ${draft.last}, ${draft.first}. Use it for this record only if it is this user's SAAR. The difference is written in the change record.`,
        items: differences,
        confirmLabel: 'Use This SAAR'
      }))
    )
      return undefined;
    return current() ? userRecordSaarDifferenceNote(differences) : undefined;
  }
  async function selectEvidenceUpload(kind: string, file: File) {
    const current = nextSelection(kind);
    try {
      const {pdfName} = await validateManualEvidenceSelection(draft, kind, file);
      if (!current()) return;
      if (kind === 'SAAR') {
        const note = await checkChosenSaar(file, false, 'row', current);
        if (note === undefined) return;
        setSaarNotes(notes => ({...notes, row: note}));
      }
      setUploads(uploaded => ({...uploaded, [kind]: file}));
      setUploadSources(sources => ({...sources, [kind]: {filename: file.name, pdfName}}));
      // A file replaced by a newer pick while it was checked is not reported (below and in selectUpdatedSaar).
    } catch (error) {
      if (!current()) return;
      if (error instanceof InputError) {
        notify(error.message, 'warning', 'Check the Selected File');
        return;
      }
      await showOperationalError(
        `${kind} upload validation failed for ${draft.last}, ${draft.first}.`,
        error,
        draft.systemId,
        {fallback: 'Document Renamer could not validate this upload.'}
      );
    }
  }
  const usedInitialSaar = useRef(false);
  // Runs after each render; the actions that set focusRow also change state, so the row has its new buttons by then.
  useEffect(() => {
    const target = focusRow.current;
    if (!target) return;
    const buttons = Array.from(
      requirementRows.current[target.kind]?.querySelectorAll<HTMLButtonElement>('button:not(:disabled)') ?? []
    );
    const [firstButton] = buttons;
    if (!firstButton) return;
    focusRow.current = null;
    (buttons.find(button => button.getAttribute('aria-label') === target.action) ?? firstButton).focus();
  });
  useEffect(() => {
    if (initialSaar && !usedInitialSaar.current) {
      usedInitialSaar.current = true;
      onInitialSaarUsed?.();
      void selectEvidenceUpload('SAAR', initialSaar);
    }
  });
  async function selectUpdatedSaar(file: File) {
    const current = nextSelection('Updated SAAR');
    try {
      const disabling = statusChange && !user.disabled,
        {pdfName} = await validateManualEvidenceSelection(draft, 'SAAR', file, disabling);
      if (!current()) return;
      const note = await checkChosenSaar(file, disabling, 'updated', current);
      if (note === undefined) return;
      setSaarNotes(notes => ({...notes, updated: note}));
      setSaar(file);
      setSaarSource({filename: file.name, pdfName});
      setAccessOverride(false);
    } catch (error) {
      if (!current()) return;
      if (error instanceof InputError) {
        notify(error.message, 'warning', 'Check the Selected File');
        return;
      }
      await showOperationalError(
        `Updated SAAR validation failed for ${draft.last}, ${draft.first}.`,
        error,
        draft.systemId,
        {fallback: 'Document Renamer could not validate this upload.'}
      );
    }
  }
  // Anything picked or typed elsewhere in this window that Submit, Record Exception or Delete has not stored yet.
  // Saving the name or email must not close the window over it, because a window that closes itself asks nothing.
  const otherEntriesPending =
    Object.keys(uploads).length > 0 ||
    !!saar ||
    statusChange ||
    modify ||
    deleteRequested ||
    !!oneLine(exceptionReason) ||
    !!oneLine(exceptionApprover);
  /** Opens Edit User Information with the record as it stands. */
  function openIdentityEdit() {
    setIdentityDraft({
      last: draft.last,
      first: draft.first,
      middle: draft.middle,
      email: draft.email,
      organization: draft.organization,
      affiliatedOrganizations: draft.affiliatedOrganizations
    });
    setAffiliatedOrganizationText(formatAffiliatedOrganizations(draft.affiliatedOrganizations));
    setEditingInfo(true);
  }
  /**
   * The header's Add Official Email: the only place an Official Email is saved is Edit User Information, so this
   * opens that form (if it is not open already) and puts the cursor in its Official Email field.
   */
  function addOfficialEmail() {
    if (editingInfo) {
      emailInput.current?.focus();
      return;
    }
    focusEmailInput.current = true;
    openIdentityEdit();
  }
  useEffect(() => {
    if (!focusEmailInput.current || !emailInput.current) return;
    focusEmailInput.current = false;
    emailInput.current.focus();
  });
  async function saveIdentity() {
    setSaving(true);
    try {
      const updated = await onEditInfo(user, {
        ...identityDraft,
        organization: existingOrganizationName(identityDraft.organization, organizations),
        affiliatedOrganizations: parseAffiliatedOrganizations(affiliatedOrganizationText)
      });
      setStored(updated);
      setDraft(current => withAccessOf(updated, current));
      setIdentityDraft({
        last: updated.last,
        first: updated.first,
        middle: updated.middle,
        email: updated.email,
        organization: updated.organization,
        affiliatedOrganizations: updated.affiliatedOrganizations
      });
      setAffiliatedOrganizationText(formatAffiliatedOrganizations(updated.affiliatedOrganizations));
      markSaved(identityRef.current);
      setEditingInfo(false);
      if (!otherEntriesPending) onSaved();
    } catch (error) {
      if (error instanceof InputError) {
        notify(error.message, 'warning', 'Check the User Information');
        return;
      }
      await showOperationalError(
        `User information update failed for ${user.last}, ${user.first}.`,
        error,
        user.systemId,
        {fallback: 'The user information was not changed.'}
      );
    } finally {
      setSaving(false);
    }
  }
  /**
   * Closes the exception form. Its fields are cleared and marked saved while still on screen, so a closed form
   * never leaves the window asking about unsaved entries; Cancel means the typed text is not wanted.
   */
  function closeExceptionForm(kind: string, focusAction: string) {
    markSaved(exceptionRef.current);
    setExceptionReason('');
    setExceptionApprover('');
    setExceptionOpen(null);
    focusRow.current = {kind, action: focusAction};
  }
  function toggleExceptionForm(kind: string) {
    if (exceptionOpen === kind) {
      closeExceptionForm(kind, `Record ${kind} Exception`);
      return;
    }
    // Moving the form to another item keeps nothing typed for the previous one.
    if (exceptionOpen) markSaved(exceptionRef.current);
    setExceptionReason('');
    setExceptionApprover('');
    setExceptionArtifact(kind);
    setExceptionOpen(kind);
  }
  async function addException() {
    const reason = oneLine(exceptionReason),
      approvedBy = oneLine(exceptionApprover),
      today = calendarDateIn(new Date(), complianceTimeZoneFor(draft.systemId));
    if (!selectedExceptionArtifact || !reason || !approvedBy || exceptionExpires < today) {
      notify(
        'Select a missing or overdue document, enter the approver and justification, and choose a future expiration date.',
        'warning',
        'Exception Details Required'
      );
      return;
    }
    const latest = calendarDateYearsLater(today, exceptionMaximumYears);
    if (exceptionExpires > latest) {
      notify(
        `A temporary exception can last at most one year. Choose ${calendarDateLabel(latest)} or earlier, and record a new exception if more time is approved then.`,
        'warning',
        'Exception Too Long'
      );
      return;
    }
    const item: ComplianceException = {
        id: uid(),
        artifact: selectedExceptionArtifact,
        reason,
        approvedBy,
        createdAt: new Date().toISOString(),
        createdBy: currentActor(),
        expiresOn: exceptionExpires
      },
      exceptions = [...(draft.exceptions ?? []), item],
      updated = clearComplianceNotificationHistory(
        committedRecordWithExceptions(withAccessOf(draft, stored), exceptions)
      );
    setSaving(true);
    try {
      await onSave(
        updated,
        `APPROVE COMPLIANCE EXCEPTION: ${draft.last}, ${draft.first}; ${item.artifact}; approved by ${item.approvedBy}; expires ${item.expiresOn}; reason ${item.reason}`
      );
      markSaved(exceptionRef.current);
      setStored(updated);
      setDraft(current => withAccessOf(updated, current));
      closeExceptionForm(item.artifact, `Revoke ${item.artifact} Exception`);
    } catch (error) {
      await showOperationalError(
        `Compliance exception update failed for ${draft.last}, ${draft.first}.`,
        error,
        draft.systemId
      );
    } finally {
      setSaving(false);
    }
  }
  async function recordTrainingCompletion(kind: string, completedOn: string) {
    if (!isDateRecordedKind(kind)) return false;
    const today = calendarDateIn(new Date(), complianceTimeZoneFor(draft.systemId));
    if (completedOn > today) {
      notify(
        `Enter the date ${kind} was completed. It cannot be in the future.`,
        'warning',
        'Completion Date Required'
      );
      return false;
    }
    const before = statusFor(draft, kind),
      trainingCompletions = withTrainingCompletion(draft.trainingCompletions, {
        id: uid(),
        kind,
        completedOn,
        recordedAt: new Date().toISOString(),
        recordedBy: currentActor()
      }),
      recorded = {...withAccessOf(draft, stored), trainingCompletions},
      updated = statusFor(recorded, kind) === 'Current' ? clearComplianceNotificationHistory(recorded) : recorded;
    setSaving(true);
    try {
      await onSave(
        updated,
        `RECORD TRAINING COMPLETION: ${draft.last}, ${draft.first}; ${kind}; completed ${completedOn}; status ${before} → ${statusFor(updated, kind)}`
      );
      setStored(updated);
      setDraft(current => withAccessOf(updated, current));
      return true;
    } catch (error) {
      await showOperationalError(
        `${kind} date could not be recorded for ${draft.last}, ${draft.first}.`,
        error,
        draft.systemId
      );
      return false;
    } finally {
      setSaving(false);
    }
  }
  async function revokeException(item: ComplianceException) {
    const exceptions = (draft.exceptions ?? []).map(value =>
        value.id === item.id ? {...value, revokedAt: new Date().toISOString(), revokedBy: currentActor()} : value
      ),
      updated = clearComplianceNotificationHistory(
        committedRecordWithExceptions(withAccessOf(draft, stored), exceptions)
      );
    setSaving(true);
    try {
      await onSave(
        updated,
        `REVOKE COMPLIANCE EXCEPTION: ${draft.last}, ${draft.first}; ${item.artifact}; exception ${item.id}`
      );
      setStored(updated);
      setDraft(current => withAccessOf(updated, current));
      focusRow.current = {kind: item.artifact, action: `Record ${item.artifact} Exception`};
    } catch (error) {
      await showOperationalError(
        `Compliance exception revocation failed for ${draft.last}, ${draft.first}.`,
        error,
        draft.systemId
      );
    } finally {
      setSaving(false);
    }
  }
  // An organization that asked for its users not to be emailed directly gets the notice at its group email.
  const noticePolicy = noticePolicyFor(system.organizationNoticePolicies ?? [], draft.organization),
    // Organization notices leave out In Progress users, and their organization asked not to email users directly.
    draftWithheld = inProgress && !!noticePolicy;
  async function prepareNotification() {
    if (notificationBusy || !notificationIssues.length) return;
    setNotificationBusy(true);
    setNotificationStatus('Preparing the Outlook draft…');
    try {
      const result = await onPrepareNotification(draft, notificationIssues, ccContactIds);
      setStored(result.user);
      setDraft(current => withAccessOf(result.user, current));
      setNotificationStatus(result.message);
    } catch (error) {
      setNotificationStatus('The Outlook draft could not be prepared.');
      await showOperationalError(
        `Individual notification draft failed for ${draft.last}, ${draft.first}.`,
        error,
        draft.systemId,
        {fallback: 'The draft was not opened.'}
      );
    } finally {
      setNotificationBusy(false);
    }
  }
  async function submit() {
    // The main button stores the record as it stands, without the Edit User Information form. Closing the window
    // after it would silently drop an email typed there, so it stops and says which button saves that form.
    if (identityChangesPending) {
      notify(identityEditPendingNotice.message, 'warning', identityEditPendingNotice.title);
      return;
    }
    const root = rootFor(system.id);
    if (!root) {
      notify(
        `Map the system folder for ${system.name} before updating documents or access. Documents and the audit log are kept in that folder.`,
        'warning',
        'System Folder Required'
      );
      return;
    }
    const saarRefusal = userRecordSubmitSaarRefusal({
      user: stored,
      statusChange,
      updatedSaar: saar ? {filename: saar.name, storedAs: saarTarget} : undefined,
      rowSaar: uploads.SAAR ? {filename: uploads.SAAR.name, storedAs: uploadTargets.SAAR} : undefined
    });
    if (saarRefusal) {
      notify(saarRefusal, 'warning', 'Check the Selected SAAR');
      return;
    }
    if (
      (statusChange || modify) &&
      !(await requestConfirmation({
        title: statusChange ? (user.disabled ? 'Re-enable User' : 'Disable User') : 'Modify User Privileges',
        summary: `Review the requested change for ${user.last}, ${user.first} before files or records are updated.`,
        items: [
          `Account status: ${user.disabled ? 'Disabled' : 'Active'}${statusChange ? ` → ${user.disabled ? 'Active' : 'Disabled'}` : ' (unchanged)'}`,
          `Roles: ${user.roles.join(', ') || 'None'}${modify ? ` → ${draft.roles.join(', ') || 'None'}` : ' (unchanged)'}`,
          `Documents selected: ${Object.keys(uploads).length + (saar ? 1 : 0)}`,
          statusChange && !user.disabled
            ? `${user.artifacts.length} associated document${user.artifacts.length === 1 ? '' : 's'} will move to Archive at the next Commit`
            : statusChange && !saar
              ? 'The disabled SAAR returns to the active SAAR folder at the next Commit'
              : 'No documents move',
          accessOverride ? `Documented override: ${oneLine(accessOverrideComment)}` : 'No document override selected'
        ],
        confirmLabel: submitLabel({statusChange, modifyPrivileges: modify, disabled: user.disabled}),
        danger: statusChange && !user.disabled
      }))
    )
      return;
    setSaving(true);
    const replacements = new Map<string, Artifact>();
    try {
      if (!user.email.trim() && draft.email.trim() && !emailUpdateReady) throw new Error(missingEmailUpdate.reason);
      // File moves wait for Session Commit; only uploads are stored now.
      const disabling = statusChange && !user.disabled;
      for (const [kind, file] of Object.entries(uploads)) {
        if (kind === 'SAAR' && saar) continue;
        beforeStore();
        replacements.set(kind, await storeEvidenceArtifact(root, draft, kind, file, 'Manual Update'));
      }
      if (saar) {
        beforeStore();
        replacements.set('SAAR', await storeEvidenceArtifact(root, draft, 'SAAR', saar, 'Manual Update', disabling));
      }
      const restoreQueued = reactivating && !replacements.has('SAAR'),
        moves = disabling
          ? [newPendingEvidenceMove('archive-user', draft, currentActor())]
          : restoreQueued
            ? [newPendingEvidenceMove('restore-saar', draft, currentActor())]
            : [],
        artifacts = [...draft.artifacts.filter(a => !replacements.has(a.kind)), ...replacements.values()],
        actionParts: string[] = [],
        savedEmail = draft.email.trim(),
        // Said only when the stored record really gains an Official Email it did not have.
        emailAdded = emailUpdateReady && !!savedEmail && savedEmail !== user.email.trim(),
        overrideUsed = accessOverrideAvailable && overrideNeeded && accessOverride,
        overrideJustification = oneLine(accessOverrideComment);
      if (emailAdded) actionParts.push('added missing Official Email');
      if (statusChange)
        actionParts.push(
          user.disabled
            ? overrideUsed
              ? 're-enabled user under documented evidence override'
              : 're-enabled user'
            : overrideUsed
              ? 'disabled user without updated SAAR under documented override'
              : 'disabled user'
        );
      if (disabling) actionParts.push('queued its evidence files for the organization Archive at the next Commit');
      if (restoreQueued)
        actionParts.push('queued the disabled SAAR to return to the active SAAR folder at the next Commit');
      if (modify)
        actionParts.push(
          `changed roles from ${user.roles.join(', ') || 'none'} to ${draft.roles.join(', ') || 'none'}`
        );
      if (modify && user.privilegedTypes.join('|') !== draft.privilegedTypes.join('|'))
        actionParts.push(privilegedTypeChangeText(user.privilegedTypes, draft.privilegedTypes));
      if (modify && missingChangeKinds.length)
        actionParts.push(`left newly required evidence Missing: ${missingChangeKinds.join(', ')}`);
      if (hasDirectUploads) actionParts.push(`updated ${Object.keys(uploads).join(', ')}`);
      const action = changeActionText(actionParts),
        baseDescription =
          oneLine(description) ||
          (emailAdded && !statusChange && !modify && !hasDirectUploads
            ? 'Official Email added to a record where the SAAR parser did not recover it.'
            : 'Evidence updated'),
        // The confirmed difference of the SAAR that is stored: the Updated SAAR when one is chosen, else the row SAAR.
        saarNote = (saar ? saarNotes.updated : uploads.SAAR ? saarNotes.row : '') ?? '',
        recordDescription = oneLine(
          [
            overrideUsed
              ? `${baseDescription}; Access change override justification: ${overrideJustification}`
              : baseDescription,
            saarNote
          ]
            .filter(Boolean)
            .join('; ')
        ),
        record: ChangeRecord = {
          timestamp: new Date().toISOString(),
          actor: currentActor(),
          action,
          description: recordDescription,
          rolesBefore: [...user.roles],
          rolesAfter: [...draft.roles],
          files: Array.from(replacements.values(), a => a.filename)
        },
        edited: UserRecord = {
          ...(modify ? draft : withAccessOf(draft, stored)),
          email: draft.email.trim(),
          disabled: statusChange ? !user.disabled : user.disabled,
          artifacts,
          changes: [...(draft.changes ?? []), record]
        },
        updated = clearComplianceNotificationHistory(edited.disabled ? disableUserPatch(edited) : edited);
      await onSave(
        updated,
        `MODIFY USER: ${user.last}, ${user.first}; ${action}; description ${record.description}`,
        Array.from(replacements.values()),
        moves
      );
      setDraft(updated);
      // The update is stored: say so and close the window, so the operator is back at the User Directory.
      notify(
        `${updated.last}, ${updated.first} was updated and saved.${action ? ` Details: ${action}.` : ''}`,
        'success',
        'User Record Saved'
      );
      onSaved();
    } catch (error) {
      await showOperationalError(
        `User update failed for ${user.last}, ${user.first}.`,
        refusalAfterStoring(error, [...replacements.values()]),
        system.id,
        {fallback: 'Unable to store the updated documents.'}
      );
    } finally {
      setSaving(false);
    }
  }
  async function deleteRecord() {
    const justification = oneLine(deleteJustification),
      root = rootFor(system.id);
    if (!justification) {
      notify('Enter a deletion justification before continuing.', 'warning', 'Deletion Justification Required');
      return;
    }
    if (!root) {
      notify(
        `Map the system folder for ${system.name} before deleting this user. Their documents are archived in that folder at the next Commit.`,
        'warning',
        'System Folder Required'
      );
      return;
    }
    if (
      !(await requestConfirmation({
        title: `Delete ${user.last}, ${user.first}?`,
        summary:
          'The User Directory record is removed now. Its documents move to the organization Archive at the next Commit. Reversal requires restoration from a verified backup.',
        items: [
          `Organization: ${user.organization}`,
          `Roles: ${user.roles.join(', ') || 'None'}`,
          `Associated documents: ${user.artifacts.length}`,
          `Justification: ${justification}`,
          'SAARs are kept permanently; other located documents move to the organization Archive.'
        ],
        confirmLabel: 'Delete User',
        danger: true
      }))
    )
      return;
    setSaving(true);
    setDeleteStatus('Recording the deletion request…');
    try {
      if (
        !(await appendAudit(
          `DELETE USER REQUEST: ${user.last}, ${user.first}; organization ${user.organization}; roles ${user.roles.join(', ') || 'none'}; justification ${justification}`,
          user.systemId
        ))
      )
        throw new Error(
          'The tamper-evident audit log could not record the deletion request. No files were moved and the user record was retained.'
        );
      setDeleteStatus('Removing the record…');
      await onDelete(user, justification);
    } catch (error) {
      await showOperationalError(`Delete user failed for ${user.last}, ${user.first}.`, error, user.systemId, {
        fallback: 'The user record was retained because deletion could not be completed safely.'
      });
    } finally {
      setSaving(false);
      setDeleteStatus('');
    }
  }
  const notificationHistory = (draft.changes ?? []).filter(isComplianceNotificationChange),
    administrativeChanges = (draft.changes ?? []).filter(change => !isComplianceNotificationChange(change)),
    // The last 5 entries shown, each with any note worked out over the full history, so "a later change" is read in
    // stored order and not in this shortened list.
    recentAdministrativeChanges = (draft.changes ?? [])
      .map((change, index, all) => ({change, note: falseEmailHistoryNote(user.email, all, index)}))
      .filter(({change}) => !isComplianceNotificationChange(change))
      .slice(-5)
      .reverse();
  return (
    <>
      <p className="eyebrow">
        {system.archived ? 'Archived · Read Only' : systemArchived ? 'Read Only' : 'User Directory'}
      </p>
      <h2>User Record</h2>
      <div className="record-name">
        <div>
          <strong>
            {draft.last}, {draft.first} {draft.middle}{' '}
            <span
              className={`status ${draft.disabled ? 'missing' : inProgress ? 'in-progress' : 'current'}`}
              title={inProgress ? inProgressAccountTitle : undefined}
            >
              {accountStateLabel(draft)}
            </span>
          </strong>
          {draft.email ? (
            <span>{draft.email}</span>
          ) : (
            <span className="record-email-missing">
              Official Email Missing
              {!systemArchived && (
                <button type="button" className="link-button" disabled={saving} onClick={addOfficialEmail}>
                  Add Official Email
                </button>
              )}
            </span>
          )}
          <span className="record-facts">
            {draft.organization} · {draft.roles.join(', ') || 'No Roles'} ·{' '}
            {draft.privilegedTypes.map(value => `_${value.replace(/^_+/, '')}`).join(', ') || 'No Privileged Types'}
            {draft.affiliatedOrganizations?.length
              ? ` · Affiliated: ${formatAffiliatedOrganizations(draft.affiliatedOrganizations)}`
              : ''}
          </span>
          <span className="record-progress">
            {userComplianceDetail(draft)} ·{' '}
            {requirementProgress(
              newRequired.filter(kind => statusFor(draft, kind) === 'Current').length,
              newRequired.length,
              newRequired.filter(kind => !!gapExceptionFor(draft, kind)).length
            )}
          </span>
        </div>
        {!systemArchived && (
          <button
            type="button"
            className="link-button"
            disabled={saving}
            onClick={() => {
              if (!editingInfo) {
                openIdentityEdit();
                return;
              }
              markSaved(identityRef.current);
              setEditingInfo(false);
            }}
          >
            {editingInfo ? 'Cancel Edit' : 'Edit User Information'}
          </button>
        )}
      </div>
      {editingInfo && (
        <form
          noValidate
          className="change-box identity-edit"
          ref={identityRef}
          onSubmit={event => {
            event.preventDefault();
            if (!saving && identityDraft.last.trim() && identityDraft.first.trim() && identityDraft.organization.trim())
              void saveIdentity();
          }}
        >
          <label>
            <span>
              Last Name<span className="required-marker">(required)</span>
            </span>
            <input
              required
              aria-required="true"
              maxLength={100}
              disabled={draft.disabled || inProgress}
              value={identityDraft.last}
              onChange={e => setIdentityDraft({...identityDraft, last: e.target.value})}
            />
          </label>
          <label>
            <span>
              First Name<span className="required-marker">(required)</span>
            </span>
            <input
              required
              aria-required="true"
              maxLength={100}
              disabled={draft.disabled || inProgress}
              value={identityDraft.first}
              onChange={e => setIdentityDraft({...identityDraft, first: e.target.value})}
            />
          </label>
          <label>
            Middle Initial
            <input
              maxLength={1}
              disabled={inProgress}
              value={identityDraft.middle}
              onChange={e => setIdentityDraft({...identityDraft, middle: e.target.value})}
            />
          </label>
          <label>
            Official Email
            <input
              type="email"
              ref={emailInput}
              maxLength={254}
              disabled={inProgress}
              value={identityDraft.email}
              onChange={e => setIdentityDraft({...identityDraft, email: e.target.value})}
              placeholder="user@example.mil"
            />
          </label>
          <label className="span2">
            <span>
              Organization<span className="required-marker">(required)</span>
            </span>
            <input
              required
              aria-required="true"
              maxLength={200}
              list={`organization-options-${user.id}`}
              disabled={draft.disabled || inProgress}
              value={identityDraft.organization}
              onChange={e => setIdentityDraft({...identityDraft, organization: e.target.value})}
            />
            <small>Sets this user&apos;s document folder and file names.</small>
            <datalist id={`organization-options-${user.id}`}>
              {organizations.map(value => (
                <option key={value} value={value} />
              ))}
            </datalist>
          </label>
          <label className="span2">
            Affiliated Organization(s)
            <input
              maxLength={4000}
              value={affiliatedOrganizationText}
              onChange={e => setAffiliatedOrganizationText(e.target.value)}
              placeholder="Agency, division, contractor, subcontractor"
            />
            <small>
              Optional. Separate multiple values with commas or semicolons. These values are searchable and do not move
              documents.
            </small>
          </label>
          {inProgress && <p className="hint span2">{inProgressIdentityLocked}</p>}
          {draft.disabled && (
            <p className="hint span2">
              Last Name, First Name, and Organization are locked while the user is disabled. Re-enable the user to
              change them. Affiliated Organization(s) can still be edited.
            </p>
          )}
          <div className="identity-edit-actions span2">
            <button
              type="button"
              onClick={() => {
                markSaved(identityRef.current);
                setEditingInfo(false);
              }}
            >
              Cancel
            </button>
            <button
              type="submit"
              className="primary"
              disabled={
                saving ||
                !identityDraft.last.trim() ||
                !identityDraft.first.trim() ||
                !identityDraft.organization.trim()
              }
            >
              {saving ? 'Saving User Information…' : 'Save User Information'}
            </button>
          </div>
        </form>
      )}
      <section className="record-section requirements" aria-labelledby="record-requirements">
        <h3 id="record-requirements">Requirements</h3>
        {/* One row per required item: its status, its file or date, and what can be done about it. A file can be
            dropped anywhere on its row. */}
        <table className="requirements-table">
          <thead>
            <tr>
              <th scope="col">Item</th>
              <th scope="col">Status</th>
              <th scope="col">File or Date</th>
              <th scope="col">
                <span className="visually-hidden">Actions</span>
              </th>
            </tr>
          </thead>
          <tbody>
            {newRequired.map(k => {
              const a = newestArtifactFor(draft, k),
                exception = gapExceptionFor(draft, k),
                // Still on record after the item became Current again, so it can be revoked.
                recordedException = exceptionFor(draft, k),
                dated = isDateRecordedKind(k),
                takesFiles = !systemArchived && !dated,
                canExcept = !systemArchived && exceptionKinds.includes(k);
              return (
                <Fragment key={k}>
                  <tr
                    ref={row => {
                      requirementRows.current[k] = row;
                    }}
                    className={dragKind === k ? 'dragging' : undefined}
                    onDragEnter={takesFiles ? event => (event.preventDefault(), setDragKind(k)) : undefined}
                    onDragOver={
                      takesFiles
                        ? event => {
                            event.preventDefault();
                            event.dataTransfer.dropEffect = 'copy';
                            setDragKind(k);
                          }
                        : undefined
                    }
                    onDragLeave={
                      takesFiles
                        ? event => {
                            if (!event.currentTarget.contains(event.relatedTarget as Node)) setDragKind(null);
                          }
                        : undefined
                    }
                    onDrop={
                      takesFiles
                        ? event => {
                            event.preventDefault();
                            setDragKind(null);
                            selectEvidenceFile(k, event.dataTransfer.files?.[0], file => selectEvidenceUpload(k, file));
                          }
                        : undefined
                    }
                  >
                    <th scope="row">{k}</th>
                    <td>
                      <Status kind={k} value={statusFor(draft, k)} />
                      {exception && (
                        <span className="status exception">
                          Exception through {calendarDateLabel(exception.expiresOn)}
                        </span>
                      )}
                      {!exception && recordedException && (
                        <small className="exception-note">
                          Exception on record through {calendarDateLabel(recordedException.expiresOn)}
                        </small>
                      )}
                    </td>
                    <td className="requirement-file">
                      {dated ? (
                        <small>{k} is recorded by completion date.</small>
                      ) : uploads[k]?.name ? (
                        <>
                          <span className="file-name">{uploads[k].name}</span> · Ready to Validate and Store
                        </>
                      ) : a?.filename ? (
                        <span className="file-name">{a.filename}</span>
                      ) : (
                        'No Matching File'
                      )}
                      {!dated && changeKinds.includes(k) && !uploads[k]
                        ? ' · Will Remain Missing After the Role Change'
                        : ''}
                      {!dated && reactivating && !uploads[k] && !accessOverride ? ' · Required to Re-enable User' : ''}
                      {k === 'SAAR' && (
                        <StatusLine className="hint" message={saarReading.row ? 'Reading the SAAR…' : ''} />
                      )}
                      {!dated && (
                        <EvidenceSelectionNotes
                          file={uploads[k]}
                          canonicalName={uploadTargets[k]}
                          nameWarning={k === 'SAAR' ? directSaarLabelChange : undefined}
                        />
                      )}
                      {exception && (
                        <small className="exception-note">
                          Approved by {exception.approvedBy} · {exception.reason}
                        </small>
                      )}
                    </td>
                    <td className="requirement-actions">
                      {takesFiles && (
                        <EvidenceFilePicker
                          compact
                          kind={k}
                          file={uploads[k]}
                          disabled={systemArchived}
                          onFile={file => selectEvidenceUpload(k, file)}
                        />
                      )}
                      {a && (system.archived || !systemArchived) && (
                        <button type="button" onClick={() => onPreview(draft, a)}>
                          Open File Location
                        </button>
                      )}
                      {canExcept && (
                        <button
                          type="button"
                          aria-label={`Record ${k} Exception`}
                          aria-expanded={exceptionOpen === k}
                          aria-controls={exceptionOpen === k ? 'requirement-exception-form' : undefined}
                          onClick={() => toggleExceptionForm(k)}
                        >
                          Record Exception
                        </button>
                      )}
                      {recordedException && !systemArchived && (
                        <button
                          type="button"
                          aria-label={`Revoke ${k} Exception`}
                          disabled={saving}
                          onClick={() => void revokeException(recordedException)}
                        >
                          Revoke Exception
                        </button>
                      )}
                    </td>
                  </tr>
                  {dated && (
                    <tr className="requirement-detail">
                      <td colSpan={4}>
                        <TrainingCompletionEntry
                          kind={k}
                          completions={draft.trainingCompletions ?? []}
                          today={calendarDateIn(new Date(), complianceTimeZoneFor(draft.systemId))}
                          suggestedDate={a ? parseDate(a.filename)?.toISOString().slice(0, 10) : undefined}
                          suggestedFrom={a?.filename}
                          disabled={systemArchived || saving}
                          locked={modify || statusChange}
                          onRecord={completedOn => recordTrainingCompletion(k, completedOn)}
                        />
                      </td>
                    </tr>
                  )}
                  {canExcept && exceptionOpen === k && (
                    <tr className="requirement-detail">
                      <td colSpan={4}>
                        <form
                          noValidate
                          className="change-box exception-form"
                          ref={exceptionRef}
                          onSubmit={event => {
                            event.preventDefault();
                            if (!saving) void addException();
                          }}
                          id="requirement-exception-form"
                          role="group"
                          aria-labelledby="requirement-exception-title"
                        >
                          <strong className="span2" id="requirement-exception-title">
                            Temporary Exception for {k}
                          </strong>
                          <label>
                            <span>
                              Expiration<span className="required-marker">(required)</span>
                            </span>
                            <input
                              type="date"
                              aria-required="true"
                              min={calendarDateIn(new Date(), complianceTimeZoneFor(draft.systemId))}
                              max={calendarDateYearsLater(
                                calendarDateIn(new Date(), complianceTimeZoneFor(draft.systemId)),
                                exceptionMaximumYears
                              )}
                              value={exceptionExpires}
                              onChange={e => setExceptionExpires(e.target.value)}
                            />
                          </label>
                          <label>
                            <span>
                              Approver<span className="required-marker">(required)</span>
                            </span>
                            <input
                              aria-required="true"
                              maxLength={200}
                              value={exceptionApprover}
                              onChange={e => setExceptionApprover(e.target.value)}
                              placeholder="Approving official"
                            />
                          </label>
                          <label className="span2">
                            <span>
                              Justification<span className="required-marker">(required)</span>
                            </span>
                            <textarea
                              aria-required="true"
                              maxLength={500}
                              value={exceptionReason}
                              onChange={e => setExceptionReason(e.target.value)}
                              placeholder="Explain why the temporary exception is needed."
                            />
                          </label>
                          <div className="exception-form-actions span2">
                            <button type="button" onClick={() => closeExceptionForm(k, `Record ${k} Exception`)}>
                              Cancel
                            </button>
                            <button type="submit" className="primary" disabled={saving}>
                              Record Exception
                            </button>
                          </div>
                        </form>
                      </td>
                    </tr>
                  )}
                </Fragment>
              );
            })}
          </tbody>
        </table>
        {!systemArchived && !exceptionKinds.length && (
          <p className="hint">
            {newRequired.some(kind => statusFor(draft, kind) !== 'Current')
              ? 'Every required item that is not current already has an active exception.'
              : 'Every required item is current, so no exception is needed.'}
          </p>
        )}
      </section>
      <section className="record-section follow-up" aria-labelledby="record-follow-up">
        <h3 id="record-follow-up">Follow-Up</h3>
        <UserNextStepsPanel
          user={draft}
          organizationNotice={!!noticePolicy}
          saarWaitingOn={inProgress ? inProgressSaarWaitingOn(system.saarRequests ?? []).get(draft.id) : undefined}
        />
        <UserOrganizationContacts contacts={system.organizationContacts ?? []} organization={draft.organization} />
        <p className="hint">
          Previously Drafted Emails For Current Requirements: <b>{notificationHistory.length}</b>
        </p>
        {!systemArchived && draftWithheld && notificationIssues.length > 0 && (
          <p className="hint">
            {draft.organization} users are not emailed directly, and organization notices leave out In Progress users,
            so no draft is offered while this account is In Progress.
          </p>
        )}
        {!systemArchived && !draft.disabled && !draftWithheld && notificationIssues.length > 0 && noticePolicy && (
          <p className="hint">
            {draft.organization} users are not emailed directly. The draft goes to {noticePolicy.groupEmails.join(', ')}{' '}
            with an Organization Notice for this user and a spreadsheet attached.
          </p>
        )}
        {!systemArchived && !draft.disabled && notificationIssues.length > 0 && !noticePolicy && (
          <IndividualEmailCc
            contacts={system.organizationContacts ?? []}
            organization={draft.organization}
            userEmail={draft.email}
            selected={ccContactIds}
            disabled={notificationBusy}
            onChange={setCcContactIds}
          />
        )}
        {!systemArchived && !draft.disabled && !draftWithheld && (
          <button
            type="button"
            className="prepare-draft"
            disabled={
              notificationBusy || !notificationIssues.length || (!noticePolicy && !validEmail(draft.email.trim()))
            }
            onClick={() => void prepareNotification()}
          >
            {notificationBusy
              ? 'Preparing Outlook Draft…'
              : `${noticePolicy ? 'Prepare Organization Notice' : 'Prepare Outlook Draft'} (${notificationIssues.length} Requirement${notificationIssues.length === 1 ? '' : 's'})`}
          </button>
        )}
        {draft.disabled && (
          <p className="hint">This user is disabled. Re-enable the user to prepare follow-up drafts.</p>
        )}
        {!draft.disabled && !notificationIssues.length && (
          <p className="hint">
            {userIsOnlyUnderException(draft)
              ? 'No follow-up draft is needed: every missing or overdue item is under an active exception. This user is still Not Compliant.'
              : inProgress
                ? 'No follow-up draft is needed. Apart from the SAAR, which the open SAAR request covers, nothing is missing, overdue, or due within 30 days.'
                : 'No follow-up draft is needed. Nothing is missing, overdue, or due within 30 days.'}
          </p>
        )}
        {!draft.disabled && notificationIssues.length > 0 && !noticePolicy && !validEmail(draft.email.trim()) && (
          <p className="hint">Add a valid Official Email before preparing a draft.</p>
        )}
        {notificationTemplateCount > 0 && !systemArchived && !draftWithheld && (
          <p className="hint">
            {notificationTemplateCount} document{notificationTemplateCount === 1 ? '' : 's'} from the Template folder
            will be attached.
          </p>
        )}
        <StatusLine message={notificationStatus} />
      </section>
      {!systemArchived && (
        <section className="record-section account-changes" aria-labelledby="record-account-changes">
          <h3 id="record-account-changes">Account Changes</h3>
          <div className="account-change-choices">
            {isInProgressUser(user) ? (
              onOpenSaarRequests && (
                <button
                  type="button"
                  onClick={() =>
                    void leaveWindow(
                      onOpenSaarRequests,
                      'Discard and Open',
                      !!saar || Object.keys(uploads).length > 0 || modify || statusChange || deleteRequested
                    )
                  }
                >
                  Open SAAR Requests
                </button>
              )
            ) : (
              <button type="button" aria-pressed={statusChange} data-marks-unsaved onClick={toggleStatusChange}>
                {user.disabled ? 'Re-enable User' : 'Disable User'}
              </button>
            )}
            <button type="button" aria-pressed={modify} data-marks-unsaved onClick={toggleModify}>
              Modify Privileges
            </button>
            <button
              type="button"
              className="delete-choice"
              aria-pressed={deleteRequested}
              data-marks-unsaved
              disabled={saving || isInProgressUser(user)}
              onClick={toggleDelete}
            >
              Delete User
            </button>
          </div>
          {isInProgressUser(user) && (
            <p className="hint">
              This account is In Progress: it is still being created through an open SAAR request, so Disable User is
              not offered and Delete User is not available. Follow the request in SAAR Requests.{' '}
              {isAdoptedInProgressUser(user)
                ? 'This record existed before the request, so cancelling the request returns it to Active.'
                : 'Cancelling it there keeps the record as Disabled, deletes it, or starts a new request for it; a record with no documents is removed.'}
            </p>
          )}
          {(statusChange || modify) && (
            <div className="change-box">
              {!reactivating && (
                <EvidenceFilePicker
                  kind="Updated SAAR"
                  file={saar}
                  canonicalName={saarTarget}
                  nameWarning={updatedSaarLabelChange}
                  required={!accessOverride}
                  onFile={selectUpdatedSaar}
                />
              )}{' '}
              <StatusLine className="hint span2" message={saarReading.updated ? 'Reading the SAAR…' : ''} />
              {reactivating && (
                <p className="hint span2">
                  Upload a new SAAR and every other required document above, or, if re-enabling after inactivity is
                  authorized, check Override Re-enable Document Requirement and enter a justification. Without a new
                  SAAR, the newest dated disabled SAAR will be restored from the permanent SAAR Archive at the next
                  Commit and renamed without the DISABLED marker.
                </p>
              )}
              {accessOverrideAvailable && overrideNeeded && (
                <>
                  <label className="span2">
                    <span>
                      <input
                        type="checkbox"
                        checked={accessOverride}
                        onChange={e => setAccessOverride(e.target.checked)}
                      />{' '}
                      Override {reactivating ? 'Re-enable Document' : 'Updated SAAR'} Requirement
                    </span>
                  </label>
                  {accessOverride && (
                    <label className="span2">
                      Override Justification
                      <textarea
                        required
                        maxLength={500}
                        value={accessOverrideComment}
                        onChange={e => setAccessOverrideComment(e.target.value)}
                        placeholder="Explain why the access change is authorized without the required documents."
                      />
                    </label>
                  )}
                </>
              )}
              {modify && (
                <>
                  <RoleChecks legend="Roles" value={draft.roles} onChange={setDraftRoles} />
                  <label>
                    Privileged User Type(s)
                    <input
                      disabled={!needsPrivilegedAccount}
                      maxLength={1000}
                      placeholder="_admin, _dta"
                      value={privilegedTypeText}
                      onChange={e => setDraftPrivilegedTypes(e.target.value)}
                    />
                    <small>Enter one or more types separated by commas. A leading underscore is optional.</small>
                  </label>
                  <label className="span2">
                    Change Description
                    <textarea
                      required
                      value={description}
                      onChange={e => setDescription(e.target.value)}
                      placeholder="Describe the privileges added or removed."
                    />
                  </label>
                  {changeKinds.length > 0 && (
                    <p className="hint span2">
                      The new roles also require {changeKinds.join(', ')}. Add them above now or later; anything not
                      added stays Missing and does not block this change.
                    </p>
                  )}
                </>
              )}
            </div>
          )}
          {deleteRequested && (
            <section className="danger-zone" aria-label="Delete User">
              <p className="hint">
                This removes the user from the User Directory now. At the next Commit, their SAARs move to the
                organization SAAR Archive, where they are kept permanently, and other documents move to the organization
                Archive.
              </p>
              <label>
                Deletion Justification
                <textarea
                  required
                  maxLength={1000}
                  value={deleteJustification}
                  onChange={e => setDeleteJustification(e.target.value)}
                  placeholder="Explain why this user record must be removed."
                />
              </label>
              {deleteStatus && <small aria-live="polite">{deleteStatus}</small>}
              <button
                type="button"
                className="danger-button"
                disabled={saving || !oneLine(deleteJustification)}
                onClick={() => void deleteRecord()}
              >
                {saving ? 'Deleting…' : 'Delete User Record'}
              </button>
            </section>
          )}
        </section>
      )}
      {/* Reference material, closed until needed: where the details came from and what has happened so far. */}
      <section className="record-section history" aria-labelledby="record-history">
        <h3 id="record-history">History</h3>
        <details className="record-history">
          <summary>Where the Details Came From</summary>
          <ExtractionProvenancePanel
            provenance={draft.extractionProvenance}
            snapshot={isOfflineSnapshotSystem(draft.systemId)}
            inline
          />
        </details>
        {notificationHistory.length > 0 && (
          <details className="record-history">
            <summary>Drafted Email History ({notificationHistory.length})</summary>
            <p className="hint">This list clears when the user record or its documents are updated.</p>
            <div className="system-list">
              {notificationHistory
                .slice(-10)
                .reverse()
                .map((change, index) => (
                  <div key={`${change.timestamp}-notice-${index}`}>
                    <div>
                      <strong>{change.action}</strong>
                      <small>
                        {new Date(change.timestamp).toLocaleString()} · {change.actor}
                        <br />
                        {change.description}
                      </small>
                    </div>
                  </div>
                ))}
            </div>
          </details>
        )}
        {administrativeChanges.length > 0 && (
          <details className="record-history">
            <summary>Administrative Change History ({administrativeChanges.length})</summary>
            <div className="system-list">
              {recentAdministrativeChanges.map(({change, note}, index) => (
                <div key={`${change.timestamp}-${index}`}>
                  <div>
                    <strong>{change.action}</strong>
                    <small>
                      {new Date(change.timestamp).toLocaleString()} · {change.actor}
                      <br />
                      {change.description}
                      {note && (
                        <>
                          <br />
                          <em>{note}</em>
                        </>
                      )}
                    </small>
                  </div>
                </div>
              ))}
            </div>
          </details>
        )}
      </section>
      {/* One main button for the whole record, always in view, saying exactly what it will do. */}
      {!systemArchived && !deleteRequested && (
        <div className="dialog-actions">
          <button className="primary" disabled={!complete || saving} onClick={() => void submit()}>
            {saving
              ? 'Validating and Storing…'
              : submitLabel({
                  statusChange,
                  modifyPrivileges: modify,
                  disabled: user.disabled,
                  files: Object.keys(uploads).filter(kind => !(saar && kind === 'SAAR')).length + (saar ? 1 : 0),
                  emailUpdate: emailUpdateReady
                })}
          </button>
        </div>
      )}
    </>
  );
}
