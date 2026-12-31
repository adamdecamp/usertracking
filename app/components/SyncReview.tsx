'use client';

import {useEffect, useMemo, useRef, useState} from 'react';
import {SyncIdentityReview, syncIdentityReviewState, type ReviewedSyncNewUser} from './SyncIdentityReview';
import {Status} from './TrackerViewParts';
import {defaultEvidenceCollisionChoice, shouldPreselectRework, type EvidenceCollisionChoice} from '../cleanup-utils';
import {organizationCleanupDirectory} from '../document-renamer-utils';
import {inspectEvidenceBytes, validateReadableOrStrictEncryptedEvidence} from '../evidence-validation';
import {filenameMatchesKind, identityFromFilename} from '../filename-utils';
import {paginateItems} from '../pagination-utils';

// The matched list can hold thousands of updates after a first Sync, so it is shown a page at a time.
const matchedListPageSize = 100;
import {isLegacyImport, syncModeLabel} from '../sync-mode-utils';
import {automaticDatabaseCompressionCandidateIds} from '../workflow-utils';
import type {
  CollisionResolution,
  PendingSync,
  ReactivationCandidate,
  ScannedEvidence,
  SyncNewUser
} from '../tracker-workflow-types';
import {
  openPdfInReservedWindow,
  reservePdfPreviewWindow,
  showPdfPreviewWindowError
} from '../application/pdf-preview-window';
import {
  changedSinceRecordedLabel,
  committedNamesakeLabel,
  initiallyApprovedCandidateIds,
  inProgressSaarCandidate,
  inProgressSaarLabel
} from '../application/sync-changed-evidence';
import {preflightArchivedProposalFilenames} from '../application/sync-saar-account';
import {reworkNameOnlyRejection} from '../application/scan-rejection';
import {isInProgressUser} from '../domain/user-account-status';
import {
  reworkMarkedSaarReturns,
  syncSaarReturnDetail,
  syncSaarReturnMovable,
  syncSaarReworkHint,
  type SyncSaarReturn
} from '../application/sync-saar-returns';
import {withReworkMarker} from '../rework-marker';
import {isPortableRoot, reportOperationalError} from '../storage-session';
import {readEvidencePayload} from '../evidence-storage';
import {syncRejectionTimedOut, validEmail} from '../page-helpers';
import {CleanupPagination} from './CleanupPagination';
import {useFocusTrap} from './useFocusTrap';

