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
import {withReworkMarker} from '../rework-marker';
import {reportOperationalError} from '../storage-session';
import {readEvidencePayload} from '../evidence-storage';
import {syncRejectionTimedOut, validEmail} from '../page-helpers';
import {CleanupPagination} from './CleanupPagination';
import {useFocusTrap} from './useFocusTrap';

export type CleanupView = 'menu' | 'collision' | 'rework' | 'archive' | 'zip';
export type SyncIssueView = 'menu' | 'identity' | 'content' | 'saar' | 'unmatched' | 'bypassed' | 'rejected';
export function SyncReview({
  pending,
  busy,
  onApply
}: {
  pending: PendingSync;
  busy: boolean;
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
  const reactivationCandidateIdSet = new Set(pending.reactivationCandidates.map(item => item.candidateId)),
    [approved, setApproved] = useState<string[]>(
      pending.candidates
        .filter(candidate => !reactivationCandidateIdSet.has(candidate.id))
        .map(candidate => candidate.id)
    ),
    [reactivationApproved, setReactivationApproved] = useState<string[]>([]);
  const [discovered, setDiscovered] = useState<ReviewedSyncNewUser[]>(
    pending.newUsers.map(item => ({
      ...item,
      included: true,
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
    [matchedListPage, setMatchedListPage] = useState(0);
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
    archivePage = paginateItems(pending.archiveCandidates, cleanupPage),
    zipPage = paginateItems(pending.zipCandidates, cleanupPage),
    externalIssuePage = paginateItems(pending.externalSharedAdditions, issuePage),
    identityIssuePage = paginateItems(pending.identityConflicts, issuePage),
    contentIssuePage = paginateItems(pending.contentDuplicates, issuePage),
    saarIssuePage = paginateItems(newUserSaarCorrections, issuePage),
    unmatchedIssuePage = paginateItems(pending.unmatched, issuePage),
    bypassedIssuePage = paginateItems(timedOutFiles, issuePage),
    rejectedIssuePage = paginateItems(rejectedFiles, issuePage),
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
      pending.collisionCandidates.length > 0,
    hasIssues =
      pending.identityConflicts.length > 0 ||
      pending.contentDuplicates.length > 0 ||
      newUserSaarCorrections.length > 0 ||
      pending.unmatched.length > 0 ||
      pending.rejected.length > 0;
  return (
    <>
      <p className="eyebrow">Manual Verification Required</p>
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
          <b>{pending.ignored}</b>Not Evidence, Ignored
        </span>
      </div>
      <p className="hint">
        <b>{syncModeLabel(pending.mode)}</b> of {system?.name ?? 'the selected system'} finished in{' '}
        {pending.scanDurationMs < 1000 ? 'under a second' : `${(pending.scanDurationMs / 1000).toFixed(1)} seconds`}.
      </p>
      <details className="hint sync-rules">
        <summary>How Sync checked these files</summary>Loose files at the top level of every in-scope organization are
        evaluated along with active document-type folders and REWORK files. Only readable PDFs and ZIP files containing
        exactly one readable PDF are accepted. Same-year supporting evidence may propose a user with SAAR and Official
        Email marked Missing.{' '}
        {legacyMode
          ? 'Historical recovery was enabled, including tolerant filename normalization, bounded SAAR field fallback, and complete REWORK revalidation.'
          : 'The fast path normalized recognizable filenames and applied PDF-assisted renaming to new or changed files. Unchanged REWORK files remained cached.'}
      </details>
      {pending.disabledStatusUpdates.length > 0 && (
        <>
          <h3>Disabled Accounts Detected from SAAR History</h3>
          <p className="hint">
            The newest dated SAAR for each user controls this one-way status check. These users will be marked Disabled
            when this review is applied. Older disabled SAARs cannot override a newer active SAAR, and a newer active
            SAAR does not automatically re-enable a disabled user.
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
      {pending.reactivationCandidates.length > 0 && (
        <>
          <h3>Reactivation Approval Required</h3>
          <p className="hint">
            Sync found an active SAAR dated later than the account&apos;s recorded disabled SAAR. The user remains
            Disabled unless an operator selects Approve Reactivation. Supporting-document updates are independent and
            may still update the disabled user&apos;s compliance dates.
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
                  <strong>Approve Reactivation · {item.userLabel}</strong>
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
            Choose an action below. Only that category is displayed, with no more than 20 files on each page. Sync has
            not moved, compressed, or deleted any of these files.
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
          <h3>Evidence File Collision Reconciliation</h3>
          <p className="hint">
            A filename, organization, or PDF-to-ZIP destination collision is a review item—not a rejected file. Exact
            duplicates are preselected to keep the already organized copy and archive the redundant incoming copy.
            Conflicting files default to Defer Decision. Open both PDFs before selecting an authoritative copy. Neither
            file is overwritten or deleted.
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
                    Canonical Destination: {candidate.targetPath}
                    {candidate.hashError && (
                      <>
                        <br />
                        Hash Review Note: {candidate.hashError}
                      </>
                    )}
                  </small>
                  <div className="collision-files">
                    <section>
                      <b>Incoming Copy</b>
                      <span>{candidate.incoming.path}</span>
                      <code>PDF SHA-256 {candidate.incomingSha256 ?? 'Unavailable'}</code>
                      <button type="button" onClick={() => void showCollisionPreview(candidate.incoming)}>
                        Open Incoming PDF
                      </button>
                    </section>
                    <section>
                      <b>Already Organized Copy</b>
                      <span>{candidate.existing.path}</span>
                      <code>PDF SHA-256 {candidate.existingSha256 ?? 'Unavailable'}</code>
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
                      <span>Keep the organized copy and archive the redundant incoming copy</span>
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
                aria-label={`PDF Preview: ${collisionPreview.filename ?? 'Evidence'}`}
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
          <h3>Evidence Correction Selection</h3>
          <p className="hint">
            Select evidence requiring correction. It stays in its organization folder with REWORK_ added to the start of
            the filename. A selected ZIP is safely extracted to a loose REWORK_ PDF and the ZIP is removed only after
            the extracted PDF passes SHA-256 verification. Correct the file and its name, keeping REWORK_ if you like:
            on later Syncs, a REWORK file whose name passes every strict gate loses the marker and is filed and matched
            automatically.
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
      {cleanupView === 'archive' && pending.archiveCandidates.length > 0 && (
        <>
          <h3>Duplicate or Superseded Archive Selection</h3>
          <p className="hint">
            Select duplicate or superseded files with complete valid evidence dates to move into that
            organization&apos;s Archive folder. Files with a missing, year-only, or invalid date remain Rework
            corrections and cannot be archived by an inferred date. Files remain available for manual review or
            deletion.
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
          <h3>Loose PDF Compression Selection</h3>
          <p className="hint">
            A validated loose PDF entering the User Directory database is compressed automatically and cannot be
            deselected. Other valid loose PDFs remain optional. REWORK files and Archive folders are excluded. Each
            created ZIP is validated before its original PDF is deleted; a failed validation leaves the original PDF
            unchanged.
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
                          Automatic: this validated PDF is being entered into the database.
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
          <p className="cleanup-menu-hint">
            Choose a category to review. Each category is limited to 20 entries per page so a large Sync cannot create
            one unmanageable error list.
          </p>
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
              <strong>Unmatched Evidence</strong>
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
          <h3>Shared-Drive Additions Require Review</h3>
          <p className="restore-warning">
            These files were found directly on the shared drive without a matching R.A.P.T.O.R. publication receipt.
            They were preserved and validated, but the operator should confirm who added them and whether they belong in
            the system record.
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
          Select a Sync issue category to view its details. Shared-drive additions are listed above because they always
          require operator awareness.
        </p>
      )}
      {issueView === 'identity' && pending.identityConflicts.length > 0 && (
        <>
          <h3>Identity Conflicts — Automatic Matching Blocked</h3>
          <p className="hint">
            These identities are intentionally excluded from automatic user creation and artifact matching. Reconcile
            the duplicate or conflicting records, then run Sync again.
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
            The files below contain byte-for-byte identical PDF content, even when their filenames or ZIP containers
            differ. Review this warning before approving any move.
          </p>
          <div className="reconciliation-list">
            {contentIssuePage.items.map(group => (
              <article className="medium" key={group.sha256}>
                <div>
                  <strong>{group.files.length} Identical PDF Copies</strong>
                  <span className="status due">Review</span>
                </div>
                <small>
                  {group.files.map(file => file.path).join(' · ')}
                  <br />
                  <code>SHA-256 {group.sha256}</code>
                </small>
              </article>
            ))}
          </div>
          <CleanupPagination {...contentIssuePage} onPage={setIssuePage} />
        </>
      )}
      <h3>New Users Discovered from Evidence</h3>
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
            These SAARs were not treated as ordinary unmatched evidence. Each failed a specific user-admission check and
            remains excluded from the User Directory until corrected.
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
      <h3>Matched Artifact Updates</h3>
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
                  Matched User Profile: {user?.last}, {user?.first} · {user?.organization} ·{' '}
                  {user?.email || 'Official Email Missing'} · {candidate.kind}
                </strong>
                <small>
                  {candidate.filename}
                  {candidate.organization ? ` · Organization: ${candidate.organization}` : ''}
                  {candidate.email ? ` · Official Email Detected: ${candidate.email}` : ''}
                  {accountUpdate}
                </small>
              </span>
              <Status kind={candidate.kind} value={candidate.status} />
            </label>
          );
        })}
        {matchedCandidates.length === 0 && <div className="empty">No new matched artifact updates were found.</div>}
      </div>
      {matchedPage.pageCount > 1 && <CleanupPagination {...matchedPage} onPage={setMatchedListPage} />}
      {issueView === 'unmatched' && pending.unmatched.length > 0 && (
        <>
          <h3>Unmatched Supporting Evidence Files</h3>
          <p className="hint">
            These files could not seed a user because a valid Last_First identity, recognized artifact type, date, or
            unambiguous organization folder was unavailable.
          </p>
          <div className="unmatched-list">
            {unmatchedIssuePage.items.map((filename, index) => {
              const identity = identityFromFilename(filename);
              return (
                <small key={`${filename}:${issuePage}:${index}`}>
                  {filename}
                  {identity
                    ? ` · No Unambiguous User Record for Last Name: ${identity.last}; First Name: ${identity.first}`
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
            Network delay or a per-file safety limit prevented these files from completing validation. They were not
            added to the database and were not silently ignored. Review the path and run a targeted organization Sync to
            retry them.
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
          <p className="hint">
            Rejected files are not added to the database. Replace them with a readable PDF or a safe ZIP containing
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
    </>
  );
}