export type CleanupView = 'menu' | 'collision' | 'rework' | 'saar' | 'archive' | 'zip';
export type SyncIssueView = 'menu' | 'identity' | 'content' | 'saar' | 'unmatched' | 'bypassed' | 'rejected';
export function SyncReview({
  pending,
  busy,
  onApply,
  onMoveToNewSaars
}: {
  pending: PendingSync;
  busy: boolean;
  /** Full Access in the Windows application only: moves files that belong to an open SAAR request to New SAARs. */
  onMoveToNewSaars?: ((items: SyncSaarReturn[]) => Promise<void>) | undefined;
  onApply: (
    candidateIds: string[],
    reactivationUserIds: string[],
    discoveredUsers: SyncNewUser[],
    archiveIds: string[],
    zipIds: string[],
    reworkIds: string[],
    collisionResolutions: CollisionResolution[]
  ) => void;
}) {
  const preflightArchivedProposals = preflightArchivedProposalFilenames(pending),
    reactivationCandidateIdSet = new Set(pending.reactivationCandidates.map(item => item.candidateId)),
    inProgressUserIds = new Set(pending.users.filter(isInProgressUser).map(user => user.id)),
    [approved, setApproved] = useState<string[]>(() =>
      initiallyApprovedCandidateIds(pending.candidates, reactivationCandidateIdSet, inProgressUserIds)
    ),
    [reactivationApproved, setReactivationApproved] = useState<string[]>([]);
  // A person read from a file name alone starts unticked, so nobody is added without a deliberate tick.
  const [discovered, setDiscovered] = useState<ReviewedSyncNewUser[]>(
    pending.newUsers.map(item => ({
      ...item,
      included: !item.filenameOnly,
      matchToUserId: item.matchToUserId,
      confirmedNewUser: item.confirmedNewUser ?? !item.possibleMatches?.length
    }))
  );
  const [archiveSelected, setArchiveSelected] = useState<string[]>(
      pending.archiveCandidates.filter(candidate => !!candidate.retentionDisposition).map(candidate => candidate.id)
    ),
    [zipSelected, setZipSelected] = useState<string[]>([]),
    [reworkSelected, setReworkSelected] = useState<string[]>(
      pending.reworkCandidates
        .filter(candidate => shouldPreselectRework(candidate.reason))
        .map(candidate => candidate.id)
    );
  const [collisionChoices, setCollisionChoices] = useState<Record<string, EvidenceCollisionChoice>>(() =>
      Object.fromEntries(
        pending.collisionCandidates.map(candidate => [
          candidate.id,
          defaultEvidenceCollisionChoice(candidate.classification)
        ])
      )
    ),
    [collisionPreview, setCollisionPreview] = useState<{
      loading?: boolean;
      url?: string;
      filename?: string;
      path?: string;
      error?: string;
    }>({});
  const previewScreen = useRef<HTMLDivElement>(null);
  useFocusTrap(previewScreen, Boolean(collisionPreview.loading || collisionPreview.error || collisionPreview.url), () =>
    closeCollisionPreview()
  );
  const [cleanupView, setCleanupView] = useState<CleanupView>('menu'),
    [cleanupPage, setCleanupPage] = useState(0),
    [issueView, setIssueView] = useState<SyncIssueView>('menu'),
    [issuePage, setIssuePage] = useState(0),
    [reworkNamePage, setReworkNamePage] = useState(0),
    [matchedListPage, setMatchedListPage] = useState(0),
    [movingToNewSaars, setMovingToNewSaars] = useState(false);
  // Lookups built once per change instead of a search of every user and selection for each row.
  const userById = useMemo(() => new Map(pending.users.map(user => [user.id, user])), [pending.users]),
    approvedSet = useMemo(() => new Set(approved), [approved]),
    archiveSelectedSet = useMemo(() => new Set(archiveSelected), [archiveSelected]),
    matchedCandidates = useMemo(() => {
      const reactivating = new Set(pending.reactivationCandidates.map(item => item.candidateId));
      return pending.candidates.filter(candidate => !reactivating.has(candidate.id));
    }, [pending.candidates, pending.reactivationCandidates]),
    matchedPage = paginateItems(matchedCandidates, matchedListPage, matchedListPageSize);
  const collisionPreviewSequence = useRef(0);
  const moveToNewSaars = onMoveToNewSaars
    ? (items: SyncSaarReturn[]) => {
        setMovingToNewSaars(true);
        void onMoveToNewSaars(items).finally(() => setMovingToNewSaars(false));
      }
    : undefined;
  const system = pending.systems.find(s => s.id === pending.systemId),
    legacyMode = isLegacyImport(pending.mode),
    reviewState = useMemo(
      () => syncIdentityReviewState(discovered, pending.users, validEmail),
      [discovered, pending.users]
    ),
    selectedDiscovered = reviewState.selected,
    existingEmails = reviewState.existingEmails,
    discoveredEmailCounts = reviewState.selectedEmailCounts,
    validDiscovered = reviewState.valid;
  const automaticZipIds = automaticDatabaseCompressionCandidateIds(
      pending.zipCandidates,
      pending.candidates,
      approved,
      selectedDiscovered.map(item => item.record)
    ),
    automaticZipSet = new Set(automaticZipIds),
    effectiveZipSelected = Array.from(new Set([...zipSelected, ...automaticZipIds]));
  const eligibleArchiveIds = pending.archiveCandidates
      .filter(candidate => !candidate.requiresCandidateId || approvedSet.has(candidate.requiresCandidateId))
      .map(candidate => candidate.id),
    allArchivesSelected = eligibleArchiveIds.length > 0 && eligibleArchiveIds.every(id => archiveSelectedSet.has(id)),
    optionalZipIds = pending.zipCandidates
      .filter(candidate => !automaticZipSet.has(candidate.id))
      .map(candidate => candidate.id),
    allZipsSelected = optionalZipIds.length > 0 && optionalZipIds.every(id => zipSelected.includes(id)),
    allReworkSelected =
      pending.reworkCandidates.length > 0 &&
      pending.reworkCandidates.every(candidate => reworkSelected.includes(candidate.id));
  const newUserSaarCorrections = pending.reworkCandidates.filter(candidate =>
      filenameMatchesKind(candidate.filename, 'SAAR')
    ),
    timedOutFiles = pending.rejected.filter(syncRejectionTimedOut),
    rejectedFiles = pending.rejected.filter(item => !syncRejectionTimedOut(item)),
    collisionPage = paginateItems(pending.collisionCandidates, cleanupPage),
    reworkPage = paginateItems(pending.reworkCandidates, cleanupPage),
    saarReturns = pending.saarRequestReturns ?? [],
    saarReturnPage = paginateItems(saarReturns, cleanupPage),
    reworkMarkedReturns = reworkMarkedSaarReturns(saarReturns),
    archivePage = paginateItems(pending.archiveCandidates, cleanupPage),
    zipPage = paginateItems(pending.zipCandidates, cleanupPage),
    externalIssuePage = paginateItems(pending.externalSharedAdditions, issuePage),
    identityIssuePage = paginateItems(pending.identityConflicts, issuePage),
    contentIssuePage = paginateItems(pending.contentDuplicates, issuePage),
    saarIssuePage = paginateItems(newUserSaarCorrections, issuePage),
    unmatchedIssuePage = paginateItems(pending.unmatched, issuePage),
    bypassedIssuePage = paginateItems(timedOutFiles, issuePage),
    reworkNameFiles = rejectedFiles.filter(item => reworkNameOnlyRejection(item.reason)),
    otherRejectedFiles = rejectedFiles.filter(item => !reworkNameOnlyRejection(item.reason)),
    rejectedIssuePage = paginateItems(otherRejectedFiles, issuePage),
    reworkNameIssuePage = paginateItems(reworkNameFiles, reworkNamePage),
    reworkPageIds = reworkPage.items.map(candidate => candidate.id),
    archivePageIds = archivePage.items
      .filter(candidate => !candidate.requiresCandidateId || approvedSet.has(candidate.requiresCandidateId))
      .map(candidate => candidate.id),
    zipPageIds = zipPage.items.filter(candidate => !automaticZipSet.has(candidate.id)).map(candidate => candidate.id),
    allReworkPageSelected = reworkPageIds.length > 0 && reworkPageIds.every(id => reworkSelected.includes(id)),
    allArchivePageSelected = archivePageIds.length > 0 && archivePageIds.every(id => archiveSelectedSet.has(id)),
    allZipPageSelected = zipPageIds.length > 0 && zipPageIds.every(id => zipSelected.includes(id));
  useEffect(
    () => () => {
      if (collisionPreview.url) URL.revokeObjectURL(collisionPreview.url);
    },
    [collisionPreview.url]
  );
  useEffect(
    () => () => {
      collisionPreviewSequence.current++;
    },
    []
  );
  function toggleArchive(id: string, checked: boolean) {
    setArchiveSelected(current => (checked ? [...new Set([...current, id])] : current.filter(value => value !== id)));
  }
  function toggleAllArchives() {
    setArchiveSelected(current =>
      allArchivesSelected
        ? current.filter(id => !eligibleArchiveIds.includes(id))
        : [...new Set([...current, ...eligibleArchiveIds])]
    );
  }
  function togglePageArchives() {
    setArchiveSelected(current =>
      allArchivePageSelected
        ? current.filter(id => !archivePageIds.includes(id))
        : [...new Set([...current, ...archivePageIds])]
    );
  }
  function toggleZip(id: string, checked: boolean) {
    if (automaticZipSet.has(id)) return;
    setZipSelected(current => (checked ? [...new Set([...current, id])] : current.filter(value => value !== id)));
  }
  function toggleAllZips() {
    setZipSelected(current =>
      allZipsSelected
        ? current.filter(id => !optionalZipIds.includes(id))
        : [...new Set([...current, ...optionalZipIds])]
    );
  }
  function togglePageZips() {
    setZipSelected(current =>
      allZipPageSelected ? current.filter(id => !zipPageIds.includes(id)) : [...new Set([...current, ...zipPageIds])]
    );
  }
  function toggleRework(id: string, checked: boolean) {
    setReworkSelected(current => (checked ? [...new Set([...current, id])] : current.filter(value => value !== id)));
  }
  function toggleAllRework() {
    const ids = pending.reworkCandidates.map(candidate => candidate.id);
    setReworkSelected(allReworkSelected ? [] : ids);
  }
  function togglePageRework() {
    setReworkSelected(current =>
      allReworkPageSelected
        ? current.filter(id => !reworkPageIds.includes(id))
        : [...new Set([...current, ...reworkPageIds])]
    );
  }
  function toggleReactivation(item: ReactivationCandidate, checked: boolean) {
    setReactivationApproved(current =>
      checked ? [...new Set([...current, item.userId])] : current.filter(id => id !== item.userId)
    );
    setApproved(current =>
      checked ? [...new Set([...current, item.candidateId])] : current.filter(id => id !== item.candidateId)
    );
  }
  function setCollisionChoice(id: string, keep: EvidenceCollisionChoice) {
    setCollisionChoices(current => ({...current, [id]: keep}));
  }
  function closeCollisionPreview() {
    collisionPreviewSequence.current++;
    setCollisionPreview({});
  }
  async function showCollisionPreview(item: ScannedEvidence) {
    const sequence = ++collisionPreviewSequence.current,
      target = reservePdfPreviewWindow(item.filename);
    if (!target) setCollisionPreview({loading: true, filename: item.filename, path: item.path});
    try {
      const {bytes} = await readEvidencePayload(item.ref, undefined, 30000, item.filename),
        inspected = inspectEvidenceBytes(item.filename, bytes);
      await validateReadableOrStrictEncryptedEvidence(inspected, item.filename, item.path, pending.handle.name);
      const copy = new Uint8Array(inspected.pdfBytes.byteLength);
      copy.set(inspected.pdfBytes);
      const url = URL.createObjectURL(new Blob([copy], {type: 'application/pdf'}));
      if (collisionPreviewSequence.current !== sequence) {
        URL.revokeObjectURL(url);
        return;
      }
      if (target && openPdfInReservedWindow(target, url)) {
        setCollisionPreview({});
        return;
      }
      setCollisionPreview({url, filename: item.filename, path: item.path});
    } catch (error) {
      const reported = await reportOperationalError(
        `Collision preview failed for ${item.filename}.`,
        error,
        pending.systemId,
        {fallback: 'The selected collision file could not be previewed.'}
      );
      if (collisionPreviewSequence.current === sequence && !showPdfPreviewWindowError(target, reported.message))
        setCollisionPreview({filename: item.filename, path: item.path, error: reported.message});
    }
  }
  function selectCleanupView(view: Exclude<CleanupView, 'menu'>) {
    setCleanupView(view);
    setCleanupPage(0);
  }
  function selectIssueView(view: Exclude<SyncIssueView, 'menu'>) {
    setIssueView(view);
    setIssuePage(0);
  }
  const collisionResolutions = Object.entries(collisionChoices)
      .filter(([id, keep]) => keep !== 'defer' && pending.collisionCandidates.some(candidate => candidate.id === id))
      .map(([id, keep]) => ({id, keep}) as CollisionResolution),
    updateCount = approved.length + selectedDiscovered.length + pending.disabledStatusUpdates.length,
    cleanupCount =
      archiveSelected.length + effectiveZipSelected.length + reworkSelected.length + collisionResolutions.length,
    actionLabel = cleanupCount
      ? updateCount
        ? 'Apply Verified Updates and Run Clean Up'
        : 'Run Selected Clean Up Actions'
      : updateCount
        ? 'Apply Verified Updates'
        : 'Finish Review',
    hasCleanup =
      pending.archiveCandidates.length > 0 ||
      pending.zipCandidates.length > 0 ||
      pending.reworkCandidates.length > 0 ||
      saarReturns.length > 0 ||
      pending.collisionCandidates.length > 0,
    hasIssues =
      pending.identityConflicts.length > 0 ||
      pending.contentDuplicates.length > 0 ||
      newUserSaarCorrections.length > 0 ||
      pending.unmatched.length > 0 ||
      pending.rejected.length > 0;
  return (
    <>
      <p className="eyebrow">Sync</p>
      <h2>Review Sync Results</h2>
      <div className="message-actions">
        <button
          type="button"
          disabled={busy}
          onClick={() => window.dispatchEvent(new Event('tracker:start-another-sync'))}
        >
          Start Another Sync
        </button>
      </div>
      <div className="audit-summary sync-summary">
        <span>
          <b>{pending.scanned}</b>Files Scanned
        </span>
        <span>
          <b>{pending.validated}</b>New or Changed, Validated
        </span>
        <span>
          <b>{pending.unchanged}</b>Unchanged, Skipped
        </span>
        <span>
          <b>{pending.ignored}</b>Not a Document, Ignored
        </span>
      </div>
      <p className="hint">
        <b>{syncModeLabel(pending.mode)}</b> of {system?.name ?? 'the selected system'} finished in{' '}
        {pending.scanDurationMs < 1000 ? 'under a second' : `${(pending.scanDurationMs / 1000).toFixed(1)} seconds`}.
      </p>
      <details className="hint sync-rules">
        <summary>How Sync Checked These Files</summary>Sync checked loose files at the top level of each organization it
        covered, plus the active document-type folders and REWORK files. It accepts only readable PDFs and ZIPs that
        hold exactly one readable PDF. A supporting document of any past date can propose a new user, with SAAR and
        Official Email marked Missing. A PDF whose name does not pass the file name check can propose the person its
        name begins with; no document is recorded for that person and the proposal starts unselected.{' '}
        {legacyMode
          ? 'Legacy Import also accepted looser filenames, read SAAR fields from the PDF when a filename fell short, and rechecked every REWORK file.'
          : pending.fullRescan
            ? 'Daily Sync with Full Rescan standardized recognizable filenames and checked every file again, including REWORK files that had not changed.'
            : 'Daily Sync standardized recognizable filenames and read new or changed PDFs to help rename them. REWORK files that had not changed were not checked again.'}
      </details>
      {pending.disabledStatusUpdates.length > 0 && (
        <>
          <h3>Disabled Accounts Detected from SAAR History</h3>
          <p className="hint">
            Each user&apos;s newest dated SAAR decides this. These users are marked Disabled when you apply this review.
            An older disabled SAAR never overrides a newer active one, and a newer active SAAR never re-enables a
            disabled user on its own.
          </p>
          <div className="unmatched-list">
            {pending.disabledStatusUpdates.map(item => (
              <small key={item.userId}>
                {item.userLabel} · {item.filename}
              </small>
            ))}
          </div>
        </>
      )}
      {preflightArchivedProposals.length > 0 && (
        <>
          <h3>DISABLED SAARs {pending.fullRescan ? 'Going to the SAAR Archive' : 'Already Archived'}</h3>
          <p className="hint">
            {pending.fullRescan
              ? 'This Full Rescan moves these DISABLED SAARs to the SAAR Archive; those on the system folder can wait for the next Commit. Apply this review to disable each user or add the disabled user. Later Syncs do not read the SAAR Archive and will not offer a SAAR that is in it.'
              : 'This Sync moved these DISABLED SAARs to the SAAR Archive before this review. Apply this review to disable each user or add the disabled user. Later Syncs do not read the SAAR Archive and will not offer these again.'}
          </p>
          <div className="unmatched-list">
            {preflightArchivedProposals.map(filename => (
              <small key={filename}>{filename}</small>
            ))}
          </div>
        </>
      )}
      {pending.reactivationCandidates.length > 0 && (
        <>
          <h3>Re-enable Approval Required</h3>
          <p className="hint">
            Sync found an active SAAR dated after this user&apos;s recorded disabled SAAR. The user stays Disabled
            unless you select Approve Re-enable. Other documents are handled separately and may still update this
            user&apos;s compliance dates.
          </p>
          <div className="sync-review-list">
            {pending.reactivationCandidates.map(item => (
              <label key={item.userId}>
                <input
                  type="checkbox"
                  checked={reactivationApproved.includes(item.userId)}
                  onChange={event => toggleReactivation(item, event.target.checked)}
                />
                <span>
                  <strong>Approve Re-enable · {item.userLabel}</strong>
                  <small>
                    {item.filename}
                    <br />
                    Active SAAR Date: {item.activeDate} · Recorded Disabled Date: {item.disabledDate}
                  </small>
                </span>
              </label>
            ))}
          </div>
        </>
      )}
      {hasCleanup && (
        <>
          <h3>Clean Up Actions</h3>
          <p className="cleanup-menu-hint">
            Choose an action below to see its list (20 files a page). Sync has not moved, zipped or deleted any of these
            files.
          </p>
          <div className="cleanup-action-menu" role="tablist" aria-label="Clean Up Actions">
            <button
              type="button"
              role="tab"
              aria-selected={cleanupView === 'collision'}
              className={cleanupView === 'collision' ? 'active' : ''}
              disabled={!pending.collisionCandidates.length}
              onClick={() => selectCleanupView('collision')}
            >
              <strong>File Collisions</strong>
              <span>
                {pending.collisionCandidates.length} Review Item{pending.collisionCandidates.length === 1 ? '' : 's'}
              </span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={cleanupView === 'rework'}
              className={cleanupView === 'rework' ? 'active' : ''}
              disabled={!pending.reworkCandidates.length}
              onClick={() => selectCleanupView('rework')}
            >
              <strong>Rework Corrections</strong>
              <span>
                {pending.reworkCandidates.length} File{pending.reworkCandidates.length === 1 ? '' : 's'}
              </span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={cleanupView === 'saar'}
              className={cleanupView === 'saar' ? 'active' : ''}
              disabled={!saarReturns.length}
              onClick={() => selectCleanupView('saar')}
            >
              <strong>Belongs to an open SAAR request</strong>
              <span>
                {saarReturns.length} File{saarReturns.length === 1 ? '' : 's'} to Leave
              </span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={cleanupView === 'archive'}
              className={cleanupView === 'archive' ? 'active' : ''}
              disabled={!pending.archiveCandidates.length}
              onClick={() => selectCleanupView('archive')}
            >
              <strong>Duplicate or Superseded</strong>
              <span>
                {pending.archiveCandidates.length} File{pending.archiveCandidates.length === 1 ? '' : 's'} to Archive
              </span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={cleanupView === 'zip'}
              className={cleanupView === 'zip' ? 'active' : ''}
              disabled={!pending.zipCandidates.length}
              onClick={() => selectCleanupView('zip')}
            >
              <strong>ZIP Loose PDFs</strong>
              <span>
                {pending.zipCandidates.length} File{pending.zipCandidates.length === 1 ? '' : 's'}
              </span>
            </button>
          </div>
        </>
      )}
      {hasCleanup && cleanupView === 'menu' && (
        <p className="cleanup-menu-hint">
          Select File Collisions, Rework Corrections, Duplicate or Superseded, or ZIP Loose PDFs to review that list.
        </p>
      )}
      {cleanupView === 'collision' && pending.collisionCandidates.length > 0 && (
        <>
          <h3>File Collisions</h3>
          <p className="hint">
            Each incoming file below would take a filename or location (including its ZIP name) already in use. It needs
            review; it is not rejected. Exact duplicates are preset to keep the organized copy and archive the incoming
            copy. Other pairs start at Defer Decision; open both PDFs before you choose which copy to keep. Neither file
            is overwritten or deleted.
          </p>
          <div className="collision-list">
            {collisionPage.items.map(candidate => {
              const choice = collisionChoices[candidate.id],
                exact = candidate.classification === 'Exact Duplicate';
              return (
                <article
                  className={candidate.classification === 'Same-Name Conflict' ? 'conflict' : ''}
                  key={candidate.id}
                >
                  <div className="collision-heading">
                    <strong>
                      {candidate.kind} · {candidate.classification}
                    </strong>
                    <span className={`status ${exact ? 'current' : 'due'}`}>{exact ? 'Exact Match' : 'Review'}</span>
                  </div>
                  <small>
                    {candidate.stage}
                    <br />
                    Destination: {candidate.targetPath}
                    {candidate.classification !== 'Hash Unavailable' ? (
                      <>
                        <br />
                        {exact ? 'Same content as the organized copy' : 'Different content'}
                      </>
                    ) : (
                      candidate.hashError && (
                        <>
                          <br />
                          Could not compare: {candidate.hashError}
                        </>
                      )
                    )}
                  </small>
                  <div className="collision-files">
                    <section>
                      <b>Incoming Copy</b>
                      <span>{candidate.incoming.path}</span>
                      <button type="button" onClick={() => void showCollisionPreview(candidate.incoming)}>
                        Open Incoming PDF
                      </button>
                    </section>
                    <section>
                      <b>Already Organized Copy</b>
                      <span>{candidate.existing.path}</span>
                      <button type="button" onClick={() => void showCollisionPreview(candidate.existing)}>
                        Open Organized PDF
                      </button>
                    </section>
                  </div>
                  {exact ? (
                    <label className="collision-exact">
                      <input
                        type="checkbox"
                        checked={choice === 'existing'}
                        onChange={event =>
                          setCollisionChoice(candidate.id, event.target.checked ? 'existing' : 'defer')
                        }
                      />
                      <span>Keep the Organized Copy and Archive the Incoming Copy</span>
                    </label>
                  ) : (
                    <div
                      className="collision-choice"
                      role="radiogroup"
                      aria-label={`Authoritative copy for ${candidate.incoming.filename}`}
                    >
                      <label>
                        <input
                          type="radio"
                          name={`collision-${candidate.id}`}
                          checked={choice === 'defer'}
                          onChange={() => setCollisionChoice(candidate.id, 'defer')}
                        />
                        Defer Decision
                      </label>
                      <label>
                        <input
                          type="radio"
                          name={`collision-${candidate.id}`}
                          checked={choice === 'existing'}
                          onChange={() => setCollisionChoice(candidate.id, 'existing')}
                        />
                        Keep Organized Copy
                      </label>
                      <label>
                        <input
                          type="radio"
                          name={`collision-${candidate.id}`}
                          checked={choice === 'incoming'}
                          onChange={() => setCollisionChoice(candidate.id, 'incoming')}
                        />
                        Use Incoming Copy
                      </label>
                    </div>
                  )}
                </article>
              );
            })}
          </div>
          <CleanupPagination {...collisionPage} onPage={setCleanupPage} />
          {(collisionPreview.loading || collisionPreview.error || collisionPreview.url) && (
            <div
              className="collision-preview-overlay"
              onMouseDown={event => {
                if (event.target === event.currentTarget) closeCollisionPreview();
              }}
            >
              <div
                ref={previewScreen}
                tabIndex={-1}
                className="collision-preview-dialog"
                role="dialog"
                aria-modal="true"
                aria-label={`PDF Preview: ${collisionPreview.filename ?? 'Document'}`}
              >
                <div className="collision-preview-heading">
                  <div>
                    <strong>{collisionPreview.filename}</strong>
                    <small>{collisionPreview.path}</small>
                  </div>
                  <button type="button" onClick={closeCollisionPreview}>
                    Close Preview
                  </button>
                </div>
                {collisionPreview.loading && <div className="empty">Opening and validating the selected PDF…</div>}
                {collisionPreview.error && <p className="restore-warning">{collisionPreview.error}</p>}
                {collisionPreview.url && (
                  <iframe
                    className="evidence-frame"
                    title={`${collisionPreview.filename} collision preview`}
                    src={`${collisionPreview.url}#view=FitH`}
                  />
                )}
              </div>
            </div>
          )}
        </>
      )}
      {cleanupView === 'rework' && pending.reworkCandidates.length > 0 && (
        <>
          <h3>Rework Corrections</h3>
          <p className="hint">
            Select files that need correcting. Each stays in its organization folder with REWORK_ added to the front of
            its name
            {isPortableRoot(pending.handle) && '; a PDF on the system folder gets that name at the next Commit'}. A
            selected ZIP is unzipped to a REWORK_ PDF; the ZIP is{' '}
            {isPortableRoot(pending.handle) ? 'kept' : 'removed only after that PDF passes its SHA-256 check'}. Fix the
            file and its name (REWORK_ can stay). Once the name meets every naming rule, a later Sync removes REWORK_,
            files the document and matches it automatically. A PDF listed here only because its name was refused starts
            unselected; a ZIP with an invalid name starts selected.
          </p>
          <div className="message-actions">
            <button onClick={togglePageRework}>{allReworkPageSelected ? 'Clear Page' : 'Select All on Page'}</button>
            <button onClick={toggleAllRework}>{allReworkSelected ? 'Clear All Files' : 'Select All Files'}</button>
          </div>
          <div className="sync-review-list">
            {reworkPage.items.map(candidate => {
              const destination = organizationCleanupDirectory(candidate.path, pending.handle.name, 'Rework').path,
                output = candidate.filename.toLowerCase().endsWith('.zip')
                  ? candidate.filename.toLowerCase().endsWith('.pdf.zip')
                    ? withReworkMarker(candidate.filename.slice(0, -4))
                    : 'REWORK_ + embedded PDF name'
                  : withReworkMarker(candidate.filename);
              return (
                <label key={candidate.id}>
                  <input
                    type="checkbox"
                    checked={reworkSelected.includes(candidate.id)}
                    onChange={event => toggleRework(candidate.id, event.target.checked)}
                  />
                  <span>
                    <strong>{candidate.filename}</strong>
                    <small>
                      {candidate.reason}
                      <br />
                      Destination: {destination}/{output}
                    </small>
                  </span>
                </label>
              );
            })}
          </div>
          <CleanupPagination {...reworkPage} onPage={setCleanupPage} />
        </>
      )}
      {cleanupView === 'saar' && saarReturns.length > 0 && (
        <>
          <h3>Belongs to an open SAAR request</h3>
          <p className="hint">
            These files match an open SAAR request, so Sync does not offer them for REWORK. Sync leaves them where they
            are: it does not rename, archive or mark them REWORK. To add one to its request, open SAAR Requests and
            choose Add Returned SAARs.
            {moveToNewSaars &&
              " Move to New SAARs Folder moves a file on this computer into its organization's New SAARs folder in the local copy, where Sync no longer lists it; Add Returned SAARs can still pick it from there. The message after the move names each file as it is now called. Nothing is deleted, and the New SAARs folder is never published."}
          </p>
          {moveToNewSaars && reworkMarkedReturns.length > 0 && (
            <p className="hint">
              {syncSaarReworkHint(reworkMarkedReturns.length)}{' '}
              <button
                type="button"
                disabled={busy || movingToNewSaars}
                onClick={() => moveToNewSaars(reworkMarkedReturns)}
              >
                Move {reworkMarkedReturns.length === 1 ? 'It' : `All ${reworkMarkedReturns.length}`} to New SAARs Folder
              </button>
            </p>
          )}
          <div className="sync-review-list">
            {saarReturnPage.items.map(item => (
              <label key={item.id}>
                <input type="checkbox" checked={false} disabled readOnly aria-label="Leave for SAAR Requests" />
                <span>
                  <strong>{item.filename}</strong>
                  <small>
                    {syncSaarReturnDetail(item)}
                    <br />
                    Leave for SAAR Requests · {item.path}
                  </small>
                  {moveToNewSaars && syncSaarReturnMovable(item) && (
                    <button
                      type="button"
                      disabled={busy || movingToNewSaars}
                      onClick={event => {
                        event.preventDefault();
                        moveToNewSaars([item]);
                      }}
                    >
                      Move to New SAARs Folder
                    </button>
                  )}
                </span>
              </label>
            ))}
          </div>
          <CleanupPagination {...saarReturnPage} onPage={setCleanupPage} />
        </>
      )}
      {cleanupView === 'archive' && pending.archiveCandidates.length > 0 && (
        <>
          <h3>Duplicate or Superseded Files</h3>
          <p className="hint">
            Select duplicate or superseded files to move into their organization&apos;s Archive folder. Only a file with
            a full, valid date can be archived; a file with a missing, year-only or invalid date stays a Rework
            correction and is never archived by a guessed date. Archived files stay available to review or delete by
            hand.
          </p>
          <div className="message-actions">
            <button onClick={togglePageArchives}>{allArchivePageSelected ? 'Clear Page' : 'Select All on Page'}</button>
            <button onClick={toggleAllArchives}>{allArchivesSelected ? 'Clear All Files' : 'Select All Files'}</button>
          </div>
          <div className="sync-review-list">
            {archivePage.items.map(candidate => {
              const user = userById.get(candidate.userId),
                enabled = !candidate.requiresCandidateId || approvedSet.has(candidate.requiresCandidateId),
                destination = organizationCleanupDirectory(candidate.path, pending.handle.name, 'Archive').path,
                bucket = candidate.retentionDisposition === 'Superseded' ? 'Superseded' : 'YYYY-MM-DD';
              return (
                <label key={candidate.id}>
                  <input
                    type="checkbox"
                    disabled={!enabled}
                    checked={archiveSelectedSet.has(candidate.id)}
                    onChange={event => toggleArchive(candidate.id, event.target.checked)}
                  />
                  <span>
                    <strong>
                      {user ? `${user.last}, ${user.first} · ` : ''}
                      {candidate.kind}
                    </strong>
                    <small>
                      {candidate.filename}
                      {candidate.reason && (
                        <>
                          <br />
                          {candidate.reason}
                        </>
                      )}
                      <br />
                      Current File: {candidate.currentFilename}
                      <br />
                      Destination: {destination}/{bucket}/{candidate.filename}
                      {enabled ? '' : ' · Approve the Newer Current File First'}
                    </small>
                  </span>
                </label>
              );
            })}
          </div>
          <CleanupPagination {...archivePage} onPage={setCleanupPage} />
        </>
      )}
      {cleanupView === 'zip' && pending.zipCandidates.length > 0 && (
        <>
          <h3>ZIP Loose PDFs</h3>
          <p className="hint">
            A loose PDF whose update or new user you approve is zipped automatically; its box cannot be cleared. Zipping
            other loose PDFs is optional. REWORK files and Archive folders are left out. Each new ZIP is checked before
            its PDF is deleted; if the check fails, the PDF is left unchanged.
          </p>
          <div className="message-actions">
            <button disabled={!zipPageIds.length} onClick={togglePageZips}>
              {allZipPageSelected ? 'Clear Optional Files on Page' : 'Select All Optional Files on Page'}
            </button>
            <button disabled={!optionalZipIds.length} onClick={toggleAllZips}>
              {allZipsSelected ? 'Clear All Optional Files' : 'Select All Optional Files'}
            </button>
          </div>
          <div className="sync-review-list">
            {zipPage.items.map(candidate => {
              const automatic = automaticZipSet.has(candidate.id);
              return (
                <label key={candidate.id}>
                  <input
                    type="checkbox"
                    disabled={automatic}
                    checked={automatic || zipSelected.includes(candidate.id)}
                    onChange={event => toggleZip(candidate.id, event.target.checked)}
                  />
                  <span>
                    <strong>{candidate.filename}</strong>
                    <small>
                      {candidate.path}
                      <br />
                      Result: {candidate.filename}.zip
                      {automatic && (
                        <>
                          <br />
                          Automatic: you approved this PDF for a user record.
                        </>
                      )}
                    </small>
                  </span>
                </label>
              );
            })}
          </div>
          <CleanupPagination {...zipPage} onPage={setCleanupPage} />
        </>
      )}
      {hasIssues && (
        <>
          <h3>Sync Issues and Warnings</h3>
          <p className="cleanup-menu-hint">Choose a category to review (20 entries a page).</p>
          <div className="cleanup-action-menu" role="tablist" aria-label="Sync Issues and Warnings">
            <button
              type="button"
              role="tab"
              aria-selected={issueView === 'identity'}
              className={issueView === 'identity' ? 'active' : ''}
              disabled={!pending.identityConflicts.length}
              onClick={() => selectIssueView('identity')}
            >
              <strong>Identity Conflicts</strong>
              <span>{pending.identityConflicts.length}</span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={issueView === 'content'}
              className={issueView === 'content' ? 'active' : ''}
              disabled={!pending.contentDuplicates.length}
              onClick={() => selectIssueView('content')}
            >
              <strong>Duplicate Content</strong>
              <span>{pending.contentDuplicates.length}</span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={issueView === 'saar'}
              className={issueView === 'saar' ? 'active' : ''}
              disabled={!newUserSaarCorrections.length}
              onClick={() => selectIssueView('saar')}
            >
              <strong>SAAR Corrections</strong>
              <span>{newUserSaarCorrections.length}</span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={issueView === 'unmatched'}
              className={issueView === 'unmatched' ? 'active' : ''}
              disabled={!pending.unmatched.length}
              onClick={() => selectIssueView('unmatched')}
            >
              <strong>Unmatched Documents</strong>
              <span>{pending.unmatched.length}</span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={issueView === 'bypassed'}
              className={issueView === 'bypassed' ? 'active' : ''}
              disabled={!timedOutFiles.length}
              onClick={() => selectIssueView('bypassed')}
            >
              <strong>Timed Out / Bypassed</strong>
              <span>{timedOutFiles.length}</span>
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={issueView === 'rejected'}
              className={issueView === 'rejected' ? 'active' : ''}
              disabled={!rejectedFiles.length}
              onClick={() => selectIssueView('rejected')}
            >
              <strong>Rejected Files</strong>
              <span>{rejectedFiles.length}</span>
            </button>
          </div>
        </>
      )}
      {pending.externalSharedAdditions.length > 0 && (
        <>
          <h3>Files Added Outside R.A.P.T.O.R.</h3>
          <p className="restore-warning">
            These files were found directly in the system folder without a matching R.A.P.T.O.R. Commit receipt. They
            were preserved and validated, but the operator should confirm who added them and whether they belong in the
            system record.
          </p>
          <div className="unmatched-list">
            {externalIssuePage.items.map(item => (
              <small key={item.path}>
                {item.filename} · {item.path}
              </small>
            ))}
          </div>
          <CleanupPagination {...externalIssuePage} onPage={setIssuePage} />
        </>
      )}
      {hasIssues && issueView === 'menu' && (
        <p className="cleanup-menu-hint">
          Select a category above to see its details. System folder additions are always listed above.
        </p>
      )}
      {issueView === 'identity' && pending.identityConflicts.length > 0 && (
        <>
          <h3>Identity Conflicts</h3>
          <p className="hint">
            Sync could not settle who these records or files belong to, so it did not use them. Each item says what was
            found. Fix the duplicate or conflicting records, then run Sync again.
          </p>
          <div className="reconciliation-list">
            {identityIssuePage.items.map((conflict, index) => (
              <article className="high" key={`${conflict.identity}:${issuePage}:${index}`}>
                <div>
                  <strong>{conflict.identity}</strong>
                  <span className="status overdue">Blocked</span>
                </div>
                <p>{conflict.detail}</p>
                <small>{conflict.files.join(' · ')}</small>
              </article>
            ))}
          </div>
          <CleanupPagination {...identityIssuePage} onPage={setIssuePage} />
        </>
      )}
      {issueView === 'content' && pending.contentDuplicates.length > 0 && (
        <>
          <h3>Duplicate PDF Content Warning</h3>
          <p className="hint">
            These files hold an identical PDF, even where the filename or ZIP differs. Check them before you approve any
            move.
          </p>
          <div className="reconciliation-list">
            {contentIssuePage.items.map(group => (
              <article className="medium" key={group.sha256}>
                <div>
                  <strong>{group.files.length} Identical PDF Copies</strong>
                  <span className="status due">Review</span>
                </div>
                <small>{group.files.map(file => file.path).join(' · ')}</small>
              </article>
            ))}
          </div>
          <CleanupPagination {...contentIssuePage} onPage={setIssuePage} />
        </>
      )}
      <h3>New Users Found in Documents</h3>
      <SyncIdentityReview
        items={discovered}
        users={pending.users}
        existingEmails={existingEmails}
        selectedEmailCounts={discoveredEmailCounts}
        onChange={(id, update) => setDiscovered(current => current.map(item => (item.id === id ? update(item) : item)))}
      />
      {issueView === 'saar' && newUserSaarCorrections.length > 0 && (
        <>
          <h3>New-User SAARs Requiring Correction</h3>
          <p className="hint">
            Each of these SAARs failed a check needed to add a new user; the reason is shown. The SAAR is not recorded
            until it is corrected. A person named at the start of its file name can still be proposed under New Users
            Found in Documents, with SAAR Missing.
          </p>
          <div className="unmatched-list">
            {saarIssuePage.items.map(candidate => (
              <small key={candidate.id}>
                {candidate.filename} · {candidate.reason}
              </small>
            ))}
          </div>
          <CleanupPagination {...saarIssuePage} onPage={setIssuePage} />
        </>
      )}
      <h3>Matched Document Updates</h3>
      <div className="sync-review-list">
        {matchedPage.items.map(candidate => {
          const user = userById.get(candidate.userId),
            accountUpdate = candidate.roles
              ? ` · Account: ${candidate.roles.join(', ')}${candidate.privilegedTypes?.length ? ` (${candidate.privilegedTypes.map(type => `_${type}`).join(', ')})` : ''}`
              : '';
          return (
            <label key={candidate.id}>
              <input
                type="checkbox"
                checked={approvedSet.has(candidate.id)}
                onChange={e => {
                  setApproved(current =>
                    e.target.checked ? [...current, candidate.id] : current.filter(id => id !== candidate.id)
                  );
                  if (!e.target.checked)
                    setArchiveSelected(current =>
                      current.filter(
                        id =>
                          !pending.archiveCandidates.some(
                            archive => archive.id === id && archive.requiresCandidateId === candidate.id
                          )
                      )
                    );
                }}
              />
              <span>
                <strong>
                  Matched User Record: {user?.last}, {user?.first} · {user?.organization} ·{' '}
                  {user?.email || 'Official Email Missing'} · {candidate.kind}
                </strong>
                <small>
                  {candidate.filename}
                  {candidate.organization ? ` · Organization: ${candidate.organization}` : ''}
                  {candidate.email ? ` · Official Email Detected: ${candidate.email}` : ''}
                  {accountUpdate}
                </small>
                {candidate.contentChanged && (
                  <small className="sync-content-changed">{changedSinceRecordedLabel}</small>
                )}
                {candidate.committedNamesake && (
                  <small className="sync-content-changed">
                    {committedNamesakeLabel(candidate.committedNamesake.recordedFilename)}
                  </small>
                )}
                {inProgressSaarCandidate(candidate, inProgressUserIds) && (
                  <small className="sync-content-changed">{inProgressSaarLabel}</small>
                )}
              </span>
              <Status kind={candidate.kind} value={candidate.status} />
            </label>
          );
        })}
        {matchedCandidates.length === 0 && <div className="empty">No new matched document updates were found.</div>}
      </div>
      {matchedPage.pageCount > 1 && <CleanupPagination {...matchedPage} onPage={setMatchedListPage} />}
      {issueView === 'unmatched' && pending.unmatched.length > 0 && (
        <>
          <h3>Unmatched Supporting Documents</h3>
          <p className="hint">
            These files match no user record, and Sync did not propose a new user for one of these reasons: a file for
            the same person is in File Collisions, the Official Email on the person&apos;s SAAR is in Identity
            Conflicts, or the person was deleted and Commit has not archived the files yet. Settle the item or Commit,
            then run the same kind of Sync again.
          </p>
          <div className="unmatched-list">
            {unmatchedIssuePage.items.map((filename, index) => {
              const identity = identityFromFilename(filename);
              return (
                <small key={`${filename}:${issuePage}:${index}`}>
                  {filename}
                  {identity
                    ? ` · No User Record for Last Name: ${identity.last}; First Name: ${identity.first}`
                    : ' · Last_First Identity Could Not Be Read'}
                </small>
              );
            })}
          </div>
          <CleanupPagination {...unmatchedIssuePage} onPage={setIssuePage} />
        </>
      )}
      {issueView === 'bypassed' && timedOutFiles.length > 0 && (
        <>
          <h3>Timed Out or Bypassed Files</h3>
          <p className="hint">
            Network delay or a per-file safety limit stopped these files before their checks finished. They were not
            added to the records. Check the path, then run Sync for that organization only to try them again.
          </p>
          <div className="unmatched-list">
            {bypassedIssuePage.items.map((item, index) => (
              <small key={`${item.filename}:${item.reason}:${issuePage}:${index}`}>
                {item.filename} · {item.path ?? 'Path unavailable'} · {item.reason}
              </small>
            ))}
          </div>
          <CleanupPagination {...bypassedIssuePage} onPage={setIssuePage} />
        </>
      )}
      {issueView === 'rejected' && rejectedFiles.length > 0 && (
        <>
          <h3>Rejected Files</h3>
          {otherRejectedFiles.length > 0 && (
            <>
              <p className="hint">
                Rejected files are not added to the records. Replace them with a readable PDF or a safe ZIP containing
                exactly one PDF.
              </p>
              <div className="unmatched-list">
                {rejectedIssuePage.items.map((item, index) => (
                  <small key={`${item.filename}:${item.reason}:${issuePage}:${index}`}>
                    {item.filename} · {item.reason}
                  </small>
                ))}
              </div>
              <CleanupPagination {...rejectedIssuePage} onPage={setIssuePage} />
            </>
          )}
          {reworkNameFiles.length > 0 && (
            <>
              <h4>REWORK Files Refused For Their Names</h4>
              <p className="hint">
                These files were refused for their names, not their contents. Each keeps its REWORK marker and is not
                added to the records until the name after the marker passes the file name check. A name that passes has
                the form Last_First_(ORG)_Document_DDMMMYYYY, with a document type the app recognises and a date that is
                not in the future. Rename the file, then run Sync again.
              </p>
              <div className="unmatched-list">
                {reworkNameIssuePage.items.map((item, index) => (
                  <small key={`${item.filename}:${reworkNamePage}:${index}`}>
                    {item.path?.replaceAll('\\', '/').split('/').pop() ?? item.filename} · {item.reason}
                  </small>
                ))}
              </div>
              <CleanupPagination {...reworkNameIssuePage} onPage={setReworkNamePage} />
            </>
          )}
        </>
      )}
      <div className="dialog-actions">
        <button
          className="primary full"
          disabled={!validDiscovered || busy}
          onClick={() =>
            onApply(
              approved,
              reactivationApproved,
              selectedDiscovered,
              archiveSelected,
              effectiveZipSelected,
              reworkSelected,
              collisionResolutions
            )
          }
        >
          {busy ? 'Finishing Review…' : actionLabel}
        </button>
      </div>
    </>
  );
}
